using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Communication.Integrations;

public sealed record CreatedWebhookResult(ChannelWebhook Webhook, string PlaintextToken);
public sealed record CreatedBotResult(BotIntegration Bot, string PlaintextToken);
public sealed record CreatedOutgoingWebhookResult(OutgoingWebhook Webhook, string PlaintextSecret);

public sealed record BotConnectionDetails(
    string BaseUrl,
    string MatrixServerName,
    string MatrixUserId,
    string NativeApiBaseUrl,
    List<BotRoomMapping> Rooms);

public sealed record BotRoomMapping(string ChannelId, string ChannelName, string MatrixRoomId);

/// <summary>
/// Canonical lifecycle service for Bots, Channel Incoming Webhooks, and Outgoing Event Webhooks.
/// Handles secure token generation/rotation, SHA-256 hashing, channel encryption guardrails,
/// Matrix/Native connection snippet generation, and live test diagnostics.
/// </summary>
public class IntegrationManagementService
{
    public const int MaxWebhooksPerChannel = 20;
    public const int MaxAvatarBytes = 4 * 1024 * 1024;
    private const string AvatarFileName = "avatar.png";

    private readonly ChannelWebhookRepository _webhooks;
    private readonly BotIntegrationRepository _bots;
    private readonly OutgoingWebhookRepository _outgoingWebhooks;
    private readonly ChatChannelRepository _channels;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly SystemConfigRepository _systemConfig;
    private readonly EncryptionService _encryption;
    private readonly IntegrationEventBus _eventBus;
    private readonly IntegrationChatService _integrationChat;
    private readonly EmployeeRepository? _employees;
    private readonly IChatAuthorizationService? _chatAuth;
    private readonly IFileService? _fileService;
    private readonly DiskPersistenceService? _persistence;

    public IntegrationManagementService(
        ChannelWebhookRepository webhooks,
        BotIntegrationRepository bots,
        OutgoingWebhookRepository outgoingWebhooks,
        ChatChannelRepository channels,
        CompanyProfileRepository companyProfile,
        SystemConfigRepository systemConfig,
        EncryptionService encryption,
        IntegrationEventBus eventBus,
        IntegrationChatService integrationChat,
        EmployeeRepository? employees = null,
        IChatAuthorizationService? chatAuth = null,
        IFileService? fileService = null,
        DiskPersistenceService? persistence = null)
    {
        _webhooks = webhooks;
        _bots = bots;
        _outgoingWebhooks = outgoingWebhooks;
        _channels = channels;
        _companyProfile = companyProfile;
        _systemConfig = systemConfig;
        _encryption = encryption;
        _eventBus = eventBus;
        _integrationChat = integrationChat;
        _employees = employees;
        _chatAuth = chatAuth;
        _fileService = fileService;
        _persistence = persistence;
    }

    private Employee? ResolveLiveActor(string? actorUserId) =>
        DomainActorGuard.ResolveLiveActor(_employees, actorUserId);

    private bool TryRequireEffectiveAdmin(string? actorUserId, out Employee? actor, out string error)
    {
        actor = ResolveLiveActor(actorUserId);
        if (actor is not { IsEffectiveAdmin: true })
        {
            error = "Global administrator privileges are required for this operation.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private bool CanActorManageChannelIntegrations(Employee? actor, ChatChannel? channel)
    {
        if (actor is not { IsActiveUnsuspended: true } || channel == null)
        {
            return false;
        }

        if (actor.IsEffectiveAdmin)
        {
            return true;
        }

        if (_chatAuth != null)
        {
            return _chatAuth.CanUserManageChannelIntegrations(channel, actor);
        }

        return false;
    }

    private static bool IsBotAllowedInChannelSilo(BotIntegration bot, ChatChannel channel)
    {
        if (bot.AllowedSiloIds == null || bot.AllowedSiloIds.Count == 0)
        {
            return true;
        }

        var channelSiloId = SiloConstants.NormalizeSiloId(channel.SiloId);
        return bot.AllowedSiloIds.Any(s => string.Equals(SiloConstants.NormalizeSiloId(s), channelSiloId, StringComparison.Ordinal));
    }

    private int? NormalizeWebhookRateLimitForActor(int? requestedRateLimit, Employee actor)
    {
        var normalized = NormalizeRateLimit(requestedRateLimit);
        if (!normalized.HasValue || actor.IsEffectiveAdmin)
        {
            return normalized;
        }

        int maxNonAdminRate = Math.Max(60, _companyProfile.Get().Integrations.DefaultWebhookRateLimitPerMinute);
        return Math.Min(normalized.Value, maxNonAdminRate);
    }

    private bool TryResolveManagedWebhookChannel(
        string channelId,
        string actorUserId,
        bool requireActiveUnencrypted,
        out Employee? actor,
        out ChatChannel? channel,
        out string error,
        out string code)
    {
        actor = ResolveLiveActor(actorUserId);
        channel = _channels.GetById(channelId);
        error = string.Empty;
        code = string.Empty;

        if (requireActiveUnencrypted)
        {
            if (channel == null || channel.IsArchived)
            {
                error = "Channel not found or archived.";
                code = "NOT_FOUND";
                return false;
            }
            if (channel.ChannelType is ChatChannelType.Direct or ChatChannelType.Group)
            {
                error = "Incoming webhooks are not supported on direct or private group chats.";
                code = "FORBIDDEN";
                return false;
            }
            if (channel.IsEncrypted)
            {
                error = "Incoming webhooks cannot be used on encrypted channels.";
                code = "ENCRYPTED_CHANNEL";
                return false;
            }
        }

        if (actor is not { IsEffectiveAdmin: true } && !CanActorManageChannelIntegrations(actor, channel))
        {
            error = "You do not have permission to manage webhooks in this channel.";
            code = "FORBIDDEN";
            return false;
        }

        return true;
    }

    // ───────────────────────── Incoming Webhooks ─────────────────────────

    public SpokesResult<CreatedWebhookResult> CreateChannelWebhook(
        string channelId,
        string name,
        string createdByUserId,
        string? description = null,
        string? avatarUrl = null,
        string? profileColor = null,
        bool allowUsernameOverride = true,
        bool allowAvatarOverride = true,
        int? rateLimitPerMinute = null)
    {
        if (!TryResolveManagedWebhookChannel(channelId, createdByUserId, requireActiveUnencrypted: true, out var actor, out _, out var err, out var code))
        {
            return SpokesResult<CreatedWebhookResult>.Failure(err, code);
        }
        if (_webhooks.GetByChannel(channelId).Count >= MaxWebhooksPerChannel)
        {
            return SpokesResult<CreatedWebhookResult>.Failure($"This channel has reached the maximum of {MaxWebhooksPerChannel} incoming webhooks.", "LIMIT_REACHED");
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            return SpokesResult<CreatedWebhookResult>.Failure("Webhook name is required.", "INVALID_NAME");
        }

        var rawToken = GenerateSecureToken("spk_wh_");
        var webhook = new ChannelWebhook
        {
            ChannelId = channelId,
            Name = name.Trim()[..Math.Min(name.Trim().Length, 64)],
            Description = (description ?? string.Empty).Trim(),
            AvatarUrl = ChatEmbedSanitizer.SanitizeExternalUrl(avatarUrl),
            ProfileColor = HexColorHelper.NormalizeOrDefault(profileColor, IntegrationIdentityHelper.DefaultWebhookColor),
            TokenHash = IntegrationBotAuthHandler.ComputeTokenHash(rawToken),
            TokenPrefix = rawToken[..Math.Min(rawToken.Length, 14)],
            AllowUsernameOverride = allowUsernameOverride,
            AllowAvatarOverride = allowAvatarOverride,
            IsEnabled = true,
            CreatedByUserId = actor!.Id,
            CreatedAt = DateTime.UtcNow,
            RateLimitPerMinute = NormalizeWebhookRateLimitForActor(rateLimitPerMinute, actor)
        };

        _webhooks.Save(webhook);
        return SpokesResult<CreatedWebhookResult>.Success(new CreatedWebhookResult(webhook, rawToken));
    }

    public SpokesResult<ChannelWebhook> UpdateChannelWebhook(ChannelWebhook updated, string actorUserId)
    {
        var existing = updated != null && !string.IsNullOrWhiteSpace(updated.Id) ? _webhooks.GetById(updated.Id) : null;
        if (existing == null)
        {
            return SpokesResult<ChannelWebhook>.Failure("Webhook not found.", "NOT_FOUND");
        }
        if (!TryResolveManagedWebhookChannel(existing.ChannelId, actorUserId, requireActiveUnencrypted: true, out var actor, out _, out var err, out var code))
        {
            return SpokesResult<ChannelWebhook>.Failure(err, code);
        }
        if (string.IsNullOrWhiteSpace(updated!.Name))
        {
            return SpokesResult<ChannelWebhook>.Failure("Webhook name is required.", "INVALID_NAME");
        }

        existing.Name = updated.Name.Trim()[..Math.Min(updated.Name.Trim().Length, 64)];
        existing.Description = (updated.Description ?? string.Empty).Trim();
        existing.AvatarUrl = ChatEmbedSanitizer.SanitizeExternalUrl(updated.AvatarUrl);
        existing.ProfileColor = HexColorHelper.NormalizeOrDefault(updated.ProfileColor, existing.ProfileColor);
        existing.AllowUsernameOverride = updated.AllowUsernameOverride;
        existing.AllowAvatarOverride = updated.AllowAvatarOverride;
        existing.RateLimitPerMinute = NormalizeWebhookRateLimitForActor(updated.RateLimitPerMinute, actor!);

        _webhooks.Save(existing);
        return SpokesResult<ChannelWebhook>.Success(existing);
    }

    public SpokesResult<ChannelWebhook> ToggleChannelWebhookEnabled(string webhookId, bool isEnabled, string actorUserId)
    {
        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null)
        {
            return SpokesResult<ChannelWebhook>.Failure("Webhook not found.", "NOT_FOUND");
        }
        if (!TryResolveManagedWebhookChannel(webhook.ChannelId, actorUserId, requireActiveUnencrypted: isEnabled, out _, out _, out var err, out var code))
        {
            return SpokesResult<ChannelWebhook>.Failure(err, code);
        }

        webhook.IsEnabled = isEnabled;
        _webhooks.Save(webhook);
        return SpokesResult<ChannelWebhook>.Success(webhook);
    }

    public SpokesResult DeleteChannelWebhook(string webhookId, string actorUserId)
    {
        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null)
        {
            return SpokesResult.Failure("Webhook not found.", "NOT_FOUND");
        }
        if (!TryResolveManagedWebhookChannel(webhook.ChannelId, actorUserId, requireActiveUnencrypted: false, out _, out _, out var err, out var code))
        {
            return SpokesResult.Failure(err, code);
        }

        _webhooks.Delete(webhook.Id);
        _fileService?.DeleteIntegrationAvatarDirectory(IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id));
        return SpokesResult.Success();
    }

    public async Task<SpokesResult<ChannelWebhook>> SaveWebhookAvatarAsync(string webhookId, string dataUrlOrBase64, string actorUserId)
    {
        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null)
        {
            return SpokesResult<ChannelWebhook>.Failure("Webhook not found.", "NOT_FOUND");
        }
        if (!TryResolveManagedWebhookChannel(webhook.ChannelId, actorUserId, requireActiveUnencrypted: true, out _, out _, out var err, out var code))
        {
            return SpokesResult<ChannelWebhook>.Failure(err, code);
        }
        if (_fileService == null || _persistence == null)
        {
            return SpokesResult<ChannelWebhook>.Failure("Avatar storage service is unavailable.", "STORAGE_UNAVAILABLE");
        }
        if (!TryDecodeAvatarImageBytes(dataUrlOrBase64, out var bytes, out var decodeError))
        {
            return SpokesResult<ChannelWebhook>.Failure(decodeError, "INVALID_IMAGE");
        }

        var senderId = IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id);
        var filePath = _fileService.GetIntegrationAvatarPhysicalPath(senderId, AvatarFileName);
        _persistence.QueueWriteBytes(filePath, bytes);
        await _persistence.FlushAllAsync();

        webhook.AvatarFile = AvatarFileName;
        webhook.AvatarUrl = null;
        webhook.AvatarVersion++;
        _webhooks.Save(webhook);
        return SpokesResult<ChannelWebhook>.Success(webhook);
    }

    public async Task<SpokesResult<ChannelWebhook>> RemoveWebhookAvatarAsync(string webhookId, string actorUserId)
    {
        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null)
        {
            return SpokesResult<ChannelWebhook>.Failure("Webhook not found.", "NOT_FOUND");
        }
        if (!TryResolveManagedWebhookChannel(webhook.ChannelId, actorUserId, requireActiveUnencrypted: true, out _, out _, out var err, out var code))
        {
            return SpokesResult<ChannelWebhook>.Failure(err, code);
        }

        var senderId = IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id);
        if (_fileService != null && _persistence != null && !string.IsNullOrEmpty(webhook.AvatarFile))
        {
            var filePath = _fileService.GetIntegrationAvatarPhysicalPath(senderId, webhook.AvatarFile);
            _persistence.QueueDelete(filePath);
            await _persistence.FlushAllAsync();
        }
        _fileService?.DeleteIntegrationAvatarDirectory(senderId);

        webhook.AvatarFile = null;
        webhook.AvatarUrl = null;
        webhook.AvatarVersion++;
        _webhooks.Save(webhook);
        return SpokesResult<ChannelWebhook>.Success(webhook);
    }

    public SpokesResult<CreatedWebhookResult> RotateWebhookToken(string webhookId, string actorUserId)
    {
        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null)
        {
            return SpokesResult<CreatedWebhookResult>.Failure("Webhook not found.", "NOT_FOUND");
        }
        if (!TryResolveManagedWebhookChannel(webhook.ChannelId, actorUserId, requireActiveUnencrypted: true, out _, out _, out var err, out var code))
        {
            return SpokesResult<CreatedWebhookResult>.Failure(err, code);
        }

        var rawToken = GenerateSecureToken("spk_wh_");
        webhook.TokenHash = IntegrationBotAuthHandler.ComputeTokenHash(rawToken);
        webhook.TokenPrefix = rawToken[..Math.Min(rawToken.Length, 14)];
        _webhooks.Save(webhook);
        return SpokesResult<CreatedWebhookResult>.Success(new CreatedWebhookResult(webhook, rawToken));
    }

    public ChannelWebhook? ValidateWebhookToken(string webhookId, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(webhookId) || string.IsNullOrWhiteSpace(rawToken)) return null;
        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null || !webhook.IsEnabled || string.IsNullOrWhiteSpace(webhook.TokenHash)) return null;

        var incomingHash = IntegrationBotAuthHandler.ComputeTokenHash(rawToken);
        var a = Encoding.UTF8.GetBytes(webhook.TokenHash);
        var b = Encoding.UTF8.GetBytes(incomingHash);
        if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
        {
            return null;
        }
        return webhook;
    }

    public Task<SpokesResult<ChatMessage>> SendTestWebhookMessageAsync(string webhookId, string actorUserId, CancellationToken ct = default)
    {
        var config = _companyProfile.Get().Integrations;
        if (!config.Enabled || !config.EnableIncomingWebhooks)
        {
            return Task.FromResult(SpokesResult<ChatMessage>.Failure("Incoming webhooks are disabled on this server.", "FORBIDDEN"));
        }

        var webhook = _webhooks.GetById(webhookId);
        if (webhook == null)
        {
            return Task.FromResult(SpokesResult<ChatMessage>.Failure("Webhook not found.", "NOT_FOUND"));
        }
        if (!webhook.IsEnabled)
        {
            return Task.FromResult(SpokesResult<ChatMessage>.Failure("This webhook is currently paused.", "FORBIDDEN"));
        }

        var actor = ResolveLiveActor(actorUserId);
        var channel = _channels.GetById(webhook.ChannelId);
        if (!CanActorManageChannelIntegrations(actor, channel))
        {
            return Task.FromResult(SpokesResult<ChatMessage>.Failure("You do not have permission to test this webhook.", "FORBIDDEN"));
        }

        var embed = new ChatMessageEmbed
        {
            Title = "Webhook Connection Verified",
            Description = $"**{webhook.Name}** is connected and ready to deliver Discord, Slack, and GitHub/Gitea alerts into this channel.",
            ColorHex = webhook.ProfileColor,
            Timestamp = DateTime.UtcNow,
            Footer = new ChatEmbedFooter { Text = "Spokes Integrations Test" }
        };

        return _integrationChat.SendWebhookMessageAsync(webhook, content: null, embeds: [embed], ct: ct);
    }

    // ───────────────────────── Interactive Bots ─────────────────────────

    public SpokesResult<CreatedBotResult> CreateBot(
        string displayName,
        string handle,
        string createdByUserId,
        string? description = null,
        string? avatarUrl = null,
        string? profileColor = null,
        bool allowDirectMessages = false,
        bool receiveOtherBotMessages = false,
        IEnumerable<string>? allowedChannelIds = null,
        IEnumerable<string>? scopes = null,
        int? rateLimitPerMinute = null,
        IEnumerable<string>? allowedSiloIds = null,
        bool allowChannelManagerAssignment = false)
    {
        if (!TryRequireEffectiveAdmin(createdByUserId, out var admin, out var authError))
        {
            return SpokesResult<CreatedBotResult>.Failure(authError, "FORBIDDEN");
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            return SpokesResult<CreatedBotResult>.Failure("Bot display name is required.", "INVALID_NAME");
        }

        var normalizedHandle = IntegrationIdentityHelper.NormalizeHandle(handle);
        if (!IntegrationIdentityHelper.IsValidHandle(normalizedHandle))
        {
            return SpokesResult<CreatedBotResult>.Failure("Bot handle must be 2–32 lowercase characters (a-z, 0-9, ., _, -).", "INVALID_HANDLE");
        }

        if (_bots.GetByHandle(normalizedHandle) != null)
        {
            return SpokesResult<CreatedBotResult>.Failure($"A bot with handle '@{normalizedHandle}' already exists.", "DUPLICATE_HANDLE");
        }

        var validatedChannels = FilterAllowedUnencryptedChannels(allowedChannelIds);
        var normalizedSilos = NormalizeSiloIds(allowedSiloIds);
        var rawToken = GenerateSecureToken("spk_bot_");

        var bot = new BotIntegration
        {
            DisplayName = displayName.Trim()[..Math.Min(displayName.Trim().Length, 64)],
            Handle = normalizedHandle,
            Description = (description ?? string.Empty).Trim(),
            AvatarUrl = ChatEmbedSanitizer.SanitizeExternalUrl(avatarUrl),
            ProfileColor = HexColorHelper.NormalizeOrDefault(profileColor, IntegrationIdentityHelper.DefaultBotColor),
            TokenHash = IntegrationBotAuthHandler.ComputeTokenHash(rawToken),
            TokenPrefix = rawToken[..Math.Min(rawToken.Length, 15)],
            IsEnabled = true,
            AllowDirectMessages = allowDirectMessages,
            ReceiveOtherBotMessages = receiveOtherBotMessages,
            AllowedChannelIds = validatedChannels,
            AllowedSiloIds = normalizedSilos,
            AllowChannelManagerAssignment = allowChannelManagerAssignment,
            Scopes = scopes != null && scopes.Any()
                ? scopes.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : [.. IntegrationScopes.DefaultBotScopes],
            CreatedByUserId = admin!.Id,
            CreatedAt = DateTime.UtcNow,
            RateLimitPerMinute = NormalizeRateLimit(rateLimitPerMinute)
        };

        _bots.Save(bot);
        return SpokesResult<CreatedBotResult>.Success(new CreatedBotResult(bot, rawToken));
    }

    public SpokesResult<BotIntegration> UpdateBot(BotIntegration updated, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<BotIntegration>.Failure(authError, "FORBIDDEN");
        }

        var existing = _bots.GetById(updated.Id);
        if (existing == null)
        {
            return SpokesResult<BotIntegration>.Failure("Bot not found.", "NOT_FOUND");
        }

        if (string.IsNullOrWhiteSpace(updated.DisplayName))
        {
            return SpokesResult<BotIntegration>.Failure("Bot display name is required.", "INVALID_NAME");
        }

        var normalizedHandle = IntegrationIdentityHelper.NormalizeHandle(updated.Handle);
        if (!IntegrationIdentityHelper.IsValidHandle(normalizedHandle))
        {
            return SpokesResult<BotIntegration>.Failure("Bot handle must be 2–32 lowercase characters (a-z, 0-9, ., _, -).", "INVALID_HANDLE");
        }

        var duplicate = _bots.GetByHandle(normalizedHandle);
        if (duplicate != null && !string.Equals(duplicate.Id, existing.Id, StringComparison.Ordinal))
        {
            return SpokesResult<BotIntegration>.Failure($"Handle '@{normalizedHandle}' is already in use.", "DUPLICATE_HANDLE");
        }

        existing.DisplayName = updated.DisplayName.Trim()[..Math.Min(updated.DisplayName.Trim().Length, 64)];
        existing.Handle = normalizedHandle;
        existing.Description = (updated.Description ?? string.Empty).Trim();
        existing.AvatarUrl = ChatEmbedSanitizer.SanitizeExternalUrl(updated.AvatarUrl);
        existing.ProfileColor = HexColorHelper.NormalizeOrDefault(updated.ProfileColor, existing.ProfileColor);
        existing.IsEnabled = updated.IsEnabled;
        existing.AllowDirectMessages = updated.AllowDirectMessages;
        existing.ReceiveOtherBotMessages = updated.ReceiveOtherBotMessages;
        existing.AllowedChannelIds = FilterAllowedUnencryptedChannels(updated.AllowedChannelIds);
        existing.AllowedSiloIds = NormalizeSiloIds(updated.AllowedSiloIds);
        existing.AllowChannelManagerAssignment = updated.AllowChannelManagerAssignment;
        existing.Scopes = updated.Scopes != null && updated.Scopes.Count > 0
            ? updated.Scopes.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [.. IntegrationScopes.DefaultBotScopes];
        existing.RateLimitPerMinute = NormalizeRateLimit(updated.RateLimitPerMinute);

        _bots.Save(existing);
        return SpokesResult<BotIntegration>.Success(existing);
    }

    public SpokesResult<BotIntegration> ToggleBotEnabled(string botId, bool isEnabled, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<BotIntegration>.Failure(authError, "FORBIDDEN");
        }

        var bot = _bots.GetById(botId);
        if (bot == null)
        {
            return SpokesResult<BotIntegration>.Failure("Bot not found.", "NOT_FOUND");
        }

        bot.IsEnabled = isEnabled;
        _bots.Save(bot);
        return SpokesResult<BotIntegration>.Success(bot);
    }

    public SpokesResult DeleteBot(string botId, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult.Failure(authError, "FORBIDDEN");
        }

        var bot = _bots.GetById(botId);
        if (bot == null)
        {
            return SpokesResult.Failure("Bot not found.", "NOT_FOUND");
        }

        _bots.Delete(bot.Id);
        _fileService?.DeleteIntegrationAvatarDirectory(IntegrationIdentityHelper.ToBotSenderId(bot.Id));
        return SpokesResult.Success();
    }

    public async Task<SpokesResult<BotIntegration>> SaveBotAvatarAsync(string botId, string dataUrlOrBase64, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<BotIntegration>.Failure(authError, "FORBIDDEN");
        }

        var bot = _bots.GetById(botId);
        if (bot == null)
        {
            return SpokesResult<BotIntegration>.Failure("Bot not found.", "NOT_FOUND");
        }
        if (_fileService == null || _persistence == null)
        {
            return SpokesResult<BotIntegration>.Failure("Avatar storage service is unavailable.", "STORAGE_UNAVAILABLE");
        }
        if (!TryDecodeAvatarImageBytes(dataUrlOrBase64, out var bytes, out var decodeError))
        {
            return SpokesResult<BotIntegration>.Failure(decodeError, "INVALID_IMAGE");
        }

        var senderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        var filePath = _fileService.GetIntegrationAvatarPhysicalPath(senderId, AvatarFileName);
        _persistence.QueueWriteBytes(filePath, bytes);
        await _persistence.FlushAllAsync();

        bot.AvatarFile = AvatarFileName;
        bot.AvatarUrl = null;
        bot.AvatarVersion++;
        _bots.Save(bot);
        return SpokesResult<BotIntegration>.Success(bot);
    }

    public async Task<SpokesResult<BotIntegration>> RemoveBotAvatarAsync(string botId, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<BotIntegration>.Failure(authError, "FORBIDDEN");
        }

        var bot = _bots.GetById(botId);
        if (bot == null)
        {
            return SpokesResult<BotIntegration>.Failure("Bot not found.", "NOT_FOUND");
        }

        var senderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        if (_fileService != null && _persistence != null && !string.IsNullOrEmpty(bot.AvatarFile))
        {
            var filePath = _fileService.GetIntegrationAvatarPhysicalPath(senderId, bot.AvatarFile);
            _persistence.QueueDelete(filePath);
            await _persistence.FlushAllAsync();
        }
        _fileService?.DeleteIntegrationAvatarDirectory(senderId);

        bot.AvatarFile = null;
        bot.AvatarUrl = null;
        bot.AvatarVersion++;
        _bots.Save(bot);
        return SpokesResult<BotIntegration>.Success(bot);
    }

    private static bool TryDecodeAvatarImageBytes(string? dataUrlOrBase64, out byte[] bytes, out string error)
    {
        bytes = [];
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(dataUrlOrBase64))
        {
            error = "Avatar image data is required.";
            return false;
        }

        var payload = dataUrlOrBase64.Trim();
        var commaIdx = payload.IndexOf(',');
        if (payload.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && commaIdx >= 0)
        {
            payload = payload[(commaIdx + 1)..];
        }

        try
        {
            bytes = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            error = "Invalid avatar image encoding.";
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > MaxAvatarBytes)
        {
            error = "Avatar image size is invalid or exceeds the 4 MB limit.";
            return false;
        }

        bool isPng = bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        bool isJpeg = bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        bool isWebp = bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

        if (!isPng && !isJpeg && !isWebp)
        {
            error = "Avatar must be a valid PNG, JPEG, or WebP image.";
            return false;
        }

        return true;
    }

    public SpokesResult<CreatedBotResult> RotateBotToken(string botId, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<CreatedBotResult>.Failure(authError, "FORBIDDEN");
        }

        var bot = _bots.GetById(botId);
        if (bot == null)
        {
            return SpokesResult<CreatedBotResult>.Failure("Bot not found.", "NOT_FOUND");
        }

        var rawToken = GenerateSecureToken("spk_bot_");
        bot.TokenHash = IntegrationBotAuthHandler.ComputeTokenHash(rawToken);
        bot.TokenPrefix = rawToken[..Math.Min(rawToken.Length, 15)];
        _bots.Save(bot);
        return SpokesResult<CreatedBotResult>.Success(new CreatedBotResult(bot, rawToken));
    }

    public List<BotIntegration> GetAssignableBotsForChannel(ChatChannel? channel, string actorUserId)
    {
        if (channel == null || channel.IsArchived || channel.IsEncrypted ||
            channel.ChannelType == ChatChannelType.Direct || channel.ChannelType == ChatChannelType.Group)
        {
            return [];
        }

        var actor = ResolveLiveActor(actorUserId);
        if (!CanActorManageChannelIntegrations(actor, channel))
        {
            return [];
        }

        return _bots.GetAllOrdered()
            .Where(b => b.IsEnabled &&
                        !b.AllowedChannelIds.Contains(channel.Id) &&
                        (actor!.IsEffectiveAdmin || (b.AllowChannelManagerAssignment && IsBotAllowedInChannelSilo(b, channel))))
            .ToList();
    }

    public SpokesResult SetBotChannelAssignment(string botId, string channelId, bool assign, string actorUserId)
    {
        var bot = _bots.GetById(botId);
        if (bot == null) return SpokesResult.Failure("Bot not found.", "NOT_FOUND");

        var actor = ResolveLiveActor(actorUserId);
        var channel = _channels.GetById(channelId);
        if (actor is not { IsEffectiveAdmin: true } && !CanActorManageChannelIntegrations(actor, channel))
        {
            return SpokesResult.Failure("You do not have permission to manage bots in this channel.", "FORBIDDEN");
        }

        if (assign)
        {
            if (channel == null || channel.IsArchived)
                return SpokesResult.Failure("Channel not found or archived.", "NOT_FOUND");
            if (channel.ChannelType == ChatChannelType.Direct || channel.ChannelType == ChatChannelType.Group)
                return SpokesResult.Failure("Bots cannot be assigned to direct or private group chats.", "FORBIDDEN");
            if (channel.IsEncrypted)
                return SpokesResult.Failure("Bots cannot be added to encrypted channels.", "ENCRYPTED_CHANNEL");
            if (!actor!.IsEffectiveAdmin)
            {
                if (!bot.IsEnabled)
                    return SpokesResult.Failure("Paused bots cannot be assigned by channel managers.", "FORBIDDEN");
                if (!bot.AllowChannelManagerAssignment)
                    return SpokesResult.Failure("This bot can only be assigned by a server administrator.", "FORBIDDEN");
                if (!IsBotAllowedInChannelSilo(bot, channel))
                    return SpokesResult.Failure("This bot is not permitted in this silo.", "FORBIDDEN");
            }

            if (!bot.AllowedChannelIds.Contains(channelId))
            {
                bot.AllowedChannelIds.Add(channelId);
                _bots.Save(bot);
            }
        }
        else
        {
            if (bot.AllowedChannelIds.RemoveAll(id => string.Equals(id, channelId, StringComparison.Ordinal)) > 0)
            {
                _bots.Save(bot);
            }
        }

        return SpokesResult.Success();
    }

    public BotIntegration? ValidateBotCredentials(string handleOrMatrixId, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(handleOrMatrixId) || string.IsNullOrWhiteSpace(rawToken)) return null;

        var candidateHandle = handleOrMatrixId.Trim();
        if (candidateHandle.StartsWith('@'))
        {
            candidateHandle = candidateHandle[1..];
            var colonIdx = candidateHandle.IndexOf(':');
            if (colonIdx > 0) candidateHandle = candidateHandle[..colonIdx];
        }

        var bot = _bots.GetByHandle(candidateHandle);
        if (bot == null || !bot.IsEnabled || string.IsNullOrWhiteSpace(bot.TokenHash)) return null;

        var incomingHash = IntegrationBotAuthHandler.ComputeTokenHash(rawToken);
        var a = Encoding.UTF8.GetBytes(bot.TokenHash);
        var b = Encoding.UTF8.GetBytes(incomingHash);
        if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
        {
            return null;
        }
        return bot;
    }

    // ───────────────────────── Outgoing Webhooks ─────────────────────────

    public SpokesResult<CreatedOutgoingWebhookResult> CreateOutgoingWebhook(
        string name,
        string targetUrl,
        IEnumerable<string> channelIds,
        IEnumerable<string> subscribedEvents,
        string createdByUserId,
        string? triggerPrefix = null,
        bool includeBotMessages = false)
    {
        if (!TryRequireEffectiveAdmin(createdByUserId, out var admin, out var authError))
        {
            return SpokesResult<CreatedOutgoingWebhookResult>.Failure(authError, "FORBIDDEN");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return SpokesResult<CreatedOutgoingWebhookResult>.Failure("Webhook name is required.", "INVALID_NAME");
        }

        var assessment = IntegrationNetworkTargetValidator.Assess(targetUrl, _companyProfile.Get().Integrations);
        if (assessment.Classification == OutgoingTargetClassification.Invalid ||
            assessment.Classification == OutgoingTargetClassification.BlockedMetadata)
        {
            return SpokesResult<CreatedOutgoingWebhookResult>.Failure(assessment.GuidanceMessage, "INVALID_URL");
        }

        var rawSecret = GenerateSecureToken("spk_sec_");
        var webhook = new OutgoingWebhook
        {
            Name = name.Trim()[..Math.Min(name.Trim().Length, 64)],
            TargetUrl = targetUrl.Trim(),
            EncryptedSigningSecret = _encryption.Encrypt(rawSecret),
            SigningSecretPrefix = rawSecret[..Math.Min(rawSecret.Length, 15)],
            ChannelIds = FilterAllowedUnencryptedChannels(channelIds),
            SubscribedEvents = subscribedEvents != null && subscribedEvents.Any()
                ? subscribedEvents.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : [IntegrationEventTypes.MessageCreated],
            TriggerPrefix = (triggerPrefix ?? string.Empty).Trim(),
            IncludeBotMessages = includeBotMessages,
            IsEnabled = true,
            CreatedByUserId = admin!.Id,
            CreatedAt = DateTime.UtcNow
        };

        _outgoingWebhooks.Save(webhook);
        return SpokesResult<CreatedOutgoingWebhookResult>.Success(new CreatedOutgoingWebhookResult(webhook, rawSecret));
    }

    public SpokesResult<OutgoingWebhook> UpdateOutgoingWebhook(OutgoingWebhook updated, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<OutgoingWebhook>.Failure(authError, "FORBIDDEN");
        }

        var existing = _outgoingWebhooks.GetById(updated.Id);
        if (existing == null)
        {
            return SpokesResult<OutgoingWebhook>.Failure("Outgoing webhook not found.", "NOT_FOUND");
        }

        var assessment = IntegrationNetworkTargetValidator.Assess(updated.TargetUrl, _companyProfile.Get().Integrations);
        if (assessment.Classification == OutgoingTargetClassification.Invalid ||
            assessment.Classification == OutgoingTargetClassification.BlockedMetadata)
        {
            return SpokesResult<OutgoingWebhook>.Failure(assessment.GuidanceMessage, "INVALID_URL");
        }

        existing.Name = updated.Name.Trim()[..Math.Min(updated.Name.Trim().Length, 64)];
        existing.TargetUrl = updated.TargetUrl.Trim();
        existing.ChannelIds = FilterAllowedUnencryptedChannels(updated.ChannelIds);
        existing.SubscribedEvents = updated.SubscribedEvents != null && updated.SubscribedEvents.Count > 0
            ? updated.SubscribedEvents.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [IntegrationEventTypes.MessageCreated];
        existing.TriggerPrefix = (updated.TriggerPrefix ?? string.Empty).Trim();
        existing.IncludeBotMessages = updated.IncludeBotMessages;
        existing.IsEnabled = updated.IsEnabled;
        if (existing.IsEnabled && existing.ConsecutiveFailures > 0)
        {
            existing.ConsecutiveFailures = 0;
        }

        _outgoingWebhooks.Save(existing);
        return SpokesResult<OutgoingWebhook>.Success(existing);
    }

    public SpokesResult DeleteOutgoingWebhook(string webhookId, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult.Failure(authError, "FORBIDDEN");
        }

        var existing = _outgoingWebhooks.GetById(webhookId);
        if (existing == null)
        {
            return SpokesResult.Failure("Outgoing webhook not found.", "NOT_FOUND");
        }

        _outgoingWebhooks.Delete(existing.Id);
        return SpokesResult.Success();
    }

    public SpokesResult<CreatedOutgoingWebhookResult> RotateOutgoingWebhookSecret(string webhookId, string actorUserId)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return SpokesResult<CreatedOutgoingWebhookResult>.Failure(authError, "FORBIDDEN");
        }

        var webhook = _outgoingWebhooks.GetById(webhookId);
        if (webhook == null)
        {
            return SpokesResult<CreatedOutgoingWebhookResult>.Failure("Outgoing webhook not found.", "NOT_FOUND");
        }

        var rawSecret = GenerateSecureToken("spk_sec_");
        webhook.EncryptedSigningSecret = _encryption.Encrypt(rawSecret);
        webhook.SigningSecretPrefix = rawSecret[..Math.Min(rawSecret.Length, 15)];
        _outgoingWebhooks.Save(webhook);
        return SpokesResult<CreatedOutgoingWebhookResult>.Success(new CreatedOutgoingWebhookResult(webhook, rawSecret));
    }

    public async Task<OutgoingWebhookDeliveryResult> SendTestOutgoingWebhookAsync(string webhookId, string actorUserId, CancellationToken ct = default)
    {
        if (!TryRequireEffectiveAdmin(actorUserId, out _, out var authError))
        {
            return new OutgoingWebhookDeliveryResult(false, null, 0, authError);
        }

        var webhook = _outgoingWebhooks.GetById(webhookId);
        if (webhook == null)
        {
            return new OutgoingWebhookDeliveryResult(false, null, 0, "Outgoing webhook not found.");
        }

        var config = _companyProfile.Get().Integrations;
        var assessment = IntegrationNetworkTargetValidator.Assess(webhook.TargetUrl, config);
        if (!assessment.IsAllowedByCurrentPolicy)
        {
            return new OutgoingWebhookDeliveryResult(false, null, 0, assessment.GuidanceMessage);
        }

        var policy = SafeExternalHttpPolicy.FromIntegrationsConfig(config);
        var testPayload = new
        {
            @event = "spokes.test",
            timestamp = DateTime.UtcNow,
            webhook = new { webhook.Id, webhook.Name },
            message = "Test event from Spokes Bots & Integrations."
        };

        var result = await _eventBus.DeliverSingleAsync(webhook, testPayload, "spokes.test", policy, ct);
        webhook.LastDeliveredAt = DateTime.UtcNow;
        webhook.LastDeliveryStatusCode = result.StatusCode;
        webhook.LastDeliveryError = result.Success ? null : result.ErrorMessage;
        if (result.Success) webhook.ConsecutiveFailures = 0;
        _outgoingWebhooks.Save(webhook);
        return result;
    }

    // ───────────────────────── URL & Matrix ID Formatting ─────────────────────────

    public string ResolveServerBaseUrl(string? requestOriginFallback = null)
    {
        var sysUrl = _systemConfig.Get().ServerPublicUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(sysUrl) && Uri.TryCreate(sysUrl, UriKind.Absolute, out _))
        {
            return sysUrl.TrimEnd('/');
        }
        if (!string.IsNullOrWhiteSpace(requestOriginFallback))
        {
            return requestOriginFallback.TrimEnd('/');
        }
        return "http://localhost:5000";
    }

    public string ResolveMatrixServerName(string? requestOriginFallback = null)
    {
        var baseUrl = ResolveServerBaseUrl(requestOriginFallback);
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.IsDefaultPort ? uri.Host.ToLowerInvariant() : $"{uri.Host.ToLowerInvariant()}:{uri.Port}";
        }
        return "spokes.local";
    }

    public string FormatMatrixRoomId(string channelId, string? requestOriginFallback = null) =>
        $"!{channelId}:{ResolveMatrixServerName(requestOriginFallback)}";

    public string FormatMatrixBotUserId(string botHandle, string? requestOriginFallback = null) =>
        $"@{IntegrationIdentityHelper.NormalizeHandle(botHandle)}:{ResolveMatrixServerName(requestOriginFallback)}";

    public string FormatMatrixHumanUserId(string employeeId, string? requestOriginFallback = null) =>
        $"@{employeeId}:{ResolveMatrixServerName(requestOriginFallback)}";

    public static bool TryExtractChannelIdFromMatrixRoomId(string? roomId, out string channelId)
    {
        channelId = string.Empty;
        if (string.IsNullOrWhiteSpace(roomId)) return false;
        var decoded = Uri.UnescapeDataString(roomId.Trim());
        if (!decoded.StartsWith('!')) return false;
        var colon = decoded.IndexOf(':');
        channelId = colon > 1 ? decoded[1..colon] : decoded[1..];
        return !string.IsNullOrWhiteSpace(channelId);
    }

    public static bool TryExtractMessageIdFromMatrixEventId(string? eventId, out string messageId)
    {
        messageId = string.Empty;
        if (string.IsNullOrWhiteSpace(eventId)) return false;
        var decoded = Uri.UnescapeDataString(eventId.Trim());
        messageId = decoded.StartsWith('$') ? decoded[1..] : decoded;
        return !string.IsNullOrWhiteSpace(messageId);
    }

    /// <summary>
    /// Formats an unambiguous Matrix media ID for a channel attachment using dot-delimited Base64Url
    /// (<c>ch.{base64url(channelId)}.{safeFileName}</c>) so channel IDs containing underscores
    /// (such as Bot DM IDs <c>dm_bot-...</c>) and filenames containing dots always round-trip cleanly.
    /// </summary>
    public static string FormatMatrixChannelMediaId(string channelId, string safeFileName)
    {
        var encodedChannel = Convert.ToBase64String(Encoding.UTF8.GetBytes(channelId))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"ch.{encodedChannel}.{safeFileName}";
    }

    public static bool TryParseMatrixChannelMediaId(string? mediaId, out string channelId, out string fileName)
    {
        channelId = string.Empty;
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(mediaId) || !mediaId.StartsWith("ch.", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = mediaId[3..];
        var sep = rest.IndexOf('.');
        if (sep <= 0 || sep + 1 >= rest.Length)
        {
            return false;
        }

        var encodedChannel = rest[..sep];
        var parsedFileName = rest[(sep + 1)..];
        if (string.IsNullOrWhiteSpace(parsedFileName))
        {
            return false;
        }

        try
        {
            var base64 = encodedChannel.Replace('-', '+').Replace('_', '/');
            var pad = base64.Length % 4;
            if (pad == 2) base64 += "==";
            else if (pad == 3) base64 += "=";
            else if (pad == 1) return false;

            var bytes = Convert.FromBase64String(base64);
            var decodedChannel = Encoding.UTF8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(decodedChannel))
            {
                return false;
            }

            channelId = decodedChannel;
            fileName = parsedFileName;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static int? NormalizeRateLimit(int? rateLimitPerMinute) =>
        rateLimitPerMinute is > 0 ? Math.Clamp(rateLimitPerMinute.Value, 1, 10000) : null;

    public BotConnectionDetails GetBotConnectionDetails(BotIntegration bot, string? requestOriginFallback = null)
    {
        var baseUrl = ResolveServerBaseUrl(requestOriginFallback);
        var serverName = ResolveMatrixServerName(requestOriginFallback);
        var rooms = _integrationChat.GetAccessibleChannelsForBot(bot)
            .Select(ch => new BotRoomMapping(ch.Id, ch.Name, $"!{ch.Id}:{serverName}"))
            .ToList();

        return new BotConnectionDetails(
            BaseUrl: baseUrl,
            MatrixServerName: serverName,
            MatrixUserId: $"@{bot.Handle}:{serverName}",
            NativeApiBaseUrl: $"{baseUrl}/spokesapi/v1/bots",
            Rooms: rooms);
    }

    private List<string> FilterAllowedUnencryptedChannels(IEnumerable<string>? channelIds)
    {
        if (channelIds == null) return [];
        var valid = new List<string>();
        foreach (var id in channelIds.Distinct(StringComparer.Ordinal))
        {
            var ch = _channels.GetById(id);
            if (ch != null &&
                !ch.IsArchived &&
                !ch.IsEncrypted &&
                ch.ChannelType != ChatChannelType.Direct &&
                ch.ChannelType != ChatChannelType.Group)
            {
                valid.Add(ch.Id);
            }
        }
        return valid;
    }

    private static List<string> NormalizeSiloIds(IEnumerable<string>? siloIds) =>
        siloIds == null
            ? []
            : siloIds
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(SiloConstants.NormalizeSiloId)
                .Distinct(StringComparer.Ordinal)
                .ToList();

    private static string GenerateSecureToken(string prefix)
    {
        var bytes = RandomNumberGenerator.GetBytes(36);
        var base64Url = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return prefix + base64Url;
    }
}
