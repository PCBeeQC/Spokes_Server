using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Spokes_Server.Core.Models.Communication;

/// <summary>
/// Single source of truth for formatting, sanitizing, and parsing rich chat entity tags
/// in the canonical <c>#[Title](type:Id)</c> format (polls, events, albums, projects, etc.).
/// </summary>
public static class ChatEntityTagHelper
{
    public static readonly Regex EntityTagRegex = new(
        @"#\[([^\]]+)\]\(([a-zA-Z0-9_-]+):([^\)]+)\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WhitespaceCollapseRegex = new(@"\s+", RegexOptions.Compiled);

    public static string SanitizeTitle(string? title, string fallback = "Item")
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return fallback;
        }

        var normalized = title
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("[", "(", StringComparison.Ordinal)
            .Replace("]", ")", StringComparison.Ordinal);

        normalized = WhitespaceCollapseRegex.Replace(normalized, " ").Trim();
        return string.IsNullOrEmpty(normalized) ? fallback : normalized;
    }

    public static string FormatTag(string type, string id, string? title)
    {
        var normalizedType = (type ?? string.Empty).Trim().ToLowerInvariant();
        var cleanId = (id ?? string.Empty).Trim().Replace(")", string.Empty, StringComparison.Ordinal);
        var fallbackTitle = normalizedType switch
        {
            "poll" => "Poll",
            "event" => "Event",
            "album" => "Album",
            "eventalbum" => "Event Album",
            _ => "Item"
        };
        var cleanTitle = SanitizeTitle(title, fallbackTitle);
        return $"#[{cleanTitle}]({normalizedType}:{cleanId})";
    }

    public static IEnumerable<(string Type, string Id, string Title)> ParseTags(string? content)
    {
        if (string.IsNullOrEmpty(content) || !content.Contains("#[", StringComparison.Ordinal))
        {
            yield break;
        }

        foreach (Match match in EntityTagRegex.Matches(content))
        {
            var title = match.Groups[1].Value;
            var type = match.Groups[2].Value.ToLowerInvariant();
            var id = match.Groups[3].Value.Trim();
            if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(id))
            {
                yield return (type, id, title);
            }
        }
    }
}
