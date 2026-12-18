using System.Text.RegularExpressions;
using MudBlazor;
using Spokes_Server.Core.Models.Communication;

namespace Spokes_Server.Components.UI;

/// <summary>
/// Shared UI presentation mappings for Chat channels and message previews.
/// </summary>
public static partial class ChatUiHelper
{
    public const int DefaultPreviewMaxLength = 500;

    [GeneratedRegex(@"@\[([^\]]+)\]")]
    private static partial Regex MentionDisplayRegex();

    public static readonly string[] DefaultQuickReactEmojis = ["👍", "❤️", "😂", "😮", "😢", "🔥"];

    /// <summary>
    /// Formats a chat message into a clean single-line preview by collapsing line breaks,
    /// unwrapping stored <c>@[Display Name]</c> mention tokens to <c>@Display Name</c>, and
    /// applying a high payload safety cap so CSS <c>text-overflow: ellipsis</c> owns visual
    /// truncation across desktop and mobile widths without shipping multi-KB text over SignalR.
    /// </summary>
    public static string FormatSingleLinePreview(string? content, int maxLength = DefaultPreviewMaxLength)
    {
        if (string.IsNullOrEmpty(content))
            return string.Empty;

        var singleLine = content
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ');

        var clean = MentionDisplayRegex().Replace(singleLine, "@$1");

        if (maxLength <= 0 || clean.Length <= maxLength)
            return clean;

        var cutLength = maxLength;
        if (cutLength > 1 && char.IsHighSurrogate(clean[cutLength - 1]))
            cutLength--;

        return string.Concat(clean.AsSpan(0, cutLength), "…");
    }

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
