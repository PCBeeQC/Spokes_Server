using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Communication.Integrations;

public sealed record IntegrationSendRequest(
    string ChannelId,
    string SenderId,
    string SenderDisplayName,
    string? SenderAvatarUrl,
    string SenderProfileColor,
    string IntegrationKind,
    string? Content,
    List<ChatMessageEmbed>? Embeds = null,
    List<ChatAttachment>? Attachments = null,
    string? ReplyToId = null,
    bool AllowEveryoneMentions = false);

/// <summary>
/// Canonical chat facade for all Bot and Webhook protocol adapters (Discord, Slack, GitHub, Matrix, Native).
/// Enforces channel allowlists, unencrypted-only guardrails, scopes, and rate limits while delegating
/// persistence, moderation, live broadcasts, and notifications to <see cref="ChatService"/>.
/// </summary>
public class IntegrationChatService
{
    private readonly ChatService _chatService;
    private readonly ChatStateService _chatState;
    private readonly ChatChannelRepository _channels;
    private readonly ChatMessageRepository _messages;
    private readonly EmployeeRepository _employees;
    private readonly BotIntegrationRepository _bots;
    private readonly ChannelWebhookRepository _webhooks;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly IFileService _fileService;
    private readonly IntegrationRateLimiter _rateLimiter;
    private readonly IStorageHealthService? _storageHealth;
    private readonly IConfiguration? _config;

    public IntegrationChatService(
        ChatService chatService,
        ChatStateService chatState,
        ChatChannelRepository channels,
        ChatMessageRepository messages,
        EmployeeRepository employees,
        BotIntegrationRepository bots,
        ChannelWebhookRepository webhooks,
        CompanyProfileRepository companyProfile,
        IFileService fileService,
        IntegrationRateLimiter rateLimiter,
        IStorageHealthService? storageHealth = null,
        IConfiguration? config = null)
    {
        _chatService = chatService;
        _chatState = chatState;
        _channels = channels;
        _messages = messages;
        _employees = employees;
        _bots = bots;
        _webhooks = webhooks;
        _companyProfile = companyProfile;
        _fileService = fileService;
        _rateLimiter = rateLimiter;
        _storageHealth = storageHealth;
        _config = config;
    }

    public List<ChatChannel> GetAccessibleChannelsForBot(BotIntegration bot)
    {
        if (bot == null || !bot.IsEnabled) return [];

        var result = new List<ChatChannel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var channelId in bot.AllowedChannelIds ?? [])
        {
            var ch = _channels.GetById(channelId);
            if (ch != null && !ch.IsArchived && !ch.IsEncrypted && seen.Add(ch.Id))
            {
                result.Add(ch);
            }
        }

        if (bot.AllowDirectMessages)
        {
            var botSenderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
            foreach (var dm in _channels.GetAll())
            {
                if (dm.ChannelType == ChatChannelType.Direct &&
                    !dm.IsArchived &&
                    !dm.IsEncrypted &&
                    dm.ParticipantIds != null &&
                    dm.ParticipantIds.Contains(botSenderId) &&
                    seen.Add(dm.Id))
                {
                    result.Add(dm);
                }
            }
        }

        return result;
    }

    public bool CanBotAccessChannel(BotIntegration bot, string channelId, out ChatChannel? channel)
    {
        channel = null;
        if (bot == null || !bot.IsEnabled || string.IsNullOrWhiteSpace(channelId)) return false;

        var ch = _channels.GetById(channelId);
        if (ch == null || ch.IsArchived || ch.IsEncrypted) return false;

        if (bot.AllowedChannelIds != null && bot.AllowedChannelIds.Contains(channelId))
        {
            channel = ch;
            return true;
        }

        if (bot.AllowDirectMessages &&
            ch.ChannelType == ChatChannelType.Direct &&
            ch.ParticipantIds != null &&
            ch.ParticipantIds.Contains(IntegrationIdentityHelper.ToBotSenderId(bot.Id)))
        {
            channel = ch;
            return true;
        }

        return false;
    }

    public RateLimitOutcome CheckBotRateLimit(BotIntegration bot)
    {
        var limit = bot.RateLimitPerMinute ?? _companyProfile.Get().Integrations.DefaultBotRateLimitPerMinute;
        return _rateLimiter.TryAcquire($"bot:{bot.Id}", limit);
    }

    public RateLimitOutcome CheckWebhookRateLimit(ChannelWebhook webhook)
    {
        var limit = webhook.RateLimitPerMinute ?? _companyProfile.Get().Integrations.DefaultWebhookRateLimitPerMinute;
        return _rateLimiter.TryAcquire($"webhook:{webhook.Id}", limit);
    }

    public RateLimitOutcome CheckIpRateLimit(string bucketKey, int limitPerMinute) =>
        _rateLimiter.TryAcquire(bucketKey, limitPerMinute);

    public async Task<SpokesResult<ChatMessage>> SendBotMessageAsync(
        BotIntegration bot,
        string channelId,
        string? content,
        List<ChatMessageEmbed>? embeds = null,
        List<ChatAttachment>? attachments = null,
        string? replyToId = null,
        CancellationToken ct = default)
    {
        if (!bot.HasScope(IntegrationScopes.ChatWrite))
        {
            return SpokesResult<ChatMessage>.Failure("Bot does not have chat:write scope.", "FORBIDDEN");
        }

        if (!CanBotAccessChannel(bot, channelId, out _))
        {
            return SpokesResult<ChatMessage>.Failure("Bot does not have access to this unencrypted channel.", "FORBIDDEN");
        }

        var config = _companyProfile.Get().Integrations;
        var cleanEmbeds = ChatEmbedSanitizer.SanitizeList(embeds, config.MaxEmbedsPerMessage);

        return await _chatService.SendIntegrationMessageAsync(new IntegrationSendRequest(
            ChannelId: channelId,
            SenderId: IntegrationIdentityHelper.ToBotSenderId(bot.Id),
            SenderDisplayName: bot.DisplayName,
            SenderAvatarUrl: bot.AvatarUrl,
            SenderProfileColor: bot.ProfileColor,
            IntegrationKind: ChatIntegrationKind.Bot,
            Content: content,
            Embeds: cleanEmbeds,
            Attachments: attachments,
            ReplyToId: replyToId,
            AllowEveryoneMentions: false), ct);
    }

    public async Task<SpokesResult<ChatMessage>> SendWebhookMessageAsync(
        ChannelWebhook webhook,
        string? content,
        List<ChatMessageEmbed>? embeds = null,
        List<ChatAttachment>? attachments = null,
        string? usernameOverride = null,
        string? avatarUrlOverride = null,
        CancellationToken ct = default)
    {
        var channel = _channels.GetById(webhook.ChannelId);
        if (channel == null || channel.IsArchived)
        {
            return SpokesResult<ChatMessage>.Failure("Target channel not found or archived.", "NOT_FOUND");
        }

        if (channel.IsEncrypted)
        {
            return SpokesResult<ChatMessage>.Failure("Webhooks cannot post to encrypted channels.", "ENCRYPTED_CHANNEL");
        }

        var config = _companyProfile.Get().Integrations;
        var cleanEmbeds = ChatEmbedSanitizer.SanitizeList(embeds, config.MaxEmbedsPerMessage);

        var senderName = webhook.AllowUsernameOverride && !string.IsNullOrWhiteSpace(usernameOverride)
            ? usernameOverride.Trim()
            : webhook.Name;
        if (senderName.Length > 64) senderName = senderName[..64];

        var avatarUrl = webhook.AllowAvatarOverride && !string.IsNullOrWhiteSpace(avatarUrlOverride)
            ? ChatEmbedSanitizer.SanitizeExternalUrl(avatarUrlOverride) ?? webhook.AvatarUrl
            : webhook.AvatarUrl;

        var result = await _chatService.SendIntegrationMessageAsync(new IntegrationSendRequest(
            ChannelId: webhook.ChannelId,
            SenderId: IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id),
            SenderDisplayName: senderName,
            SenderAvatarUrl: avatarUrl,
            SenderProfileColor: webhook.ProfileColor,
            IntegrationKind: ChatIntegrationKind.Webhook,
            Content: content,
            Embeds: cleanEmbeds,
            Attachments: attachments,
            ReplyToId: null,
            AllowEveryoneMentions: false), ct);

        if (result.IsSuccess)
        {
            webhook.LastUsedAt = DateTime.UtcNow;
            _webhooks.Save(webhook);
        }

        return result;
    }

    public async Task<SpokesResult<ChatMessage>> EditIntegrationMessageAsync(
        string expectedSenderId,
        string channelId,
        string messageId,
        string? newContent,
        List<ChatMessageEmbed>? newEmbeds = null,
        CancellationToken ct = default)
    {
        if (!TryValidateIntegrationMutationAccess(expectedSenderId, channelId, out var accessError))
        {
            return SpokesResult<ChatMessage>.Failure(accessError, "FORBIDDEN");
        }

        var config = _companyProfile.Get().Integrations;
        var cleanEmbeds = newEmbeds != null ? ChatEmbedSanitizer.SanitizeList(newEmbeds, config.MaxEmbedsPerMessage) : null;
        return await _chatService.EditIntegrationMessageAsync(expectedSenderId, channelId, messageId, newContent, cleanEmbeds, ct);
    }

    public Task<SpokesResult> DeleteIntegrationMessageAsync(
        string expectedSenderId,
        string channelId,
        string messageId)
    {
        if (!TryValidateIntegrationMutationAccess(expectedSenderId, channelId, out var accessError))
        {
            return Task.FromResult(SpokesResult.Failure(accessError, "FORBIDDEN"));
        }

        return _chatService.DeleteIntegrationMessageAsync(expectedSenderId, channelId, messageId);
    }

    private bool TryValidateIntegrationMutationAccess(string expectedSenderId, string channelId, out string error)
    {
        error = string.Empty;
        var channel = _channels.GetById(channelId);
        if (channel == null || channel.IsArchived || channel.IsEncrypted)
        {
            error = "Target channel is unavailable, archived, or encrypted.";
            return false;
        }

        if (IntegrationIdentityHelper.IsBotIdentity(expectedSenderId))
        {
            var botId = IntegrationIdentityHelper.ExtractBotId(expectedSenderId);
            var bot = string.IsNullOrWhiteSpace(botId) ? null : _bots.GetById(botId);
            if (bot == null || !bot.IsEnabled)
            {
                error = "Bot account is disabled or not found.";
                return false;
            }
            if (!bot.HasScope(IntegrationScopes.ChatWrite))
            {
                error = "Bot does not have chat:write scope.";
                return false;
            }
            if (!CanBotAccessChannel(bot, channelId, out _))
            {
                error = "Bot no longer has access to this channel.";
                return false;
            }
            return true;
        }

        if (IntegrationIdentityHelper.IsWebhookIdentity(expectedSenderId))
        {
            var webhookId = IntegrationIdentityHelper.ExtractWebhookId(expectedSenderId);
            var webhook = string.IsNullOrWhiteSpace(webhookId) ? null : _webhooks.GetById(webhookId);
            if (webhook == null || !webhook.IsEnabled || !string.Equals(webhook.ChannelId, channelId, StringComparison.Ordinal))
            {
                error = "Webhook is disabled or not authorized for this channel.";
                return false;
            }
            return true;
        }

        error = "Invalid integration sender identity.";
        return false;
    }

    public Task<SpokesResult> SetBotReactionAsync(
        BotIntegration bot,
        string channelId,
        string messageId,
        string emoji,
        bool add)
    {
        if (!bot.HasScope(IntegrationScopes.ChatReact))
        {
            return Task.FromResult(SpokesResult.Failure("Bot does not have chat:react scope.", "FORBIDDEN"));
        }

        if (!CanBotAccessChannel(bot, channelId, out _))
        {
            return Task.FromResult(SpokesResult.Failure("Bot does not have access to this channel.", "FORBIDDEN"));
        }

        return _chatService.SetIntegrationReactionAsync(
            IntegrationIdentityHelper.ToBotSenderId(bot.Id),
            bot.DisplayName,
            channelId,
            messageId,
            emoji,
            add);
    }

    public SpokesResult SetBotTyping(BotIntegration bot, string channelId, bool isTyping)
    {
        if (!bot.HasScope(IntegrationScopes.ChatWrite))
        {
            return SpokesResult.Failure("Bot does not have chat:write scope.", "FORBIDDEN");
        }

        if (!CanBotAccessChannel(bot, channelId, out _))
        {
            return SpokesResult.Failure("Bot does not have access to this unencrypted channel.", "FORBIDDEN");
        }

        var botSenderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        if (isTyping)
            _chatState.NotifyUserTyping(channelId, botSenderId, bot.DisplayName);
        else
            _chatState.NotifyUserStoppedTyping(channelId, botSenderId);

        return SpokesResult.Success();
    }

    public List<ChatMessage> GetChannelMessagesForBot(BotIntegration bot, string channelId, int limit = 50, string? beforeMessageId = null)
    {
        if (!bot.HasScope(IntegrationScopes.ChatRead)) return [];
        if (!CanBotAccessChannel(bot, channelId, out _)) return [];

        var clamped = Math.Clamp(limit, 1, 100);
        var all = _messages.GetByChannel(channelId)
            .Where(m => !m.IsDeleted && !m.IsEncrypted)
            .OrderByDescending(m => m.SentAt)
            .ToList();

        if (!string.IsNullOrWhiteSpace(beforeMessageId))
        {
            var idx = all.FindIndex(m => string.Equals(m.Id, beforeMessageId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                all = all.Skip(idx + 1).ToList();
            }
        }

        return all.Take(clamped).Reverse().ToList();
    }

    public async Task<SpokesResult<ChatAttachment>> UploadAttachmentForChannelAsync(
        string channelId,
        Stream contentStream,
        string fileName,
        string contentType,
        CancellationToken ct = default)
    {
        if (_config?.GetValue<bool>("Spokes_DemoMode") == true)
        {
            return SpokesResult<ChatAttachment>.Failure("File uploads are disabled in demo mode.", "FORBIDDEN");
        }

        if (_storageHealth != null && !_storageHealth.IsUploadAllowed)
        {
            return SpokesResult<ChatAttachment>.Failure("Server storage is critically full. Uploads are temporarily paused.", "INSUFFICIENT_STORAGE");
        }

        var channel = _channels.GetById(channelId);
        if (channel == null || channel.IsArchived)
        {
            return SpokesResult<ChatAttachment>.Failure("Target channel not found.", "NOT_FOUND");
        }
        if (channel.IsEncrypted)
        {
            return SpokesResult<ChatAttachment>.Failure("Integrations cannot upload files to encrypted channels.", "ENCRYPTED_CHANNEL");
        }

        var staged = await StageStreamToTempFileWithQuotaAsync(contentStream, "spokes_int_up_", ct);
        if (!staged.IsSuccess || staged.Value == null)
        {
            return SpokesResult<ChatAttachment>.Failure(staged.ErrorMessage ?? "Upload failed.", staged.Code ?? "UPLOAD_FAILED");
        }

        await using var tempFile = staged.Value.Stream;
        var cleanName = FileHelper.SanitizeDisplayFileName(fileName);
        if (string.IsNullOrWhiteSpace(cleanName)) cleanName = "attachment.bin";

        var url = await _fileService.UploadStreamAsync("chat", channelId, tempFile, cleanName, encryptionKey: null);
        return SpokesResult<ChatAttachment>.Success(new ChatAttachment
        {
            FileName = cleanName,
            FilePath = url,
            ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            FileSizeBytes = staged.Value.TotalBytes
        });
    }

    internal sealed record StagedTempUpload(FileStream Stream, long TotalBytes);

    internal async Task<SpokesResult<StagedTempUpload>> StageStreamToTempFileWithQuotaAsync(
        Stream source,
        string tempPrefix,
        CancellationToken ct = default)
    {
        if (_storageHealth != null && !_storageHealth.IsUploadAllowed)
        {
            return SpokesResult<StagedTempUpload>.Failure("Server storage is critically full. Uploads are temporarily paused.", "INSUFFICIENT_STORAGE");
        }

        var maxBytes = _companyProfile.Get().MaxFileUploadSizeBytes;
        if (maxBytes <= 0) maxBytes = 25 * 1024 * 1024;
        if (_storageHealth is { IsUploadAllowed: true, TotalBytes: > 0, AvailableFreeBytes: > 0 })
        {
            long diskBudget = _storageHealth.AvailableFreeBytes - StorageHealthService.CriticalThresholdBytes;
            if (diskBudget <= 0)
            {
                return SpokesResult<StagedTempUpload>.Failure("Insufficient server disk space to process this upload.", "INSUFFICIENT_STORAGE");
            }
            maxBytes = Math.Min(maxBytes, diskBudget);
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"{tempPrefix}{Guid.NewGuid():N}.tmp");
        var tempFile = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 65536,
            FileOptions.DeleteOnClose);

        try
        {
            FileHelper.SetOwnerOnlyPermissions(tempPath, isDirectory: false);

            long totalBytes = 0;
            var copyBuf = new byte[65536];
            int read;
            while ((read = await source.ReadAsync(copyBuf, ct)) > 0)
            {
                totalBytes += read;
                if (totalBytes > maxBytes)
                {
                    await tempFile.DisposeAsync();
                    return SpokesResult<StagedTempUpload>.Failure($"File exceeds maximum upload size ({maxBytes / (1024 * 1024)} MB).", "PAYLOAD_TOO_LARGE");
                }
                await tempFile.WriteAsync(copyBuf.AsMemory(0, read), ct);
            }

            if (totalBytes == 0)
            {
                await tempFile.DisposeAsync();
                return SpokesResult<StagedTempUpload>.Failure("File is empty.", "EMPTY_FILE");
            }

            tempFile.Position = 0;
            return SpokesResult<StagedTempUpload>.Success(new StagedTempUpload(tempFile, totalBytes));
        }
        catch
        {
            await tempFile.DisposeAsync();
            throw;
        }
    }

    public SpokesResult<ChatChannel> GetOrCreateBotDirectChannel(BotIntegration bot, string employeeId)
    {
        if (!bot.AllowDirectMessages || !bot.HasScope(IntegrationScopes.DmCreate))
        {
            return SpokesResult<ChatChannel>.Failure("Direct messages are disabled for this bot.", "FORBIDDEN");
        }

        var employee = _employees.GetById(employeeId);
        if (employee == null || !employee.IsActive || employee.IsBanned)
        {
            return SpokesResult<ChatChannel>.Failure("Target user not found.", "NOT_FOUND");
        }

        return _chatService.GetOrCreateBotDirectChannel(employee.Id, bot.Id);
    }
}
