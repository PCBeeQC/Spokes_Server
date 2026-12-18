namespace Spokes_Server.Core.Models.Communication;

using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Models.Common;
using Spokes_Server.Core.Models.Communication.Integrations;

public class ChatMessage : IDataEntity, IHasAssociatedFiles
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        if (obj == null || GetType() != obj.GetType())
            return false;
        var other = (ChatMessage)obj;
        return Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();

    /// <summary>
    /// The channel this message belongs to. Can be a ProjectId, TeamId, DMChannelId, or "general" for org-wide.
    /// </summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Type of channel: "Project", "Team", "Direct", "General"
    /// </summary>
    public string ChannelType { get; set; } = ChatChannelType.General;

    /// <summary>
    /// The Employee ID of the sender (or guest identity e.g. <c>guest-{sessionId}</c> for external voice channel guests).
    /// </summary>
    public string SenderId { get; set; } = string.Empty;

    /// <summary>
    /// Persisted display name when this message was posted by an external guest in a voice channel.
    /// Null for regular server member messages.
    /// </summary>
    public string? GuestSenderName { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGuestMessage =>
        !string.IsNullOrWhiteSpace(GuestSenderName) ||
        Spokes_Server.Core.Services.Communication.Voice.LiveKitService.IsGuestParticipantIdentity(SenderId);

    /// <summary>
    /// Persisted display name when this message was posted by a Bot or Incoming Webhook.
    /// Null for regular member and guest messages.
    /// </summary>
    public string? IntegrationSenderName { get; set; }

    /// <summary>
    /// Optional avatar URL persisted for Bot or Incoming Webhook messages.
    /// </summary>
    public string? IntegrationAvatarUrl { get; set; }

    /// <summary>
    /// Integration sender kind ("Bot" or "Webhook"), or null for human/guest messages.
    /// </summary>
    public string? IntegrationKind { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBotMessage =>
        string.Equals(IntegrationKind, ChatIntegrationKind.Bot, StringComparison.OrdinalIgnoreCase) ||
        IntegrationIdentityHelper.IsBotIdentity(SenderId);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsWebhookMessage =>
        string.Equals(IntegrationKind, ChatIntegrationKind.Webhook, StringComparison.OrdinalIgnoreCase) ||
        IntegrationIdentityHelper.IsWebhookIdentity(SenderId);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsIntegrationMessage => IsBotMessage || IsWebhookMessage;

    /// <summary>
    /// Optional structured rich embed cards (Discord/Slack/GitHub/Native bot alerts).
    /// </summary>
    public List<ChatMessageEmbed> Embeds { get; set; } = new();

    /// <summary>
    /// IDs of bots explicitly @mentioned in this message.
    /// </summary>
    public List<string> MentionedBotIds { get; set; } = new();

    /// <summary>
    /// Message content. Supports Markdown formatting.
    /// </summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// Type of the message. Default is "Text". Other options: "CallInvite"
    /// <summary>
    /// Type of message: Text, CallInvite, etc.
    /// </summary>
    public string MessageType { get; set; } = ChatMessageType.Text;

    /// <summary>
    /// Metadata related to the call if MessageType == ChatMessageType.CallInvite (Active, Joined, Declined, Ended)
    /// </summary>
    public string CallStatus { get; set; } = string.Empty;

    public DateTime SentAt { get; set; } = DateTime.UtcNow;
    public DateTime? EditedAt { get; set; }
    public bool IsDeleted { get; set; } = false;
    public bool IsModerationDeleted { get; set; } = false;
    public string? ModeratedDeletedById { get; set; }
    public string? ModeratedDeletedByRole { get; set; }
    public DateTime? ModeratedDeletedAtUtc { get; set; }
    public bool IsEncrypted { get; set; } = false;
    public int KeyEpoch { get; set; } = 0;

    /// <summary>
    /// Simple emoji reactions as strings (e.g., "👍", "❤️").
    /// Format: "emoji:userId" for tracking who reacted.
    /// </summary>
    public List<string> Reactions { get; set; } = new();

    /// <summary>
    /// For threaded replies - the ID of the parent message.
    /// </summary>
    public string? ReplyToId { get; set; }

    /// <summary>
    /// File attachments for this message.
    /// </summary>
    public List<ChatAttachment> Attachments { get; set; } = new();

    /// <summary>
    /// IDs of users explicitly @mentioned in this message.
    /// </summary>
    public List<string> MentionedUserIds { get; set; } = new();

    /// <summary>
    /// IDs of calendar events explicitly #mentioned in this message.
    /// </summary>
    public List<string> MentionedEventIds { get; set; } = new();

    /// <summary>
    /// IDs of albums explicitly #mentioned in this message.
    /// </summary>
    public List<string> MentionedAlbumIds { get; set; } = new();

    /// <summary>
    /// Share link IDs of Event Albums explicitly #mentioned in this message (<c>#[Title](eventalbum:ShareId)</c>).
    /// </summary>
    public List<string> MentionedEventAlbumShareIds { get; set; } = new();

    /// <summary>
    /// IDs of polls explicitly #mentioned in this message.
    /// </summary>
    public List<string> MentionedPollIds { get; set; } = new();

    /// <summary>
    /// Optional ID of an <see cref="ArrivalCheckIn"/> card attached to this message.
    /// </summary>
    public string? ArrivalCheckInId { get; set; }

    /// <summary>
    /// Whether the message contains @everyone.
    /// </summary>
    public bool MentionsEveryone { get; set; }

    /// <summary>
    /// Whether the message contains @team.
    /// </summary>
    public bool MentionsTeam { get; set; }

    /// <summary>
    /// List of User IDs who have seen this message.
    /// </summary>
    public List<string> ReadBy { get; set; } = new();

    public IEnumerable<string> GetAssociatedFilePaths()
    {
        return Attachments?.Select(a => a.FilePath).Where(p => !string.IsNullOrWhiteSpace(p)) ?? Enumerable.Empty<string>();
    }
}

public class ChatAttachment : IFileAttachment
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public int KeyEpoch { get; set; } = 0;
    public bool HasServerThumbnail { get; set; } = false;
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }
    public double? DurationSeconds { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanUseServerThumbnail =>
        HasServerThumbnail || Spokes_Server.Core.Helpers.FileHelper.CanSelfHealThumbnail(FilePath);

    [System.Text.Json.Serialization.JsonIgnore]
    public string ThumbnailUrl =>
        Spokes_Server.Core.Helpers.FileHelper.BuildThumbnailUrl(FilePath, CanUseServerThumbnail);
}

public static class ChatChannelType
{
    public const string Project = "Project";
    public const string Team = "Team";
    public const string Direct = "Direct";
    public const string General = "General";
    public const string Group = "Group";
}

public static class ChatMessageType
{
    public const string Text = "Text";
    public const string CallInvite = "CallInvite";
    public const string ArrivalCheckIn = "ArrivalCheckIn";
    public const string ArrivalConfirmation = "ArrivalConfirmation";
    public static readonly string[] All = [Text, CallInvite, ArrivalCheckIn, ArrivalConfirmation];
}

public static class CallStatus
{
    public const string Active = "Active";
    public const string Joined = "Joined";
    public const string Declined = "Declined";
    public const string Ended = "Ended";
    public static readonly string[] All = [Active, Joined, Declined, Ended];
}

public static class ModerationActorRole
{
    public const string SiloManager = "SiloManager";
    public const string Moderator = "Moderator";
}



