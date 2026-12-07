using MudBlazor;
using Spokes_Server.Core.Models.Communication;

namespace Spokes_Server.Components.UI;

/// <summary>
/// Shared UI presentation mappings for Chat channels.
/// </summary>
public static class ChatUiHelper
{
    public static readonly string[] DefaultQuickReactEmojis = ["👍", "❤️", "😂", "😮", "😢", "🔥"];

    /// <summary>
    /// Returns up to <paramref name="count"/> unique quick-reaction emojis, prioritizing the user's
    /// recent emojis and padding with <see cref="DefaultQuickReactEmojis"/> so the row never shrinks.
    /// </summary>
    public static IReadOnlyList<string> GetQuickReactEmojis(IReadOnlyList<string>? recentEmojis, int count)
    {
        if (count <= 0)
            return [];

        if (recentEmojis == null || recentEmojis.Count == 0)
            return DefaultQuickReactEmojis.Take(count).ToArray();

        return recentEmojis
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Concat(DefaultQuickReactEmojis)
            .Distinct()
            .Take(count)
            .ToArray();
    }

    public static string GetChannelIcon(ChatChannel? channel, bool preferVoiceIcon = false, string? defaultIcon = null)
    {
        if (!string.IsNullOrEmpty(channel?.Icon))
            return channel.Icon;

        if (preferVoiceIcon && channel?.IsVoiceChannel == true)
            return Icons.Material.Filled.VolumeUp;

        if (!string.IsNullOrEmpty(defaultIcon))
            return defaultIcon;

        return channel?.ChannelType switch
        {
            ChatChannelType.General => Icons.Material.Filled.Public,
            ChatChannelType.Project => Icons.Material.Filled.Folder,
            ChatChannelType.Team => Icons.Material.Filled.Groups,
            ChatChannelType.Direct => Icons.Material.Filled.Person,
            ChatChannelType.Group => Icons.Material.Filled.Group,
            _ => Icons.Material.Filled.Tag
        };
    }

    public static string GetNotificationIcon(string? level) => level switch
    {
        ChatNotificationLevel.None => Icons.Material.Filled.NotificationsOff,
        ChatNotificationLevel.Mentions => Icons.Material.Filled.AlternateEmail,
        _ => Icons.Material.Filled.Notifications
    };

    public static Color GetNotificationColor(string? level) => level switch
    {
        ChatNotificationLevel.None => Color.Error,
        ChatNotificationLevel.Mentions => Color.Warning,
        _ => Color.Success
    };
}
