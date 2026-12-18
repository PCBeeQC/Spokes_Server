using System;
using System.Collections.Generic;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication.Integrations;

namespace Spokes_Server.Core.Services.Communication.Integrations;

/// <summary>
/// Normalizes and sanitizes rich <see cref="ChatMessageEmbed"/> instances from Discord, Slack, GitHub,
/// and Native Bot payloads, enforcing strict URL scheme validation and length ceilings.
/// </summary>
public static class ChatEmbedSanitizer
{
    public const int MaxTitleLength = 256;
    public const int MaxDescriptionLength = 4096;
    public const int MaxFieldCount = 25;
    public const int MaxFieldNameLength = 256;
    public const int MaxFieldValueLength = 1024;
    public const int MaxFooterLength = 2048;
    public const int MaxAuthorNameLength = 256;

    public static List<ChatMessageEmbed> SanitizeList(IEnumerable<ChatMessageEmbed>? embeds, int maxEmbeds = 10)
    {
        if (embeds == null || maxEmbeds <= 0) return [];

        var result = new List<ChatMessageEmbed>();
        foreach (var raw in embeds)
        {
            if (result.Count >= maxEmbeds) break;
            var cleaned = Sanitize(raw);
            if (cleaned != null)
            {
                result.Add(cleaned);
            }
        }
        return result;
    }

    public static ChatMessageEmbed? Sanitize(ChatMessageEmbed? raw)
    {
        if (raw == null) return null;

        var title = Truncate(raw.Title, MaxTitleLength);
        var url = SanitizeExternalUrl(raw.Url);
        var description = Truncate(raw.Description, MaxDescriptionLength);
        var colorHex = NormalizeColorHex(raw.ColorHex);
        var thumbnailUrl = SanitizeExternalUrl(raw.ThumbnailUrl);
        var imageUrl = SanitizeExternalUrl(raw.ImageUrl);

        ChatEmbedAuthor? author = null;
        if (raw.Author != null && !string.IsNullOrWhiteSpace(raw.Author.Name))
        {
            author = new ChatEmbedAuthor
            {
                Name = Truncate(raw.Author.Name, MaxAuthorNameLength)!,
                Url = SanitizeExternalUrl(raw.Author.Url),
                IconUrl = SanitizeExternalUrl(raw.Author.IconUrl)
            };
        }

        ChatEmbedFooter? footer = null;
        if (raw.Footer != null && !string.IsNullOrWhiteSpace(raw.Footer.Text))
        {
            footer = new ChatEmbedFooter
            {
                Text = Truncate(raw.Footer.Text, MaxFooterLength)!,
                IconUrl = SanitizeExternalUrl(raw.Footer.IconUrl)
            };
        }

        var fields = new List<ChatEmbedField>();
        if (raw.Fields != null)
        {
            foreach (var f in raw.Fields)
            {
                if (fields.Count >= MaxFieldCount) break;
                if (f == null || (string.IsNullOrWhiteSpace(f.Name) && string.IsNullOrWhiteSpace(f.Value))) continue;
                fields.Add(new ChatEmbedField
                {
                    Name = Truncate(f.Name, MaxFieldNameLength) ?? string.Empty,
                    Value = Truncate(f.Value, MaxFieldValueLength) ?? string.Empty,
                    Inline = f.Inline
                });
            }
        }

        bool hasVisibleContent =
            !string.IsNullOrWhiteSpace(title) ||
            !string.IsNullOrWhiteSpace(description) ||
            author != null ||
            footer != null ||
            fields.Count > 0 ||
            !string.IsNullOrWhiteSpace(thumbnailUrl) ||
            !string.IsNullOrWhiteSpace(imageUrl);

        if (!hasVisibleContent) return null;

        return new ChatMessageEmbed
        {
            Title = title,
            Url = url,
            Description = description,
            ColorHex = colorHex,
            Timestamp = raw.Timestamp,
            Author = author,
            Fields = fields,
            ThumbnailUrl = thumbnailUrl,
            ImageUrl = imageUrl,
            Footer = footer
        };
    }

    public static string? SanitizeExternalUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var trimmed = rawUrl.Trim();
        if (trimmed.Length > 2048) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return uri.ToString();
    }

    public static string? NormalizeColorHex(string? rawColor)
    {
        if (string.IsNullOrWhiteSpace(rawColor)) return null;
        var trimmed = rawColor.Trim();

        // Support named Slack colors ("good", "warning", "danger")
        if (string.Equals(trimmed, "good", StringComparison.OrdinalIgnoreCase)) return "#2eb886";
        if (string.Equals(trimmed, "warning", StringComparison.OrdinalIgnoreCase)) return "#daa038";
        if (string.Equals(trimmed, "danger", StringComparison.OrdinalIgnoreCase)) return "#a30200";

        if (!trimmed.StartsWith('#')) trimmed = "#" + trimmed;
        return HexColorHelper.TryNormalizeHex(trimmed, out var normalized)
            ? normalized.ToLowerInvariant()
            : null;
    }

    public static string? FromDiscordIntColor(int? discordColor)
    {
        if (!discordColor.HasValue || discordColor.Value < 0 || discordColor.Value > 0xFFFFFF) return null;
        return $"#{discordColor.Value:x6}";
    }

    private static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLen ? trimmed[..maxLen] : trimmed;
    }
}
