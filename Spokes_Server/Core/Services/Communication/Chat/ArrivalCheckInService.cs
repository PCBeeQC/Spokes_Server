using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;

namespace Spokes_Server.Core.Services.Communication.Chat;

public sealed record ArrivalTransitionResult(
    ArrivalCheckIn CheckIn,
    bool AlreadyFinalized,
    ChatMessage? BuriedReplyMessage = null);

/// <summary>
/// Canonical domain service owning the lifecycle of Zero-Tracking Safe Arrival Check-Ins:
/// silent chat card creation, idempotent arrival confirmation (auto Wi-Fi / geofence / manual),
/// buried-card bottom-of-chat reply posting, notification routing, cancellation, and expiration.
/// </summary>
public class ArrivalCheckInService
{
    private readonly ArrivalCheckInRepository _checkIns;
    private readonly ChatChannelRepository _channels;
    private readonly ChatMessageRepository _messages;
    private readonly EmployeeRepository _employees;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly ChatService _chatService;
    private readonly ChatStateService _chatState;
    private readonly INotificationRoutingService _notificationRouting;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ArrivalCheckInService>? _logger;
    private const int LockStripeCount = 128;
    private readonly SemaphoreSlim[] _checkInLockStripes = Enumerable.Range(0, LockStripeCount)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    public ArrivalCheckInService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        CoreContext coreContext,
        IChatAuthorizationService chatAuth,
        ChatService chatService,
        ChatStateService chatState,
        INotificationRoutingService notificationRouting,
        TimeProvider? timeProvider = null,
        ILogger<ArrivalCheckInService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(communicationContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(coreContext);

        _checkIns = communicationContext.ArrivalCheckIns ?? throw new ArgumentNullException(nameof(communicationContext.ArrivalCheckIns));
        _channels = communicationContext.ChatChannels;
        _messages = communicationContext.ChatMessages;
        _employees = hrContext.Employees;
        _companyProfile = coreContext.CompanyProfile;
        _chatAuth = chatAuth ?? throw new ArgumentNullException(nameof(chatAuth));
        _chatService = chatService ?? throw new ArgumentNullException(nameof(chatService));
        _chatState = chatState ?? throw new ArgumentNullException(nameof(chatState));
        _notificationRouting = notificationRouting ?? throw new ArgumentNullException(nameof(notificationRouting));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    private SemaphoreSlim GetCheckInLock(string checkInId)
    {
        int hash = string.IsNullOrEmpty(checkInId) ? 0 : StringComparer.Ordinal.GetHashCode(checkInId);
        return _checkInLockStripes[(hash & 0x7FFFFFFF) % LockStripeCount];
    }

    public virtual bool IsFeatureEnabled() =>
        _companyProfile.Get()?.IsArrivalCheckInsEnabled ?? true;

    public virtual int GetDefaultExpiryMinutes()
    {
        var hours = _companyProfile.Get()?.ArrivalCheckIns?.DefaultExpiryHours ?? ArrivalCheckInConfig.DefaultExpiryHoursValue;
        var clampedHours = Math.Clamp(hours, ArrivalCheckInConfig.MinExpiryHours, ArrivalCheckInConfig.MaxExpiryHours);
        return clampedHours * 60;
    }

    public virtual ArrivalCheckIn? GetById(string checkInId)
    {
        if (string.IsNullOrWhiteSpace(checkInId)) return null;
        return _checkIns.GetById(checkInId);
    }

    public virtual List<ArrivalCheckIn> GetActiveForUser(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return [];
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        return _checkIns.GetActiveBySender(userId)
            .Where(c => !c.IsPastExpiry(nowUtc))
            .ToList();
    }

    public virtual async Task<SpokesResult<ArrivalCheckIn>> CreateCheckInAsync(
        string channelId,
        string senderId,
        string? placeLabel,
        string? note = null,
        int? expiryMinutes = null,
        string? senderDeviceId = null,
        bool isAutomaticMonitoringArmed = false,
        CancellationToken cancellationToken = default)
    {
        if (!IsFeatureEnabled())
        {
            return SpokesResult<ArrivalCheckIn>.Failure("Safe Arrival Check-Ins are disabled on this server.", "FEATURE_DISABLED");
        }

        if (string.IsNullOrWhiteSpace(channelId))
        {
            return SpokesResult<ArrivalCheckIn>.Failure("Channel ID is required.", "INVALID_CHANNEL");
        }

        var sender = _employees.GetById(senderId);
        if (sender == null)
        {
            return SpokesResult<ArrivalCheckIn>.Failure("Sender not found.", "NOT_FOUND");
        }

        if (!sender.IsActive || sender.IsSuspended || sender.IsBanned)
        {
            return SpokesResult<ArrivalCheckIn>.Failure("User is not authorized to start a check-in.", "FORBIDDEN");
        }

        var channel = _channels.GetById(channelId);
        if (channel == null)
        {
            return SpokesResult<ArrivalCheckIn>.Failure("Channel not found.", "NOT_FOUND");
        }

        if (channel.IsArchived)
        {
            return SpokesResult<ArrivalCheckIn>.Failure("Cannot start a check-in in an archived channel.", "CHANNEL_ARCHIVED");
        }

        if (!_chatAuth.CanUserAccessChannel(channel, sender) || !_chatAuth.CanUserPostToChannel(channel, sender))
        {
            return SpokesResult<ArrivalCheckIn>.Failure("You do not have permission to post in this channel.", "FORBIDDEN");
        }

        var normalizedLabel = NormalizePlaceLabel(placeLabel);
        var normalizedNote = NormalizeNote(note);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var effectiveExpiryMinutes = Math.Clamp(
            expiryMinutes ?? GetDefaultExpiryMinutes(),
            ArrivalCheckIn.MinExpiryMinutes,
            ArrivalCheckIn.MaxExpiryMinutes);

        var checkIn = new ArrivalCheckIn
        {
            Id = Guid.NewGuid().ToString(),
            ChannelId = channel.Id,
            SenderId = sender.Id,
            SenderDeviceId = string.IsNullOrWhiteSpace(senderDeviceId) ? null : senderDeviceId.Trim(),
            PlaceLabel = normalizedLabel,
            Note = normalizedNote,
            Status = ArrivalCheckInStatus.OnTheWay,
            IsAutomaticMonitoringArmed = isAutomaticMonitoringArmed,
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc.AddMinutes(effectiveExpiryMinutes)
        };

        // Persist check-in BEFORE posting chat message so live circuit renders immediately resolve the entity
        _checkIns.Save(checkIn);

        var msgResult = await _chatService.SendMessageAsync(new SendMessageOptions
        {
            SenderId = sender.Id,
            ChannelId = channel.Id,
            Content = string.Empty,
            MessageType = ChatMessageType.ArrivalCheckIn,
            ArrivalCheckInId = checkIn.Id,
            SuppressNotifications = true
        }, cancellationToken);

        if (!msgResult.IsSuccess || msgResult.Value == null)
        {
            _checkIns.Delete(checkIn.Id);
            return SpokesResult<ArrivalCheckIn>.Failure(
                msgResult.ErrorMessage ?? "Failed to post arrival check-in card.",
                msgResult.Code ?? "MESSAGE_POST_FAILED");
        }

        checkIn.MessageId = msgResult.Value.Id;
        _checkIns.Save(checkIn);
        _chatState.NotifyArrivalCheckInUpdated(checkIn);

        return SpokesResult<ArrivalCheckIn>.Success(checkIn);
    }

    public virtual Task<SpokesResult<ArrivalTransitionResult>> MarkArrivedAsync(
        string checkInId,
        string actorUserId,
        ArrivalTriggerMethod method = ArrivalTriggerMethod.Manual,
        DateTime? arrivedAtUtc = null,
        CancellationToken cancellationToken = default) =>
        ExecuteLockedTransitionAsync(
            checkInId,
            actorUserId,
            creatorMismatchError: "Only the check-in creator can confirm arrival.",
            requirePostPermission: true,
            async (checkIn, sender, channel, nowUtc, ct) =>
            {
                if (!string.IsNullOrWhiteSpace(checkIn.MessageId))
                {
                    var anchorMessage = _messages.GetByIdOrLoad(channel.Id, checkIn.MessageId);
                    if (anchorMessage == null || anchorMessage.IsDeleted)
                    {
                        checkIn.Status = ArrivalCheckInStatus.Cancelled;
                        checkIn.CancelledAtUtc = nowUtc;
                        _checkIns.Save(checkIn);
                        _chatState.NotifyArrivalCheckInUpdated(checkIn);
                        return SpokesResult<ArrivalTransitionResult>.Success(
                            new ArrivalTransitionResult(checkIn, AlreadyFinalized: true));
                    }
                }

                var effectiveArrivedUtc = NormalizeArrivedTimestamp(arrivedAtUtc, checkIn.CreatedAtUtc, nowUtc);

                checkIn.Status = ArrivalCheckInStatus.Arrived;
                checkIn.ArrivedAtUtc = effectiveArrivedUtc;
                checkIn.ArrivalMethod = method == ArrivalTriggerMethod.Unknown ? ArrivalTriggerMethod.Manual : method;
                _checkIns.Save(checkIn);

                ChatMessage? buriedReply = null;

                // Only post a compact confirmation reply at the bottom if newer messages were sent after the original card
                var latestMessage = _messages.GetLatestInChannel(checkIn.ChannelId);
                bool isBuried = latestMessage != null &&
                                !string.Equals(latestMessage.Id, checkIn.MessageId, StringComparison.Ordinal);

                if (isBuried)
                {
                    var replyResult = await _chatService.SendMessageAsync(new SendMessageOptions
                    {
                        SenderId = sender.Id,
                        ChannelId = channel.Id,
                        Content = string.Empty,
                        MessageType = ChatMessageType.ArrivalConfirmation,
                        ArrivalCheckInId = checkIn.Id,
                        ReplyToId = string.IsNullOrWhiteSpace(checkIn.MessageId) ? null : checkIn.MessageId,
                        SuppressNotifications = true
                    }, ct);

                    if (replyResult.IsSuccess && replyResult.Value != null)
                    {
                        buriedReply = replyResult.Value;
                        checkIn.ArrivalReplyMessageId = buriedReply.Id;
                        _checkIns.Save(checkIn);
                    }
                    else
                    {
                        _logger?.LogWarning(
                            "[ArrivalCheckIn] Could not post buried-card reply for check-in {CheckInId} in channel {ChannelId}: {Error}",
                            checkIn.Id, channel.Id, replyResult.ErrorMessage);
                    }
                }

                _chatState.NotifyArrivalCheckInUpdated(checkIn);

                var anchorMsg = buriedReply ?? (!string.IsNullOrWhiteSpace(checkIn.MessageId) ? _messages.GetByIdOrLoad(channel.Id, checkIn.MessageId) : null);
                try
                {
                    await _notificationRouting.RouteArrivalCheckInNotificationAsync(checkIn, channel, sender, anchorMsg);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[ArrivalCheckIn] Failed routing arrival push notification for check-in {CheckInId}", checkIn.Id);
                }

                return SpokesResult<ArrivalTransitionResult>.Success(
                    new ArrivalTransitionResult(checkIn, AlreadyFinalized: false, BuriedReplyMessage: buriedReply));
            },
            cancellationToken);

    public virtual Task<SpokesResult<ArrivalTransitionResult>> CancelCheckInAsync(
        string checkInId,
        string actorUserId,
        CancellationToken cancellationToken = default) =>
        ExecuteLockedTransitionAsync(
            checkInId,
            actorUserId,
            creatorMismatchError: "Only the check-in creator can cancel it.",
            requirePostPermission: false,
            (checkIn, _, _, nowUtc, _) =>
            {
                checkIn.Status = ArrivalCheckInStatus.Cancelled;
                checkIn.CancelledAtUtc = nowUtc;
                _checkIns.Save(checkIn);
                _chatState.NotifyArrivalCheckInUpdated(checkIn);

                return Task.FromResult(SpokesResult<ArrivalTransitionResult>.Success(
                    new ArrivalTransitionResult(checkIn, AlreadyFinalized: false)));
            },
            cancellationToken);

    private async Task<SpokesResult<ArrivalTransitionResult>> ExecuteLockedTransitionAsync(
        string checkInId,
        string actorUserId,
        string creatorMismatchError,
        bool requirePostPermission,
        Func<ArrivalCheckIn, Employee, ChatChannel, DateTime, CancellationToken, Task<SpokesResult<ArrivalTransitionResult>>> applyTransition,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(checkInId))
        {
            return SpokesResult<ArrivalTransitionResult>.Failure("Check-in ID is required.", "INVALID_ID");
        }

        var checkInLock = GetCheckInLock(checkInId);
        await checkInLock.WaitAsync(cancellationToken);
        try
        {
            var checkIn = _checkIns.GetById(checkInId);
            if (checkIn == null)
            {
                return SpokesResult<ArrivalTransitionResult>.Failure("Check-in not found.", "NOT_FOUND");
            }

            if (!string.Equals(checkIn.SenderId, actorUserId, StringComparison.Ordinal))
            {
                return SpokesResult<ArrivalTransitionResult>.Failure(creatorMismatchError, "FORBIDDEN");
            }

            var sender = _employees.GetById(actorUserId);
            if (sender == null || !sender.IsActive || sender.IsBanned || sender.IsSuspended)
            {
                return SpokesResult<ArrivalTransitionResult>.Failure("User is not authorized to update this check-in.", "FORBIDDEN");
            }

            // Idempotent handling for duplicate triggers (e.g. Wi-Fi + Geofence firing back-to-back) or already-closed trips
            if (checkIn.Status != ArrivalCheckInStatus.OnTheWay)
            {
                return SpokesResult<ArrivalTransitionResult>.Success(
                    new ArrivalTransitionResult(checkIn, AlreadyFinalized: true));
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            if (checkIn.IsPastExpiry(nowUtc))
            {
                checkIn.Status = ArrivalCheckInStatus.Expired;
                _checkIns.Save(checkIn);
                _chatState.NotifyArrivalCheckInUpdated(checkIn);
                return SpokesResult<ArrivalTransitionResult>.Success(
                    new ArrivalTransitionResult(checkIn, AlreadyFinalized: true));
            }

            var channel = _channels.GetById(checkIn.ChannelId);
            if (channel == null || channel.IsArchived ||
                !_chatAuth.CanUserAccessChannel(channel, sender) ||
                (requirePostPermission && !_chatAuth.CanUserPostToChannel(channel, sender)))
            {
                return SpokesResult<ArrivalTransitionResult>.Failure("You do not have permission to update this check-in in this channel.", "FORBIDDEN");
            }

            return await applyTransition(checkIn, sender, channel, nowUtc, cancellationToken);
        }
        finally
        {
            checkInLock.Release();
        }
    }

    public virtual async Task<int> ExpireStaleCheckInsAsync(CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var active = _checkIns.GetAllActive();
        int expiredCount = 0;

        foreach (var candidate in active)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!candidate.IsPastExpiry(nowUtc)) continue;

            var checkInLock = GetCheckInLock(candidate.Id);
            await checkInLock.WaitAsync(cancellationToken);
            try
            {
                var current = _checkIns.GetById(candidate.Id);
                if (current == null || !current.IsPastExpiry(nowUtc)) continue;

                current.Status = ArrivalCheckInStatus.Expired;
                _checkIns.Save(current);
                _chatState.NotifyArrivalCheckInUpdated(current);
                expiredCount++;
            }
            finally
            {
                checkInLock.Release();
            }
        }

        return expiredCount;
    }

    private static string NormalizePlaceLabel(string? rawLabel)
    {
        var trimmed = rawLabel?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "Home";
        }

        return trimmed.Length <= ArrivalCheckIn.MaxPlaceLabelLength
            ? trimmed
            : trimmed[..ArrivalCheckIn.MaxPlaceLabelLength].TrimEnd();
    }

    private static string? NormalizeNote(string? rawNote)
    {
        var trimmed = rawNote?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        return trimmed.Length <= ArrivalCheckIn.MaxNoteLength
            ? trimmed
            : trimmed[..ArrivalCheckIn.MaxNoteLength].TrimEnd();
    }

    private static DateTime NormalizeArrivedTimestamp(DateTime? clientUtc, DateTime createdAtUtc, DateTime serverNowUtc)
    {
        if (!clientUtc.HasValue || clientUtc.Value == default)
        {
            return serverNowUtc;
        }

        var candidate = clientUtc.Value.Kind == DateTimeKind.Utc
            ? clientUtc.Value
            : DateTime.SpecifyKind(clientUtc.Value, DateTimeKind.Utc);

        if (candidate < createdAtUtc)
        {
            return createdAtUtc;
        }

        if (candidate > serverNowUtc.AddMinutes(2))
        {
            return serverNowUtc;
        }

        return candidate;
    }
}
