using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Communication.Notifications.Routing;

/// <summary>
/// Centralized routing engine for chat, moderation, and module-contributed notifications.
/// Evaluates channel access, user notification preferences, and presence tiers
/// to dispatch immediate pushes, delayed mobile pushes, and local snackbars.
/// </summary>
public class NotificationRoutingService : INotificationRoutingService
{
    private readonly EmployeeRepository _employees;
    private readonly ChatReadStateRepository _readStates;
    private readonly IWebPushService _webPush;
    private readonly NotificationQueueService _queue;
    private readonly GlobalKeystoreService _keystore;
    private readonly ICryptoService _crypto;
    private readonly PushTokenService? _pushTokenService;
    private readonly ChatChannelRepository _chatChannels;
    private readonly ChatMessageRepository _chatMessages;
    private readonly ReportedMessageRepository? _reportedMessages;
    private readonly BotIntegrationRepository? _bots;
    private readonly ChannelWebhookRepository? _webhooks;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly SiloRepository? _silos;
    private readonly SiloJoinRequestRepository? _siloJoinRequests;
    private readonly SiloCreationRequestRepository? _siloCreationRequests;
    private readonly OpenIdAccountRepository? _openIdAccounts;
    private readonly ILogger<NotificationRoutingService> _logger;
    private readonly IChatChannelAccessService _chatAccess;

    private readonly NotificationRecipientFilter _recipientFilter;
    private readonly NotificationContentDecryptor _contentDecryptor;
    private readonly NotificationRateLimiter _rateLimiter;
    private readonly IPushDecisionService? _pushDecision;
    private readonly IInAppNotificationDispatcher _inAppDispatcher;
    private readonly IUserPrivacyService? _privacyService;
    private readonly IReadOnlyList<INotificationBadgeProvider> _badgeProviders;
    private readonly ISpokesModuleRegistry? _moduleRegistry;
    private readonly IServiceProvider? _services;

    [ActivatorUtilitiesConstructor]
    public NotificationRoutingService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        CoreContext coreContext,
        IWebPushService webPush,
        NotificationQueueService queue,
        GlobalKeystoreService keystore,
        ICryptoService crypto,
        IChatChannelAccessService chatAccess,
        NotificationRecipientFilter recipientFilter,
        NotificationContentDecryptor contentDecryptor,
        NotificationRateLimiter rateLimiter,
        ILogger<NotificationRoutingService> logger,
        PushTokenService pushTokenService,
        IPushDecisionService pushDecision,
        IInAppNotificationDispatcher inAppDispatcher,
        IUserPrivacyService privacyService,
        IEnumerable<INotificationBadgeProvider>? badgeProviders = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IServiceProvider? services = null)
        : this(
            communicationContext ?? throw new ArgumentNullException(nameof(communicationContext)),
            hrContext ?? throw new ArgumentNullException(nameof(hrContext)),
            coreContext ?? throw new ArgumentNullException(nameof(coreContext)),
            webPush ?? throw new ArgumentNullException(nameof(webPush)),
            queue ?? throw new ArgumentNullException(nameof(queue)),
            keystore ?? throw new ArgumentNullException(nameof(keystore)),
            crypto ?? throw new ArgumentNullException(nameof(crypto)),
            dataProtection: null,
            chatAccess ?? throw new ArgumentNullException(nameof(chatAccess)),
            recipientFilter ?? throw new ArgumentNullException(nameof(recipientFilter)),
            contentDecryptor ?? throw new ArgumentNullException(nameof(contentDecryptor)),
            rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter)),
            logger ?? throw new ArgumentNullException(nameof(logger)),
            pushTokenService ?? throw new ArgumentNullException(nameof(pushTokenService)),
            pushDecision ?? throw new ArgumentNullException(nameof(pushDecision)),
            inAppDispatcher ?? throw new ArgumentNullException(nameof(inAppDispatcher)),
            privacyService ?? throw new ArgumentNullException(nameof(privacyService)),
            badgeProviders,
            moduleRegistry,
            services)
    {
    }

    internal NotificationRoutingService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        CoreContext coreContext,
        IWebPushService webPush,
        NotificationQueueService queue,
        GlobalKeystoreService keystore,
        ICryptoService crypto,
        IDataProtectionProvider? dataProtection = null,
        IChatChannelAccessService chatAccess = null!,
        NotificationRecipientFilter? recipientFilter = null,
        NotificationContentDecryptor? contentDecryptor = null,
        NotificationRateLimiter? rateLimiter = null,
        ILogger<NotificationRoutingService>? logger = null,
        PushTokenService? pushTokenService = null,
        IPushDecisionService? pushDecision = null,
        IInAppNotificationDispatcher? inAppDispatcher = null,
        IUserPrivacyService? privacyService = null,
        IEnumerable<INotificationBadgeProvider>? badgeProviders = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(communicationContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(coreContext);

        _employees = hrContext.Employees;
        _readStates = communicationContext.ChatReadStates;
        _webPush = webPush;
        _queue = queue;
        _keystore = keystore;
        _crypto = crypto;
        _pushTokenService = pushTokenService ?? (dataProtection != null ? new PushTokenService(dataProtection) : null);
        _companyProfile = coreContext.CompanyProfile;
        _silos = coreContext.Silos;
        _siloJoinRequests = coreContext.SiloJoinRequests;
        _siloCreationRequests = coreContext.SiloCreationRequests;
        _openIdAccounts = coreContext.OpenIdAccounts;
        _chatChannels = communicationContext.ChatChannels;
        _chatMessages = communicationContext.ChatMessages;
        _reportedMessages = communicationContext.ReportedMessages;
        _bots = communicationContext.BotIntegrations;
        _webhooks = communicationContext.ChannelWebhooks;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationRoutingService>.Instance;
        _chatAccess = chatAccess;
        _recipientFilter = recipientFilter ?? new NotificationRecipientFilter(_readStates, _chatMessages);
        _contentDecryptor = contentDecryptor ?? new NotificationContentDecryptor(_keystore, _crypto);
        _rateLimiter = rateLimiter ?? new NotificationRateLimiter(_readStates, _chatMessages);
        _pushDecision = pushDecision;
        _inAppDispatcher = inAppDispatcher ?? new InAppNotificationDispatcher();
        _privacyService = privacyService;
        _badgeProviders = badgeProviders?.ToList() ?? [];
        _moduleRegistry = moduleRegistry;
        _services = services;
    }

    public virtual int GetTotalBadgeCount(string userId) =>
        ComputeBadgeSummary(userId, includeDetails: false).Count;

    public virtual BadgeBreakdownResult GetBadgeBreakdown(string userId) =>
        ComputeBadgeSummary(userId, includeDetails: true);

    private BadgeBreakdownResult ComputeBadgeSummary(string userId, bool includeDetails)
    {
        int total = 0;
        var breakdown = includeDetails ? new Dictionary<string, int>() : null;
        var unreadByThread = includeDetails ? new Dictionary<string, int>() : null;
        var readWatermarksUtc = includeDetails ? new Dictionary<string, DateTime>() : null;
        var employee = _employees.GetById(userId);

        // 1. Module-contributed unseen badges (e.g. Email Unseen Unread)
        if (employee != null)
        {
            foreach (var provider in _badgeProviders)
            {
                if (_moduleRegistry != null && _services != null && !_moduleRegistry.IsModuleActive(provider.ModuleId, _services))
                    continue;

                total += provider.ContributeBadges(employee, includeDetails, breakdown, unreadByThread, readWatermarksUtc);
            }
        }

        // 2. Chat Notified Unread
        var channels = _chatAccess.GetChannelsForUser(userId).Where(c => !c.IsArchived).ToList();
        foreach (var channel in channels)
        {
            var notifLevel = _readStates.GetNotificationLevel(userId, channel);
            if (notifLevel == ChatNotificationLevel.None) continue;

            var lastReadAt = _readStates.GetLastReadAt(userId, channel.Id);
            if (includeDetails && lastReadAt > DateTime.MinValue)
            {
                readWatermarksUtc![channel.Id] = lastReadAt.Kind == DateTimeKind.Utc
                    ? lastReadAt
                    : (lastReadAt.Kind == DateTimeKind.Local ? lastReadAt.ToUniversalTime() : DateTime.SpecifyKind(lastReadAt, DateTimeKind.Utc));
            }

            int channelTotal = 0;
            if (notifLevel == ChatNotificationLevel.All)
            {
                // Fast in-memory index count without loading message JSONs from disk
                channelTotal = _chatMessages.GetUnreadCountSince(channel.Id, lastReadAt, userId);
            }
            else if (notifLevel == ChatNotificationLevel.Mentions)
            {
                var unreadMessages = _chatMessages.GetUnreadMessagesSince(channel.Id, lastReadAt, userId);
                var channelIndex = _chatMessages.GetIndexForChannel(channel.Id);
                foreach (var msg in unreadMessages)
                {
                    if (_recipientFilter.IsUserMentioned(userId, employee, msg, channelIndex))
                    {
                        channelTotal++;
                    }
                }
            }

            if (channelTotal > 0)
            {
                total += channelTotal;
                if (includeDetails)
                {
                    unreadByThread![channel.Id] = channelTotal;
                    var channelName = !string.IsNullOrEmpty(channel.Name) ? channel.Name : channel.Id;
                    breakdown![$"Chat_{channelName}"] = channelTotal;
                }
            }
        }

        // 3. Open Moderation Reports, Pending Join Requests & Pending Silo Creation Requests
        //    (populated in UnreadByThread for wake push reconciliation without altering email+chat badge total)
        if (includeDetails &&
            employee != null &&
            employee.ModerationNotificationsEnabled &&
            ModerationAuthorizationHelper.CanReceiveModerationAlerts(employee, _silos))
        {
            if (_reportedMessages != null && ModerationAuthorizationHelper.CanModerateAny(employee, _silos))
            {
                foreach (var report in _reportedMessages.GetAll())
                {
                    var channel = ModerationAuthorizationHelper.ResolveReportChannel(report, _chatChannels, _chatMessages);
                    if (string.Equals(report.Status, ReportedMessageStatus.Open, StringComparison.OrdinalIgnoreCase) &&
                        ModerationAuthorizationHelper.CanViewReport(employee, report, channel, _chatAccess, _silos, _employees))
                    {
                        unreadByThread![ModerationNotificationTags.ForReport(report.Id)] = 1;
                    }
                }
            }

            if (_siloJoinRequests != null)
            {
                foreach (var joinReq in _siloJoinRequests.GetAll())
                {
                    if (!string.Equals(joinReq.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(joinReq.EmployeeId) &&
                        string.Equals(joinReq.EmployeeId, employee.Id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (SiloAuthorizationHelper.CanReviewJoinRequest(employee, joinReq, _silos, _employees, _openIdAccounts))
                    {
                        unreadByThread![ModerationNotificationTags.ForJoinRequest(joinReq.Id)] = 1;
                    }
                }
            }

            if (_siloCreationRequests != null && SiloAuthorizationHelper.CanManageAllSilos(employee))
            {
                foreach (var creationReq in _siloCreationRequests.GetAll())
                {
                    if (!string.Equals(creationReq.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(creationReq.RequesterEmployeeId, employee.Id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    unreadByThread![ModerationNotificationTags.ForSiloCreationRequest(creationReq.Id)] = 1;
                }
            }
        }

        return new BadgeBreakdownResult
        {
            Count = total,
            Breakdown = breakdown ?? [],
            UnreadByThread = unreadByThread ?? [],
            ReadWatermarksUtc = readWatermarksUtc ?? [],
            ServerTimeUtc = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Evaluates recipients and routes notifications to both in-app circuits (snackbars/audio) and WebPush.
    /// </summary>
    public Task RouteChatNotificationAsync(ChatMessage message, ChatChannel channel, Employee sender)
    {
        var (serverName, isGroupChat, channelName, formattedChannelName) = ResolveChannelNotificationMetadata(channel, sender, "Unknown Channel");
        var baseName = $"{sender.FirstName} {sender.LastName}".Trim();
        var isIntegration = message.IsIntegrationMessage || IntegrationIdentityHelper.IsIntegrationIdentity(sender.Id);
        var formattedSenderName = isIntegration && !baseName.EndsWith("(BOT)", StringComparison.OrdinalIgnoreCase)
            ? $"{baseName} (BOT)"
            : baseName;
        var pushTitle = formattedSenderName;
        var inAppTitle = formattedSenderName;
        var iconOverride = ResolveIntegrationNotificationIcon(message, sender);
        var maskedBody = message.IsEncrypted ? "🔒 New Secure Message" : null;
        bool isCall = message.MessageType == ChatMessageType.CallInvite;
        string category = isCall ? NotificationCategories.Call : NotificationCategories.Chat;
        var sentAtUtc = message.SentAt == default ? DateTime.UtcNow : message.SentAt;

        return DispatchToChannelRecipientsAsync(
            channel,
            sender,
            employee => _recipientFilter.ShouldNotifyChat(employee, sender, channel, message),
            employee =>
            {
                bool isSilent = _rateLimiter.ShouldSuppressSound(employee, channel.Id);
                var body = _contentDecryptor.DecryptAndFormatContent(message, channel, employee.Id, 100);
                return DispatchChatOrReactionNotificationAsync(
                    recipient: employee,
                    actor: sender,
                    message: message,
                    channel: channel,
                    inAppTitle: inAppTitle,
                    pushTitle: pushTitle,
                    inAppContent: body,
                    pushBody: body,
                    inAppChannelName: formattedChannelName,
                    pushChannelName: channelName,
                    serverName: serverName,
                    isGroupChat: isGroupChat,
                    isReaction: false,
                    isCall: isCall,
                    category: category,
                    isSilent: isSilent,
                    maskedBody: maskedBody,
                    sentAtUtc: sentAtUtc,
                    actorNameOverride: isIntegration ? formattedSenderName : null,
                    iconOverride: iconOverride);
            });
    }

    private string? ResolveIntegrationNotificationIcon(ChatMessage message, Employee sender)
    {
        var senderId = !string.IsNullOrWhiteSpace(message.SenderId) ? message.SenderId : sender.Id;
        if (!message.IsIntegrationMessage && !IntegrationIdentityHelper.IsIntegrationIdentity(senderId))
        {
            return null;
        }

        // If a webhook payload explicitly overrode the avatar with a sanitized external http(s) URL, honor it.
        if (message.IsWebhookMessage && !string.IsNullOrWhiteSpace(message.IntegrationAvatarUrl))
        {
            return message.IntegrationAvatarUrl;
        }

        int avatarVersion = 0;
        if (IntegrationIdentityHelper.IsBotIdentity(senderId))
        {
            var botId = IntegrationIdentityHelper.ExtractBotId(senderId);
            var bot = !string.IsNullOrEmpty(botId) ? _bots?.GetById(botId) : null;
            if (bot != null)
            {
                avatarVersion = bot.AvatarVersion;
                if (!bot.HasCustomAvatar && !string.IsNullOrWhiteSpace(bot.AvatarUrl))
                {
                    return bot.AvatarUrl;
                }
            }
        }
        else if (IntegrationIdentityHelper.IsWebhookIdentity(senderId))
        {
            var webhookId = IntegrationIdentityHelper.ExtractWebhookId(senderId);
            var webhook = !string.IsNullOrEmpty(webhookId) ? _webhooks?.GetById(webhookId) : null;
            if (webhook != null)
            {
                avatarVersion = webhook.AvatarVersion;
                if (!webhook.HasCustomAvatar && !string.IsNullOrWhiteSpace(webhook.AvatarUrl))
                {
                    return webhook.AvatarUrl;
                }
            }
        }

        var baseUrl = GenerateAvatarUrl(senderId);
        if (avatarVersion > 0)
        {
            return baseUrl.Contains('?', StringComparison.Ordinal)
                ? $"{baseUrl}&v={avatarVersion}"
                : $"{baseUrl}?v={avatarVersion}";
        }
        return baseUrl;
    }

    /// <summary>
    /// Routes a Safe Arrival check-in confirmation notification to all eligible participants in the channel (excluding the sender).
    /// </summary>
    public Task RouteArrivalCheckInNotificationAsync(
        ArrivalCheckIn checkIn,
        ChatChannel channel,
        Employee sender,
        ChatMessage? anchorMessage = null)
    {
        if (checkIn == null || channel == null || sender == null) return Task.CompletedTask;

        var (serverName, isGroupChat, channelName, formattedChannelName) = ResolveChannelNotificationMetadata(channel, sender, "Chat");
        var senderFirstName = string.IsNullOrWhiteSpace(sender.FirstName) ? sender.FullName : sender.FirstName;
        var placeLabel = string.IsNullOrWhiteSpace(checkIn.PlaceLabel) ? "Home" : checkIn.PlaceLabel.Trim();
        var arrivedUtc = checkIn.ArrivedAtUtc ?? DateTime.UtcNow;
        var title = $"{senderFirstName} made it to {placeLabel} safely";
        var body = string.IsNullOrWhiteSpace(checkIn.Note)
            ? $"Arrived safely at {placeLabel}."
            : $"{checkIn.Note.Trim()} — Arrived safely at {placeLabel}.";

        var syntheticMessage = new ChatMessage
        {
            Id = anchorMessage != null
                ? anchorMessage.Id
                : (string.IsNullOrWhiteSpace(checkIn.MessageId) ? checkIn.Id : checkIn.MessageId),
            ChannelId = channel.Id,
            SenderId = sender.Id,
            SentAt = arrivedUtc,
            IsEncrypted = false
        };

        return DispatchToChannelRecipientsAsync(
            channel,
            sender,
            employee => _recipientFilter.ShouldNotifyArrival(employee, sender, channel),
            employee => DispatchChatOrReactionNotificationAsync(
                recipient: employee,
                actor: sender,
                message: syntheticMessage,
                channel: channel,
                inAppTitle: title,
                pushTitle: title,
                inAppContent: body,
                pushBody: body,
                inAppChannelName: formattedChannelName,
                pushChannelName: channelName,
                serverName: serverName,
                isGroupChat: isGroupChat,
                isReaction: false,
                isCall: false,
                category: NotificationCategories.Chat,
                isSilent: false,
                maskedBody: null,
                sentAtUtc: arrivedUtc));
    }

    private (string ServerName, bool IsGroupChat, string? ChannelName, string FormattedChannelName) ResolveChannelNotificationMetadata(
        ChatChannel channel,
        Employee sender,
        string fallbackChannelName)
    {
        var serverName = _companyProfile.Get()?.CompanyName ?? "Spokes";
        var isGroupChat = channel.ChannelType != ChatChannelType.Direct;
        var channelName = isGroupChat ? channel.Name : null;
        var formattedChannelName = channel.ChannelType == ChatChannelType.Direct && channel.ParticipantIds.Count == 2
            ? $"DM with {sender.FullName}"
            : (channel.Name ?? fallbackChannelName);
        return (serverName, isGroupChat, channelName, formattedChannelName);
    }

    private Task DispatchToChannelRecipientsAsync(
        ChatChannel channel,
        Employee sender,
        Func<Employee?, bool> shouldNotify,
        Func<Employee, Task> dispatch)
    {
        var recipientIds = _chatAccess.GetUsersForChannel(channel.Id)
            .Where(id => !string.Equals(id, sender.Id, StringComparison.Ordinal))
            .ToHashSet();

        if (recipientIds.Count == 0) return Task.CompletedTask;

        var tasks = recipientIds.Select(userId =>
        {
            var employee = _employees.GetById(userId);
            return shouldNotify(employee) ? dispatch(employee!) : Task.CompletedTask;
        });

        return Task.WhenAll(tasks);
    }

    private async Task DispatchChatOrReactionNotificationAsync(
        Employee recipient,
        Employee actor,
        ChatMessage message,
        ChatChannel channel,
        string inAppTitle,
        string pushTitle,
        string inAppContent,
        string pushBody,
        string inAppChannelName,
        string? pushChannelName,
        string serverName,
        bool isGroupChat,
        bool isReaction,
        bool isCall,
        string category,
        bool isSilent,
        string? maskedBody,
        DateTime sentAtUtc,
        string? actorNameOverride = null,
        string? actorInitialsOverride = null,
        string? iconOverride = null)
    {
        var url = $"/chat/{channel.Id}";
        var icon = iconOverride ?? GenerateAvatarUrl(actor.Id);
        var tag = $"chat-{channel.Id}";
        var senderName = actorNameOverride ?? actor.FullName;
        var initials = actorInitialsOverride ?? GetInitials(actor.FullName);

        // 1. Dispatch In-App Notification (Rich Snackbar + Audio) to connected circuits
        _inAppDispatcher.Dispatch(new InAppNotification
        {
            RecipientUserId = recipient.Id,
            Title = inAppTitle,
            Content = inAppContent,
            SenderName = senderName,
            SenderAvatarUrl = icon,
            Initials = initials,
            ChannelId = channel.Id,
            ChannelName = inAppChannelName,
            ServerName = serverName,
            IsReaction = isReaction,
            IsGroupChat = isGroupChat,
            Category = category,
            IsSilent = isSilent,
            IsEncrypted = message.IsEncrypted,
            MaskedContent = maskedBody
        });

        // 2. Dispatch Push Notification only if user is away/offline and has push enabled
        var tier = _pushDecision?.DetermineNotificationTier(recipient.Id) ?? PresenceTier.All;
        if (!ApplyChatPushRouting(recipient.Id, isCall, ref tier, out var excludedSessionIds))
        {
            return;
        }

        if (!recipient.PushNotificationsEnabled)
        {
            return;
        }

        var userSoundChoice = recipient.GetNotificationSound(category);
        var sound = NotificationSoundCatalog.GetEffectivePushSound(category, userSoundChoice);

        var request = new PushNotificationRequest
        {
            UserId = recipient.Id,
            Title = pushTitle,
            Body = pushBody,
            Url = url,
            Icon = icon,
            Tier = tier,
            Tag = tag,
            Actions = [new { action = "open", title = "Open Chat" }],
            Category = category,
            ThreadId = channel.Id,
            ServerName = serverName,
            ChannelName = pushChannelName,
            IsGroupChat = isGroupChat,
            Badge = GetTotalBadgeCount(recipient.Id),
            IsSilent = isSilent,
            Sound = sound,
            ExcludedSessionIds = excludedSessionIds,
            SentAtUtc = sentAtUtc,
            IsEncrypted = message.IsEncrypted,
            MaskedBody = maskedBody,
            SourceChannelId = channel.Id,
            SourceMessageId = message.Id
        };

        await DispatchPushWithDelayedMobileAsync(
            request,
            tier,
            () => new DelayedMobileNotification(request, message.Id, channel.Id, "Chat", TimeSpan.FromMinutes(1)));
    }

    private async Task DispatchPushWithDelayedMobileAsync(
        PushNotificationRequest request,
        PresenceTier tier,
        Func<DelayedMobileNotification> delayedFactory)
    {
        await _webPush.SendNotificationAsync(request);

        if (tier == PresenceTier.DesktopOnly)
        {
            _queue.EnqueueDelayedMobilePush(delayedFactory());
        }
    }

    private bool ApplyChatPushRouting(
        string userId,
        bool isCall,
        ref PresenceTier tier,
        out IReadOnlyCollection<string>? excludedSessionIds)
    {
        excludedSessionIds = null;
        if (isCall)
        {
            if (tier == PresenceTier.DesktopOnly)
            {
                // Incoming voice calls are time-critical: notify mobile devices immediately instead of delaying 60s
                tier = PresenceTier.All;
                return true;
            }

            if (tier == PresenceTier.None)
            {
                var focusedSessions = _pushDecision?.GetFocusedSessionIds(userId);
                if (focusedSessions is { Count: > 0 })
                {
                    // Exclude only the actively focused device session(s) (which already play the in-app ringtone)
                    // so any other connected phones/devices still ring via push.
                    tier = PresenceTier.All;
                    excludedSessionIds = focusedSessions;
                    return true;
                }

                return false;
            }

            return true;
        }

        return tier != PresenceTier.None;
    }

    public async Task ClearChannelNotificationsAsync(string channelId)
    {
        var participantIds = _chatAccess.GetUsersForChannel(channelId);
        foreach (var userId in participantIds)
        {
            try
            {
                await _webPush.SendClearNotificationAsync(userId, $"call_{channelId}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send clear notification for channel {ChannelId} to user {UserId}", channelId, userId);
            }
        }
    }

    public async Task RouteReactionNotificationAsync(ChatMessage message, ChatChannel channel, string emoji, Employee reactionSender)
    {
        if (message.SenderId == reactionSender.Id) return;

        var originalSender = _employees.GetById(message.SenderId);
        if (!_recipientFilter.ShouldNotifyReaction(originalSender, reactionSender)) return;

        if (_chatAccess != null && !_chatAccess.CanUserAccessChannel(channel, originalSender!))
        {
            return;
        }

        bool anonymizeReactor = _privacyService?.ShouldAnonymizeReactions(channel, originalSender) == true;
        var actorFirstName = anonymizeReactor ? "Someone" : reactionSender.FirstName;
        var actorFullName = anonymizeReactor ? "Someone" : reactionSender.FullName;
        var actorInitials = anonymizeReactor ? "?" : GetInitials(reactionSender.FullName);
        var iconOverride = anonymizeReactor
            ? (_pushTokenService?.GetDefaultIconUrl(originalSender!.Id) ?? "/spokesapi/Media/Icon")
            : null;

        bool isSilent = _rateLimiter.ShouldSuppressSound(originalSender!, channel.Id);
        var truncatedMessage = _contentDecryptor.DecryptAndFormatContent(message, channel, originalSender!.Id, 40, isReaction: true);
        var maskedBody = message.IsEncrypted ? "🔒 Secure Message" : null;
        var title = $"{actorFirstName} reacted {emoji} to:";
        var serverName = _companyProfile.Get()?.CompanyName ?? "Spokes";
        var isGroupChat = channel.ChannelType != ChatChannelType.Direct;
        var channelName = isGroupChat ? channel.Name : $"DM with {actorFullName}";

        await DispatchChatOrReactionNotificationAsync(
            recipient: originalSender,
            actor: reactionSender,
            message: message,
            channel: channel,
            inAppTitle: title,
            pushTitle: title,
            inAppContent: truncatedMessage,
            pushBody: truncatedMessage,
            inAppChannelName: channelName ?? "Chat",
            pushChannelName: channelName,
            serverName: serverName,
            isGroupChat: isGroupChat,
            isReaction: true,
            isCall: false,
            category: NotificationCategories.Chat,
            isSilent: isSilent,
            maskedBody: maskedBody,
            sentAtUtc: DateTime.UtcNow,
            actorNameOverride: actorFullName,
            actorInitialsOverride: actorInitials,
            iconOverride: iconOverride);
    }

    /// <summary>
    /// Routes a generic module-contributed notification (e.g. Email) via Immediate Push or Delayed Mobile Queue.
    /// </summary>
    public async Task RouteModuleNotificationAsync(ModuleNotificationDispatchRequest dispatch)
    {
        if (dispatch == null || dispatch.RecipientEmployeeIds.Count == 0) return;

        foreach (var userId in dispatch.RecipientEmployeeIds)
        {
            var employee = _employees.GetById(userId);
            if (employee == null
                || !employee.IsActive
                || employee.IsBanned
                || employee.IsSuspended
                || !employee.PushNotificationsEnabled) continue;

            if (dispatch.RecipientFilter != null && !dispatch.RecipientFilter(employee)) continue;

            var tier = _pushDecision?.DetermineNotificationTier(userId) ?? PresenceTier.All;
            if (tier == PresenceTier.None) continue;

            var icon = _pushTokenService?.GetDefaultIconUrl(userId) ?? "/spokesapi/Media/Icon";
            var tag = dispatch.TagFactory(userId);
            var badgeCount = GetTotalBadgeCount(userId);

            var userSoundChoice = employee.GetNotificationSound(dispatch.Category);
            var sound = NotificationSoundCatalog.GetEffectivePushSound(dispatch.Category, userSoundChoice);

            var request = new PushNotificationRequest
            {
                UserId = userId,
                Title = dispatch.Title,
                Body = dispatch.Body,
                Url = dispatch.Url,
                Icon = icon,
                Tier = tier,
                Tag = tag,
                ThreadId = tag,
                Actions = dispatch.Actions,
                Category = dispatch.Category,
                Sound = sound,
                Badge = badgeCount,
                SentAtUtc = dispatch.SentAtUtc,
                SourceEmailAccountId = dispatch.SourceEmailAccountId,
                SourceEmailFolderPath = dispatch.SourceEmailFolderPath,
                SourceEmailMessageId = dispatch.SourceEmailMessageId
            };

            await DispatchPushWithDelayedMobileAsync(
                request,
                tier,
                () => new DelayedMobileNotification(
                    request,
                    dispatch.SourceItemId,
                    dispatch.ContextChannelId,
                    dispatch.DelayedType,
                    TimeSpan.FromMinutes(1),
                    accountId: dispatch.SourceEmailAccountId,
                    folderPath: dispatch.SourceEmailFolderPath));
        }
    }

    /// <summary>
    /// Routes moderation report notifications to all eligible admins, moderators, and silo managers.
    /// </summary>
    public async Task RouteModerationNotificationAsync(ReportedMessage report)
    {
        var channel = ModerationAuthorizationHelper.ResolveReportChannel(report, _chatChannels, _chatMessages);
        var moderators = _employees.GetAll()
            .Where(e => ModerationAuthorizationHelper.CanViewReport(e, report, channel, _chatAccess, _silos, _employees))
            .ToList();

        var tag = ModerationNotificationTags.ForReport(report.Id);
        await DispatchModerationAlertPushAsync(
            recipients: moderators,
            title: "New Moderation Report",
            body: $"A message was reported for {report.Reason}",
            url: "/admin/moderation",
            tag: tag,
            delayedMessageId: report.Id,
            sentAtUtc: report.ReportedAt == default ? DateTime.UtcNow : report.ReportedAt,
            iconResolver: mod => GenerateAvatarUrl(mod.Id),
            sourceReportId: report.Id,
            sourceChannelId: channel?.Id ?? report.ChannelId,
            sourceMessageId: report.MessageId);
    }

    /// <summary>
    /// Routes server-wide and silo join request notifications to all eligible admins and silo managers.
    /// </summary>
    public async Task RouteSiloJoinRequestNotificationAsync(
        SiloJoinRequest joinRequest,
        string siloName,
        string requesterName,
        IReadOnlyCollection<string> recipientEmployeeIds,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (joinRequest == null || recipientEmployeeIds == null || recipientEmployeeIds.Count == 0)
        {
            return;
        }

        var recipients = ResolveActiveEmployees(recipientEmployeeIds);
        if (recipients.Count == 0)
        {
            return;
        }

        var tag = ModerationNotificationTags.ForJoinRequest(joinRequest.Id);
        var title = $"Join Request: {siloName}";
        var body = $"{requesterName} requested to join {siloName}.";
        var url = !string.IsNullOrWhiteSpace(joinRequest.SiloId)
            ? $"/admin/moderation?tab=requests&silo={Uri.EscapeDataString(joinRequest.SiloId)}"
            : "/admin/moderation?tab=requests";

        await DispatchModerationAlertPushAsync(
            recipients: recipients,
            title: title,
            body: body,
            url: url,
            tag: tag,
            delayedMessageId: tag,
            sentAtUtc: joinRequest.CreatedAtUtc == default ? DateTime.UtcNow : joinRequest.CreatedAtUtc,
            iconResolver: mod => !string.IsNullOrWhiteSpace(joinRequest.EmployeeId)
                ? GenerateAvatarUrl(joinRequest.EmployeeId)
                : (_pushTokenService?.GetDefaultIconUrl(mod.Id) ?? "/spokesapi/Media/Icon"),
            sourceJoinRequestId: joinRequest.Id,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Routes new silo creation request notifications to all eligible server admins and Silos.ManageAll users.
    /// </summary>
    public async Task RouteSiloCreationRequestNotificationAsync(
        SiloCreationRequest creationRequest,
        string requesterName,
        IReadOnlyCollection<string> recipientEmployeeIds,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (creationRequest == null || recipientEmployeeIds == null || recipientEmployeeIds.Count == 0)
        {
            return;
        }

        var recipients = ResolveActiveEmployees(recipientEmployeeIds);
        if (recipients.Count == 0)
        {
            return;
        }

        var siloName = string.IsNullOrWhiteSpace(creationRequest.RequestedName) ? "New Silo" : creationRequest.RequestedName.Trim();
        var tag = ModerationNotificationTags.ForSiloCreationRequest(creationRequest.Id);
        var title = $"New Silo Request: {siloName}";
        var body = $"{requesterName} requested to create a new silo: {siloName}.";

        await DispatchModerationAlertPushAsync(
            recipients: recipients,
            title: title,
            body: body,
            url: "/admin/moderation?tab=silos",
            tag: tag,
            delayedMessageId: tag,
            sentAtUtc: creationRequest.CreatedAtUtc == default ? DateTime.UtcNow : creationRequest.CreatedAtUtc,
            iconResolver: mod => !string.IsNullOrWhiteSpace(creationRequest.RequesterEmployeeId)
                ? GenerateAvatarUrl(creationRequest.RequesterEmployeeId)
                : (_pushTokenService?.GetDefaultIconUrl(mod.Id) ?? "/spokesapi/Media/Icon"),
            sourceSiloCreationRequestId: creationRequest.Id,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Sends a silent cross-device clear_notification push for a resolved moderation inbox item
    /// (report, join request, or silo creation request).
    /// </summary>
    public async Task ClearModerationNotificationAsync(
        string threadId,
        IReadOnlyCollection<string> recipientEmployeeIds,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(threadId) || recipientEmployeeIds == null || recipientEmployeeIds.Count == 0)
        {
            return;
        }

        foreach (var userId in recipientEmployeeIds.Distinct(StringComparer.Ordinal))
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (string.IsNullOrWhiteSpace(userId)) continue;

            try
            {
                await _webPush.SendClearNotificationAsync(userId, threadId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to send moderation clear notification for thread {ThreadId} to user {UserId}", threadId, userId);
            }
        }
    }

    private List<Employee> ResolveActiveEmployees(IReadOnlyCollection<string> employeeIds)
    {
        var results = new List<Employee>(employeeIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in employeeIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var emp = _employees.GetById(id);
            if (emp is { IsActive: true, IsSuspended: false, IsBanned: false })
            {
                results.Add(emp);
            }
        }
        return results;
    }

    private async Task DispatchModerationAlertPushAsync(
        IEnumerable<Employee> recipients,
        string title,
        string body,
        string url,
        string tag,
        string delayedMessageId,
        DateTime sentAtUtc,
        Func<Employee, string> iconResolver,
        string? sourceReportId = null,
        string? sourceChannelId = null,
        string? sourceMessageId = null,
        string? sourceJoinRequestId = null,
        string? sourceSiloCreationRequestId = null,
        System.Threading.CancellationToken cancellationToken = default)
    {
        var serverName = _companyProfile.Get()?.CompanyName ?? "Spokes";
        var actions = new object[] { new { action = "open", title = "Review" } };

        foreach (var mod in recipients)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (mod is not { IsActive: true, IsSuspended: false, IsBanned: false }) continue;
            if (!mod.PushNotificationsEnabled || !mod.ModerationNotificationsEnabled) continue;

            var tier = _pushDecision?.DetermineNotificationTier(mod.Id) ?? PresenceTier.All;
            if (tier == PresenceTier.None) continue;

            var badgeCount = GetTotalBadgeCount(mod.Id);
            var request = new PushNotificationRequest
            {
                UserId = mod.Id,
                Title = title,
                Body = body,
                Url = url,
                Icon = iconResolver(mod),
                Tier = tier,
                Tag = tag,
                ThreadId = tag,
                ServerName = serverName,
                Actions = actions,
                Category = "moderation",
                Badge = badgeCount,
                SentAtUtc = sentAtUtc,
                SourceReportId = sourceReportId,
                SourceChannelId = sourceChannelId,
                SourceMessageId = sourceMessageId,
                SourceJoinRequestId = sourceJoinRequestId,
                SourceSiloCreationRequestId = sourceSiloCreationRequestId
            };

            await DispatchPushWithDelayedMobileAsync(
                request,
                tier,
                () => new DelayedMobileNotification(request, delayedMessageId, tag, "Moderation", TimeSpan.FromMinutes(1)));
        }
    }

    private string GenerateAvatarUrl(string senderId)
    {
        return _pushTokenService?.GetAvatarUrl(senderId) ?? $"/spokesapi/Media/Avatar/{senderId}";
    }

    private static string GetInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return $"{parts[0][0]}{parts[1][0]}".ToUpperInvariant();
        }
        return name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();
    }
}
