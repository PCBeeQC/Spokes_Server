namespace Spokes_Server.Core.Models.Communication;

using Spokes_Server.Core.Data;

/// <summary>
/// Tracks when a user last read each chat channel.
/// Used for calculating unread message counts that persist across sessions.
/// </summary>
public class ChatReadState : IDataEntity
{
    /// <summary>
    /// Composite ID: "{UserId}_{ChannelId}"
    /// </summary>
    public string Id { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Timestamp of when the user last read this channel.
    /// Messages with SentAt after this time are considered unread.
    /// </summary>
    public DateTime LastReadAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Notification level for this channel: "All", "Mentions", or "None".
    /// Null means use the channel/server default.
    /// </summary>
    public string? NotificationLevel { get; set; }

    /// <summary>
    /// Tracks whether the user explicitly chose a custom notification preference for this channel.
    /// False = inheriting channel/server default; True = explicit user override;
    /// Null = legacy read-state file written before per-channel defaults were introduced.
    /// </summary>
    public bool? IsCustomNotificationLevel { get; set; }

    public static string CreateId(string userId, string channelId) => $"{userId}_{channelId}";

    /// <summary>
    /// Returns the default notification level for a given channel type.
    /// DMs default to "All"; everything else defaults to "All".
    /// </summary>
    public static string DefaultNotificationLevel(string? channelType, bool isVoiceChannel, string defaultPublicSub = ChatNotificationLevel.Mentions)
    {
        if (isVoiceChannel)
            return ChatNotificationLevel.Mentions;

        // Public/General channels default to the configured value; everything else defaults to All
        if (channelType == ChatChannelType.General)
            return defaultPublicSub;
        return ChatNotificationLevel.All;
    }
}

public static class ChatNotificationLevel
{
    public const string All = "All";
    public const string Mentions = "Mentions";
    public const string None = "None";

    public static bool IsValid(string? level) =>
        string.Equals(level, All, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(level, Mentions, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(level, None, StringComparison.OrdinalIgnoreCase);

    public static string? Normalize(string? level)
    {
        if (string.Equals(level, All, StringComparison.OrdinalIgnoreCase)) return All;
        if (string.Equals(level, Mentions, StringComparison.OrdinalIgnoreCase)) return Mentions;
        if (string.Equals(level, None, StringComparison.OrdinalIgnoreCase)) return None;
        return null;
    }
}
