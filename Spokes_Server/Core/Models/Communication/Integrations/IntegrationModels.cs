using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Models.Communication.Integrations;

public static class ChatIntegrationKind
{
    public const string Bot = "Bot";
    public const string Webhook = "Webhook";
}

public static class IntegrationScopes
{
    public const string ChatRead = "chat:read";
    public const string ChatWrite = "chat:write";
    public const string ChatReact = "chat:react";
    public const string FilesUpload = "files:upload";
    public const string FilesRead = "files:read";
    public const string DmCreate = "dm:create";

    public static readonly string[] DefaultBotScopes =
    [
        ChatRead,
        ChatWrite,
        ChatReact,
        FilesUpload,
        FilesRead,
        DmCreate
    ];

    public static readonly string[] All =
    [
        ChatRead,
        ChatWrite,
        ChatReact,
        FilesUpload,
        FilesRead,
        DmCreate
    ];
}

public static class IntegrationEventTypes
{
    public const string MessageCreated = "message.created";
    public const string MessageEdited = "message.edited";
    public const string MessageDeleted = "message.deleted";
    public const string ReactionAdded = "reaction.added";
    public const string ReactionRemoved = "reaction.removed";

    public static readonly string[] All =
    [
        MessageCreated,
        MessageEdited,
        MessageDeleted,
        ReactionAdded,
        ReactionRemoved
    ];
}

public static partial class IntegrationIdentityHelper
{
    public const string BotPrefix = "bot-";
    public const string WebhookPrefix = "webhook-";
    public const string DefaultBotColor = "#00897B";
    public const string DefaultWebhookColor = "#3949AB";

    public static string ToBotSenderId(string botId) => $"{BotPrefix}{botId}";
    public static string ToWebhookSenderId(string webhookId) => $"{WebhookPrefix}{webhookId}";

    public static bool IsBotIdentity(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        id.StartsWith(BotPrefix, StringComparison.OrdinalIgnoreCase) &&
        id.Length > BotPrefix.Length;

    public static bool IsWebhookIdentity(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        id.StartsWith(WebhookPrefix, StringComparison.OrdinalIgnoreCase) &&
        id.Length > WebhookPrefix.Length;

    public static bool IsIntegrationIdentity(string? id) => IsBotIdentity(id) || IsWebhookIdentity(id);

    public static string? ExtractBotId(string? senderId) =>
        IsBotIdentity(senderId) ? senderId![BotPrefix.Length..] : null;

    public static string? ExtractWebhookId(string? senderId) =>
        IsWebhookIdentity(senderId) ? senderId![WebhookPrefix.Length..] : null;

    public static string NormalizeHandle(string? rawHandle)
    {
        if (string.IsNullOrWhiteSpace(rawHandle)) return string.Empty;
        var lowered = rawHandle.Trim().TrimStart('@').ToLowerInvariant();
        var cleaned = InvalidHandleCharsRegex().Replace(lowered, "-");
        cleaned = MultiDashRegex().Replace(cleaned, "-").Trim('-', '_', '.');
        return cleaned.Length > 32 ? cleaned[..32] : cleaned;
    }

    public static bool IsValidHandle(string? handle) =>
        !string.IsNullOrWhiteSpace(handle) &&
        handle.Length is >= 2 and <= 32 &&
        ValidHandleRegex().IsMatch(handle);

    [GeneratedRegex(@"[^a-z0-9._-]")]
    private static partial Regex InvalidHandleCharsRegex();

    [GeneratedRegex(@"-{2,}")]
    private static partial Regex MultiDashRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{1,31}$")]
    private static partial Regex ValidHandleRegex();
}

/// <summary>
/// Channel-scoped Incoming Webhook supporting Discord, Slack, and GitHub/Gitea JSON payloads.
/// </summary>
public class ChannelWebhook : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ChannelId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? AvatarFile { get; set; }
    public int AvatarVersion { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCustomAvatar => !string.IsNullOrEmpty(AvatarFile);
    public string ProfileColor { get; set; } = IntegrationIdentityHelper.DefaultWebhookColor;
    public string TokenHash { get; set; } = string.Empty;
    public string TokenPrefix { get; set; } = string.Empty;
    public bool AllowUsernameOverride { get; set; } = true;
    public bool AllowAvatarOverride { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public string CreatedByUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
    public int? RateLimitPerMinute { get; set; }
}

/// <summary>
/// First-class interactive Bot identity usable via Matrix Client-Server v3 Bot Profile
/// and the Native Spokes Bot REST/SSE API.
/// </summary>
public class BotIntegration : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Handle { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? AvatarFile { get; set; }
    public int AvatarVersion { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCustomAvatar => !string.IsNullOrEmpty(AvatarFile);
    public string ProfileColor { get; set; } = IntegrationIdentityHelper.DefaultBotColor;
    public string TokenHash { get; set; } = string.Empty;
    public string TokenPrefix { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public bool AllowDirectMessages { get; set; } = false;
    public bool ReceiveOtherBotMessages { get; set; } = false;
    public List<string> AllowedChannelIds { get; set; } = [];
    public List<string> AllowedSiloIds { get; set; } = [];
    public bool AllowChannelManagerAssignment { get; set; } = false;
    public List<string> Scopes { get; set; } = [.. IntegrationScopes.DefaultBotScopes];
    public string CreatedByUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastSeenAt { get; set; }
    public int? RateLimitPerMinute { get; set; }

    public bool HasScope(string scope) =>
        Scopes != null && Scopes.Exists(s => string.Equals(s, scope, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Server-configured Outgoing Event Webhook dispatching signed JSON event payloads to an external URL.
/// </summary>
public class OutgoingWebhook : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string TargetUrl { get; set; } = string.Empty;
    public string EncryptedSigningSecret { get; set; } = string.Empty;
    public string SigningSecretPrefix { get; set; } = string.Empty;
    public List<string> ChannelIds { get; set; } = [];
    public List<string> SubscribedEvents { get; set; } = [IntegrationEventTypes.MessageCreated];
    public string TriggerPrefix { get; set; } = string.Empty;
    public bool IncludeBotMessages { get; set; } = false;
    public bool IsEnabled { get; set; } = true;
    public string CreatedByUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastDeliveredAt { get; set; }
    public int? LastDeliveryStatusCode { get; set; }
    public string? LastDeliveryError { get; set; }
    public int ConsecutiveFailures { get; set; }
}

/// <summary>
/// Structured rich embed card attached to a <see cref="ChatMessage"/> (Discord/Slack/GitHub/Native).
/// </summary>
public class ChatMessageEmbed
{
    public string? Title { get; set; }
    public string? Url { get; set; }
    public string? Description { get; set; }
    public string? ColorHex { get; set; }
    public DateTime? Timestamp { get; set; }
    public ChatEmbedAuthor? Author { get; set; }
    public List<ChatEmbedField> Fields { get; set; } = [];
    public string? ThumbnailUrl { get; set; }
    public string? ImageUrl { get; set; }
    public ChatEmbedFooter? Footer { get; set; }
}

public class ChatEmbedAuthor
{
    public string Name { get; set; } = string.Empty;
    public string? Url { get; set; }
    public string? IconUrl { get; set; }
}

public class ChatEmbedField
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public bool Inline { get; set; }
}

public class ChatEmbedFooter
{
    public string Text { get; set; } = string.Empty;
    public string? IconUrl { get; set; }
}
