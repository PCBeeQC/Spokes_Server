using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Communication.Integrations;

public sealed record IntegrationEventEnvelope(
    long SequenceId,
    string EventType,
    string ChannelId,
    string? ActorId,
    string? ActorDisplayName,
    bool IsActorBotOrWebhook,
    DateTime OccurredAtUtc,
    ChatMessage? Message = null,
    string? MessageId = null,
    string? ReactionEmoji = null,
    object? CustomPayload = null);

/// <summary>
/// Canonical singleton event bus bridging <see cref="ChatStateService"/> (and optional module events)
/// to Matrix /sync long-pollers, Native Bot SSE streams, and signed Outgoing Event Webhooks.
/// </summary>
public class IntegrationEventBus : IHostedService, IIntegrationEventPublisher, IDisposable
{
    private const int MaxRingBufferSize = 5000;
    private const int MaxOutgoingQueueSize = 1000;
    private const int MaxConsecutiveFailuresBeforePause = 10;

    private sealed record LiveSubscriberEntry(
        Channel<IntegrationEventEnvelope> Channel,
        string? BotId,
        string? PresentedTokenHash,
        CancellationTokenSource RevocationCts);

    private readonly ChatStateService _chatState;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly OutgoingWebhookRepository _outgoingWebhooks;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EncryptionService _encryption;
    private readonly ILogger<IntegrationEventBus> _logger;
    private readonly Func<SafeExternalHttpPolicy, HttpMessageHandler>? _httpHandlerFactory;
    private readonly BotIntegrationRepository? _bots;

    private readonly object _bufferLock = new();
    private readonly LinkedList<IntegrationEventEnvelope> _ringBuffer = new();
    private long _sequenceCounter;
    private TaskCompletionSource<bool> _signal = CreateSignal();

    private readonly Channel<IntegrationEventEnvelope> _outgoingQueue =
        Channel.CreateBounded<IntegrationEventEnvelope>(new BoundedChannelOptions(MaxOutgoingQueueSize)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<Guid, LiveSubscriberEntry> _liveSubscribers = new();
    private CancellationTokenSource? _workerCts;
    private Task? _outgoingWorkerTask;
    private bool _isSubscribed;

    public IntegrationEventBus(
        ChatStateService chatState,
        ChatChannelRepository channels,
        EmployeeRepository employees,
        OutgoingWebhookRepository outgoingWebhooks,
        CompanyProfileRepository companyProfile,
        EncryptionService encryption,
        ILogger<IntegrationEventBus> logger,
        Func<SafeExternalHttpPolicy, HttpMessageHandler>? httpHandlerFactory = null,
        BotIntegrationRepository? bots = null)
    {
        _chatState = chatState;
        _channels = channels;
        _employees = employees;
        _outgoingWebhooks = outgoingWebhooks;
        _companyProfile = companyProfile;
        _encryption = encryption;
        _logger = logger;
        _httpHandlerFactory = httpHandlerFactory;
        _bots = bots;
    }

    public long CurrentSequence
    {
        get
        {
            lock (_bufferLock) return _sequenceCounter;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureSubscribed();
        _workerCts = new CancellationTokenSource();
        _outgoingWorkerTask = Task.Run(() => RunOutgoingDeliveryLoopAsync(_workerCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        if (_workerCts != null)
        {
            await _workerCts.CancelAsync();
        }
        _outgoingQueue.Writer.TryComplete();
        if (_outgoingWorkerTask != null)
        {
            try
            {
                await _outgoingWorkerTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch
            {
                // Graceful shutdown timeout
            }
        }
    }

    public void EnsureSubscribed()
    {
        if (_isSubscribed) return;
        _isSubscribed = true;

        _chatState.MessageReceived += HandleMessageReceived;
        _chatState.MessageEdited += HandleMessageEdited;
        _chatState.MessageDeleted += HandleMessageDeleted;
        _chatState.MessageModerationDeleted += HandleMessageModerationDeleted;
        _chatState.ReactionAdded += HandleReactionAdded;
        _chatState.ReactionRemoved += HandleReactionRemoved;
        _companyProfile.OnSaved += HandleCompanyProfileSaved;
        if (_bots != null)
        {
            _bots.OnSaved += HandleBotSaved;
            _bots.OnDeleted += HandleBotDeleted;
        }
    }

    private void Unsubscribe()
    {
        if (!_isSubscribed) return;
        _isSubscribed = false;

        _chatState.MessageReceived -= HandleMessageReceived;
        _chatState.MessageEdited -= HandleMessageEdited;
        _chatState.MessageDeleted -= HandleMessageDeleted;
        _chatState.MessageModerationDeleted -= HandleMessageModerationDeleted;
        _chatState.ReactionAdded -= HandleReactionAdded;
        _chatState.ReactionRemoved -= HandleReactionRemoved;
        _companyProfile.OnSaved -= HandleCompanyProfileSaved;
        if (_bots != null)
        {
            _bots.OnSaved -= HandleBotSaved;
            _bots.OnDeleted -= HandleBotDeleted;
        }
    }

    private void HandleCompanyProfileSaved(Spokes_Server.Core.Models.Core.CompanyProfile profile)
    {
        if (profile?.Integrations == null || !profile.Integrations.Enabled || !profile.Integrations.EnableNativeBotApi)
        {
            CancelSubscribers(sub => !string.IsNullOrWhiteSpace(sub.BotId));
        }
    }

    private void HandleBotSaved(BotIntegration bot)
    {
        if (bot == null) return;
        CancelSubscribers(sub =>
            string.Equals(sub.BotId, bot.Id, StringComparison.Ordinal) &&
            (!bot.IsEnabled ||
             !bot.HasScope(IntegrationScopes.ChatRead) ||
             (!string.IsNullOrWhiteSpace(sub.PresentedTokenHash) &&
              !string.Equals(sub.PresentedTokenHash, bot.TokenHash, StringComparison.Ordinal))));
    }

    private void HandleBotDeleted(BotIntegration bot)
    {
        if (bot == null) return;
        CancelSubscribers(sub => string.Equals(sub.BotId, bot.Id, StringComparison.Ordinal));
    }

    private void CancelSubscribers(Func<LiveSubscriberEntry, bool> predicate)
    {
        foreach (var kvp in _liveSubscribers)
        {
            if (predicate(kvp.Value) && _liveSubscribers.TryRemove(kvp.Key, out var removed))
            {
                removed.Channel.Writer.TryComplete();
                try { removed.RevocationCts.Cancel(); } catch { }
            }
        }
    }

    public void PublishCustomEvent(string eventType, string channelId, object payload, string? actorId = null, string? actorDisplayName = null)
    {
        if (string.IsNullOrWhiteSpace(eventType) || string.IsNullOrWhiteSpace(channelId)) return;
        var channel = _channels.GetById(channelId);
        if (channel == null || channel.IsEncrypted) return;

        PublishInternal(
            eventType,
            channelId,
            actorId,
            actorDisplayName,
            isActorIntegration: IntegrationIdentityHelper.IsIntegrationIdentity(actorId),
            customPayload: payload);
    }

    private void HandleMessageReceived(ChatMessage message) =>
        HandleMessageEvent(message, IntegrationEventTypes.MessageCreated);

    private void HandleMessageEdited(ChatMessage message) =>
        HandleMessageEvent(message, IntegrationEventTypes.MessageEdited);

    private void HandleMessageEvent(ChatMessage message, string eventType)
    {
        if (message == null || message.IsEncrypted || message.IsDeleted) return;
        var channel = _channels.GetById(message.ChannelId);
        if (channel == null || channel.IsEncrypted) return;

        var actorName = ResolveSenderDisplayName(message);
        PublishInternal(
            eventType,
            message.ChannelId,
            message.SenderId,
            actorName,
            message.IsIntegrationMessage,
            message: message,
            messageId: message.Id);
    }

    private void HandleMessageDeleted(string channelId, string messageId)
    {
        var channel = _channels.GetById(channelId);
        if (channel == null || channel.IsEncrypted) return;

        PublishInternal(
            IntegrationEventTypes.MessageDeleted,
            channelId,
            actorId: null,
            actorDisplayName: null,
            isActorIntegration: false,
            messageId: messageId);
    }

    private void HandleMessageModerationDeleted(ChatMessage message) =>
        HandleMessageDeleted(message.ChannelId, message.Id);

    private void HandleReactionAdded(string channelId, string messageId, string emoji, string userId, string userName)
    {
        var channel = _channels.GetById(channelId);
        if (channel == null || channel.IsEncrypted) return;

        PublishInternal(
            IntegrationEventTypes.ReactionAdded,
            channelId,
            userId,
            userName,
            IntegrationIdentityHelper.IsIntegrationIdentity(userId),
            messageId: messageId,
            reactionEmoji: emoji);
    }

    private void HandleReactionRemoved(string channelId, string messageId, string emoji, string userId)
    {
        var channel = _channels.GetById(channelId);
        if (channel == null || channel.IsEncrypted) return;

        PublishInternal(
            IntegrationEventTypes.ReactionRemoved,
            channelId,
            userId,
            _employees.GetById(userId)?.FullName,
            IntegrationIdentityHelper.IsIntegrationIdentity(userId),
            messageId: messageId,
            reactionEmoji: emoji);
    }

    private string ResolveSenderDisplayName(ChatMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.IntegrationSenderName)) return message.IntegrationSenderName;
        if (!string.IsNullOrWhiteSpace(message.GuestSenderName)) return message.GuestSenderName;
        return _employees.GetById(message.SenderId)?.FullName ?? "Unknown";
    }

    private void PublishInternal(
        string eventType,
        string channelId,
        string? actorId,
        string? actorDisplayName,
        bool isActorIntegration,
        ChatMessage? message = null,
        string? messageId = null,
        string? reactionEmoji = null,
        object? customPayload = null)
    {
        IntegrationEventEnvelope envelope;
        TaskCompletionSource<bool> previousSignal;

        lock (_bufferLock)
        {
            _sequenceCounter++;
            envelope = new IntegrationEventEnvelope(
                SequenceId: _sequenceCounter,
                EventType: eventType,
                ChannelId: channelId,
                ActorId: actorId,
                ActorDisplayName: actorDisplayName,
                IsActorBotOrWebhook: isActorIntegration,
                OccurredAtUtc: DateTime.UtcNow,
                Message: message,
                MessageId: messageId ?? message?.Id,
                ReactionEmoji: reactionEmoji,
                CustomPayload: customPayload);

            _ringBuffer.AddLast(envelope);
            while (_ringBuffer.Count > MaxRingBufferSize)
            {
                _ringBuffer.RemoveFirst();
            }

            previousSignal = _signal;
            _signal = CreateSignal();
        }

        previousSignal.TrySetResult(true);

        foreach (var sub in _liveSubscribers.Values)
        {
            sub.Channel.Writer.TryWrite(envelope);
        }

        _outgoingQueue.Writer.TryWrite(envelope);
    }

    /// <summary>
    /// Long-polls for matching events strictly newer than <paramref name="sinceSequence"/>.
    /// Powers Matrix <c>GET /_matrix/client/v3/sync</c> with zero busy-wait CPU overhead.
    /// </summary>
    public async Task<(IReadOnlyList<IntegrationEventEnvelope> Events, long NextSequence)> WaitForEventsAsync(
        long sinceSequence,
        Func<IntegrationEventEnvelope, bool> filter,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            List<IntegrationEventEnvelope> matched;
            long currentSeq;
            Task waitTask;

            lock (_bufferLock)
            {
                currentSeq = _sequenceCounter;
                matched = [];
                foreach (var item in _ringBuffer)
                {
                    if (item.SequenceId > sinceSequence && filter(item))
                    {
                        matched.Add(item);
                    }
                }
                waitTask = _signal.Task;
            }

            if (matched.Count > 0)
            {
                return (matched, currentSeq);
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero || cancellationToken.IsCancellationRequested)
            {
                return ([], currentSeq);
            }

            try
            {
                await waitTask.WaitAsync(remaining, cancellationToken);
            }
            catch (TimeoutException)
            {
                return ([], CurrentSequence);
            }
            catch (OperationCanceledException)
            {
                return ([], CurrentSequence);
            }
        }
    }

    /// <summary>
    /// Creates a revocation-aware live bounded stream for Native Bot Server-Sent Events,
    /// returning a <see cref="CancellationToken"/> that fires immediately if the bot is disabled,
    /// deleted, rotated, loses <c>chat:read</c>, or the Native Bot API is turned off.
    /// </summary>
    public (Guid SubscriptionId, IReadOnlyList<IntegrationEventEnvelope> Backlog, ChannelReader<IntegrationEventEnvelope> Reader, CancellationToken RevocationToken) SubscribeForBot(
        long sinceSequence,
        Func<IntegrationEventEnvelope, bool> filter,
        string? botId,
        string? presentedTokenHash)
    {
        EnsureSubscribed();
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<IntegrationEventEnvelope>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        var revocationCts = new CancellationTokenSource();
        var entry = new LiveSubscriberEntry(channel, botId, presentedTokenHash, revocationCts);

        List<IntegrationEventEnvelope> backlog = [];
        lock (_bufferLock)
        {
            _liveSubscribers[id] = entry;
            if (sinceSequence > 0)
            {
                foreach (var item in _ringBuffer)
                {
                    if (item.SequenceId > sinceSequence && filter(item))
                    {
                        backlog.Add(item);
                    }
                }
            }
        }

        return (id, backlog, channel.Reader, revocationCts.Token);
    }

    public void UnsubscribeStream(Guid subscriptionId)
    {
        if (_liveSubscribers.TryRemove(subscriptionId, out var entry))
        {
            entry.Channel.Writer.TryComplete();
            try { entry.RevocationCts.Dispose(); } catch { }
        }
    }

    private async Task RunOutgoingDeliveryLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var ev in _outgoingQueue.Reader.ReadAllAsync(ct))
            {
                try
                {
                    await DispatchOutgoingWebhooksAsync(ev, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[Integrations] Outgoing webhook dispatch error for event {EventType} seq {Seq}", ev.EventType, ev.SequenceId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    public async Task DispatchOutgoingWebhooksAsync(IntegrationEventEnvelope ev, CancellationToken ct = default)
    {
        var config = _companyProfile.Get().Integrations;
        if (!config.Enabled || !config.EnableOutgoingWebhooks) return;

        var webhooks = _outgoingWebhooks.GetForChannel(ev.ChannelId, enabledOnly: true);
        if (webhooks.Count == 0) return;

        var policy = SafeExternalHttpPolicy.FromIntegrationsConfig(config);

        foreach (var webhook in webhooks)
        {
            if (ct.IsCancellationRequested) break;
            if (webhook.SubscribedEvents == null ||
                !webhook.SubscribedEvents.Contains(ev.EventType, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ev.IsActorBotOrWebhook && !webhook.IncludeBotMessages)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(webhook.TriggerPrefix) &&
                (ev.Message == null ||
                 !ev.Message.Content.TrimStart().StartsWith(webhook.TriggerPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            await DeliverWithRetriesAsync(webhook, ev, policy, ct);
        }
    }

    public async Task<OutgoingWebhookDeliveryResult> DeliverSingleAsync(
        OutgoingWebhook webhook,
        object payload,
        string eventType,
        SafeExternalHttpPolicy policy,
        CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var secret = _encryption.Decrypt(webhook.EncryptedSigningSecret);
        var signature = ComputeHmacSha256(secret, json);

        var started = DateTime.UtcNow;
        try
        {
            using var handler = _httpHandlerFactory != null
                ? _httpHandlerFactory(policy)
                : new SafeExternalHttpHandler(
                    maxRedirects: 2,
                    requireHttps: false,
                    allowRedirects: true,
                    policy: policy,
                    automaticDecompression: DecompressionMethods.None);
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(8),
                MaxResponseContentBufferSize = 16 * 1024
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, webhook.TargetUrl);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            request.Headers.Add("User-Agent", "Spokes-Webhook/1.0");
            request.Headers.Add("X-Spokes-Event", eventType);
            request.Headers.Add("X-Spokes-Delivery", Guid.NewGuid().ToString("N"));
            request.Headers.Add("X-Spokes-Signature-256", $"sha256={signature}");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var elapsedMs = (int)Math.Round((DateTime.UtcNow - started).TotalMilliseconds);
            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                return new OutgoingWebhookDeliveryResult(true, statusCode, elapsedMs, null);
            }

            string? snippet = null;
            try
            {
                using var snippetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                snippetCts.CancelAfter(TimeSpan.FromSeconds(2));
                await using var stream = await response.Content.ReadAsStreamAsync(snippetCts.Token);
                var buf = new byte[1024];
                int totalRead = 0;
                while (totalRead < buf.Length)
                {
                    int read = await stream.ReadAsync(buf.AsMemory(totalRead, buf.Length - totalRead), snippetCts.Token);
                    if (read <= 0) break;
                    totalRead += read;
                }
                if (totalRead > 0)
                {
                    var body = Encoding.UTF8.GetString(buf, 0, totalRead);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        snippet = body.Length > 200 ? body[..200] : body;
                    }
                }
            }
            catch { }

            return new OutgoingWebhookDeliveryResult(false, statusCode, elapsedMs, $"HTTP {statusCode}{(snippet != null ? $": {snippet}" : string.Empty)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var elapsedMs = (int)Math.Round((DateTime.UtcNow - started).TotalMilliseconds);
            return new OutgoingWebhookDeliveryResult(false, null, elapsedMs, ex.Message);
        }
    }

    private async Task DeliverWithRetriesAsync(
        OutgoingWebhook webhook,
        IntegrationEventEnvelope ev,
        SafeExternalHttpPolicy policy,
        CancellationToken ct)
    {
        var payload = BuildOutgoingPayload(ev);
        OutgoingWebhookDeliveryResult lastResult = new(false, null, 0, "Not attempted");

        int[] delaysMs = [0, 1000, 3000];
        for (int attempt = 0; attempt < delaysMs.Length; attempt++)
        {
            if (delaysMs[attempt] > 0)
            {
                await Task.Delay(delaysMs[attempt], ct);
            }

            lastResult = await DeliverSingleAsync(webhook, payload, ev.EventType, policy, ct);
            if (lastResult.Success)
            {
                break;
            }

            // Do not retry 4xx client errors or SSRF policy rejections
            if (lastResult.StatusCode is >= 400 and < 500 ||
                (lastResult.ErrorMessage?.Contains("Blocked outbound", StringComparison.OrdinalIgnoreCase) == true))
            {
                break;
            }
        }

        webhook.LastDeliveredAt = DateTime.UtcNow;
        webhook.LastDeliveryStatusCode = lastResult.StatusCode;
        webhook.LastDeliveryError = lastResult.Success ? null : lastResult.ErrorMessage;
        webhook.ConsecutiveFailures = lastResult.Success ? 0 : webhook.ConsecutiveFailures + 1;

        if (webhook.ConsecutiveFailures >= MaxConsecutiveFailuresBeforePause)
        {
            webhook.IsEnabled = false;
            webhook.LastDeliveryError = $"Auto-paused after {webhook.ConsecutiveFailures} consecutive failures. Last error: {lastResult.ErrorMessage}";
            _logger.LogWarning("[Integrations] Auto-paused OutgoingWebhook {WebhookId} ({Name}) after repeated failures", webhook.Id, webhook.Name);
        }

        _outgoingWebhooks.Save(webhook);
    }

    private object BuildOutgoingPayload(IntegrationEventEnvelope ev)
    {
        var channel = _channels.GetById(ev.ChannelId);
        return new
        {
            id = ev.SequenceId,
            @event = ev.EventType,
            timestamp = ev.OccurredAtUtc,
            channel = new
            {
                id = ev.ChannelId,
                name = channel?.Name ?? ev.ChannelId,
                type = channel?.ChannelType ?? ChatChannelType.General
            },
            actor = ev.ActorId == null ? null : new
            {
                id = ev.ActorId,
                displayName = ev.ActorDisplayName,
                isIntegration = ev.IsActorBotOrWebhook
            },
            message = ev.Message == null ? null : new
            {
                id = ev.Message.Id,
                content = ev.Message.Content,
                replyToId = ev.Message.ReplyToId,
                sentAt = ev.Message.SentAt,
                editedAt = ev.Message.EditedAt,
                embeds = ev.Message.Embeds,
                attachments = ev.Message.Attachments.Select(a => new
                {
                    a.Id,
                    a.FileName,
                    a.ContentType,
                    a.FileSizeBytes
                })
            },
            messageId = ev.MessageId,
            reaction = ev.ReactionEmoji,
            data = ev.CustomPayload
        };
    }

    public static string ComputeHmacSha256(string secret, string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret ?? string.Empty));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static TaskCompletionSource<bool> CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        Unsubscribe();
        _workerCts?.Dispose();
    }
}

public sealed record OutgoingWebhookDeliveryResult(
    bool Success,
    int? StatusCode,
    int ElapsedMs,
    string? ErrorMessage);
