using System.Collections.Generic;
using System.Text.RegularExpressions;
using Spokes_Server.Core.Models.Communication.Integrations;

namespace Spokes_Server.Core.Models.Communication;

public static class ChatPreviewFormatter
{
    private static readonly Regex GifRegex = new(@"!\[gif\]\([^)]+\)|\[gif\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string FormatPreviewContent(
        string? rawContent,
        List<ChatAttachment>? attachments = null,
        List<ChatMessageEmbed>? embeds = null)
    {
        if (string.IsNullOrEmpty(rawContent))
        {
            if (embeds != null && embeds.Count > 0)
            {
                var firstEmbed = embeds[0];
                if (!string.IsNullOrWhiteSpace(firstEmbed.Title)) return firstEmbed.Title.Trim();
                if (!string.IsNullOrWhiteSpace(firstEmbed.Description)) return firstEmbed.Description.Trim();
                return "Embed";
            }

            if (attachments != null && attachments.Count > 0)
            {
                var firstAttachment = attachments[0];
                if (firstAttachment.FileName.StartsWith("VoiceMessage_"))
                {
                    return "🎤 Voice Memo";
                }
                if (firstAttachment.ContentType.StartsWith("audio/"))
                {
                    return "🎵 Sent audio";
                }
                if (firstAttachment.ContentType.StartsWith("image/"))
                {
                    return "📷 Sent an image";
                }
                if (firstAttachment.ContentType.StartsWith("video/"))
                {
                    return "🎞️ Sent a video";
                }
                return "📎 Sent a file";
            }
            return "📎 Attachment";
        }

        var formatted = rawContent;

        // 1. Handle GIFs
        formatted = GifRegex.Replace(formatted, "Sent a GIF");

        // 2. Handle Rich Tags: #[Title](type:Id)
        formatted = ChatEntityTagHelper.EntityTagRegex.Replace(formatted, match =>
        {
            var title = match.Groups[1].Value;
            var type = match.Groups[2].Value.ToLowerInvariant();

            return type switch
            {
                "event" => $"📅 {title}",
                "poll" => $"📊 {title}",
                "album" => $"shared {title} album",
                "eventalbum" => $"📸 {title}",
                _ => $"shared {title} {type}"
            };
        });

        return formatted;
    }

    public static string FormatAndTruncatePreview(
        string? rawContent,
        List<ChatAttachment>? attachments = null,
        int maxLength = 30,
        List<ChatMessageEmbed>? embeds = null)
    {
        var formatted = FormatPreviewContent(rawContent, attachments, embeds);
        if (string.IsNullOrEmpty(formatted)) return "";
        
        return formatted.Length > maxLength ? formatted[..(maxLength - 3)] + "..." : formatted;
    }
}
