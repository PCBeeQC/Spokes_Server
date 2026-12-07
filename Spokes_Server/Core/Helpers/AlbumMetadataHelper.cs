using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Helpers;

/// <summary>
/// Pure helper for sanitizing, formatting, batch-transforming, and encrypting/decrypting
/// album descriptions and per-media captions/EXIF metadata.
/// </summary>
public static partial class AlbumMetadataHelper
{
    public const int MaxTitleLength = 200;
    public const int MaxCaptionLength = 4000;
    public const int MaxAlbumDescriptionLength = 2000;
    public const int MaxExifFieldLength = 120;

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> BoilerplateExifDescriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "OLYMPUS DIGITAL CAMERA",
        "SONY DSC",
        "DCF 1.0",
        "EXIF_JPEG_PICTURE",
        "DCIM",
        "MINOLTA DIGITAL CAMERA",
        "KONICA MINOLTA DIGITAL CAMERA",
        "SAMSUNG",
        "KODAK DIGITAL STILL CAMERA",
        "DEFAULT",
        "HDR",
        "BTR",
        "RPT",
        "NOR",
        "QCAM",
        "JFIF"
    };

    [GeneratedRegex(@"https?://[^\s<>&""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HttpUrlRegex();

    /// <summary>
    /// Normalizes a single-line or multiline text field: strips disallowed control characters,
    /// normalizes CRLF/CR to LF, trims outer whitespace, and enforces a maximum length.
    /// </summary>
    public static string? SanitizeText(string? input, int maxLength, bool allowNewlines)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var normalized = input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sb = new StringBuilder(Math.Min(normalized.Length, maxLength));
        foreach (var ch in normalized)
        {
            if (ch == '\n')
            {
                sb.Append(allowNewlines ? '\n' : ' ');
            }
            else if (ch == '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }

            if (sb.Length >= maxLength)
            {
                break;
            }
        }

        var trimmed = sb.ToString().Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Filters out common camera-firmware boilerplate EXIF ImageDescription values
    /// (e.g., "OLYMPUS DIGITAL CAMERA", "SONY DSC", "DCF 1.0") while preserving genuine user captions.
    /// </summary>
    public static string? SanitizeExifCaption(string? rawCaption)
    {
        var cleaned = SanitizeText(rawCaption, MaxCaptionLength, allowNewlines: true);
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        if (BoilerplateExifDescriptions.Contains(cleaned))
        {
            return null;
        }

        return cleaned;
    }

    /// <summary>
    /// Sanitizes an incoming <see cref="AlbumMediaMetadata"/> instance (e.g., from client-side EXIF/IPTC/XMP extraction).
    /// Returns <c>null</c> if all meaningful fields are empty after sanitization.
    /// </summary>
    public static AlbumMediaMetadata? SanitizeMetadata(AlbumMediaMetadata? raw, bool filterExifBoilerplate = false)
    {
        if (raw == null)
        {
            return null;
        }

        var title = SanitizeText(raw.Title, MaxTitleLength, allowNewlines: false);
        var caption = filterExifBoilerplate
            ? SanitizeExifCaption(raw.Caption)
            : SanitizeText(raw.Caption, MaxCaptionLength, allowNewlines: true);

        // If title and caption are identical from redundant EXIF/IPTC tags, keep caption and drop duplicate title.
        if (filterExifBoilerplate &&
            !string.IsNullOrEmpty(title) &&
            !string.IsNullOrEmpty(caption) &&
            string.Equals(title, caption, StringComparison.Ordinal))
        {
            title = null;
        }

        var sanitized = new AlbumMediaMetadata
        {
            Title = title,
            Caption = caption,
            CameraMake = SanitizeText(raw.CameraMake, MaxExifFieldLength, allowNewlines: false),
            CameraModel = SanitizeText(raw.CameraModel, MaxExifFieldLength, allowNewlines: false),
            LensModel = SanitizeText(raw.LensModel, MaxExifFieldLength, allowNewlines: false),
            FocalLength = SanitizeText(raw.FocalLength, 32, allowNewlines: false),
            Aperture = SanitizeText(raw.Aperture, 32, allowNewlines: false),
            ShutterSpeed = SanitizeText(raw.ShutterSpeed, 32, allowNewlines: false),
            Iso = raw.Iso is > 0 and <= 10_000_000 ? raw.Iso : null,
            DateTakenUtc = raw.DateTakenUtc.HasValue && raw.DateTakenUtc.Value.Year >= 1970 && raw.DateTakenUtc.Value.Year <= 2100
                ? DateTime.SpecifyKind(raw.DateTakenUtc.Value, DateTimeKind.Utc)
                : null,
            CaptionUpdatedAtUtc = raw.CaptionUpdatedAtUtc,
            CaptionUpdatedByUserId = SanitizeText(raw.CaptionUpdatedByUserId, 128, allowNewlines: false)
        };

        return sanitized.HasAnyContent ? sanitized : null;
    }

    /// <summary>
    /// Safely renders plain multiline text as HTML: HTML-encodes everything, preserves newlines as <c>&lt;br /&gt;</c>,
    /// and turns <c>http://</c> / <c>https://</c> URLs into safe external anchor tags.
    /// </summary>
    public static string FormatPlainTextAsHtml(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length + 32);
        int lastIndex = 0;

        foreach (Match match in HttpUrlRegex().Matches(normalized))
        {
            if (match.Index > lastIndex)
            {
                AppendEncodedSegment(sb, normalized[lastIndex..match.Index]);
            }

            var rawUrl = match.Value;
            // Trim trailing sentence punctuation that is rarely part of the URL itself
            var trimmedUrl = rawUrl.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']');
            var trailing = rawUrl[trimmedUrl.Length..];

            if (Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                var encodedHref = WebUtility.HtmlEncode(uri.AbsoluteUri);
                var encodedText = WebUtility.HtmlEncode(trimmedUrl);
                sb.Append("<a href=\"").Append(encodedHref)
                  .Append("\" target=\"_blank\" rel=\"noopener noreferrer\" class=\"spokes-caption-link\">")
                  .Append(encodedText).Append("</a>");
            }
            else
            {
                AppendEncodedSegment(sb, trimmedUrl);
            }

            if (!string.IsNullOrEmpty(trailing))
            {
                AppendEncodedSegment(sb, trailing);
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < normalized.Length)
        {
            AppendEncodedSegment(sb, normalized[lastIndex..]);
        }

        return sb.ToString();
    }

    private static void AppendEncodedSegment(StringBuilder sb, string segment)
    {
        var encoded = WebUtility.HtmlEncode(segment);
        sb.Append(encoded.Replace("\n", "<br />", StringComparison.Ordinal));
    }

    /// <summary>
    /// Serializes and encrypts <see cref="AlbumMediaMetadata"/> with the album AES key.
    /// </summary>
    public static string? EncryptMetadata(AlbumMediaMetadata? metadata, ICryptoService crypto, string plainAlbumKey)
    {
        if (metadata == null || !metadata.HasAnyContent)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(crypto);
        if (string.IsNullOrEmpty(plainAlbumKey))
        {
            throw new ArgumentException("Plain album key is required to encrypt metadata.", nameof(plainAlbumKey));
        }

        var json = JsonSerializer.Serialize(metadata, MetadataJsonOptions);
        return crypto.EncryptAes(json, plainAlbumKey);
    }

    /// <summary>
    /// Decrypts and deserializes <see cref="AlbumMediaMetadata"/> from an encrypted envelope.
    /// Returns <c>null</c> if empty or decryption fails.
    /// </summary>
    public static AlbumMediaMetadata? DecryptMetadata(string? encryptedMetadata, ICryptoService crypto, string? plainAlbumKey)
    {
        if (string.IsNullOrWhiteSpace(encryptedMetadata) || string.IsNullOrEmpty(plainAlbumKey))
        {
            return null;
        }

        try
        {
            var json = crypto.DecryptAes(encryptedMetadata, plainAlbumKey);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<AlbumMediaMetadata>(json, MetadataJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves an album's readable description, decrypting <see cref="Album.EncryptedDescription"/>
    /// when encrypted and falling back to legacy plaintext <see cref="Album.Description"/>.
    /// </summary>
    public static string ResolveAlbumDescription(Album? album, ICryptoService crypto, string? plainAlbumKey)
    {
        if (album == null)
        {
            return string.Empty;
        }

        if (album.IsEncrypted && !string.IsNullOrWhiteSpace(album.EncryptedDescription))
        {
            if (string.IsNullOrEmpty(plainAlbumKey))
            {
                return string.Empty;
            }

            try
            {
                return crypto.DecryptAes(album.EncryptedDescription, plainAlbumKey) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        return album.Description ?? string.Empty;
    }

    /// <summary>
    /// Resolves a media item's metadata (decrypting <see cref="AlbumMedia.EncryptedMetadata"/> when encrypted,
    /// or returning plaintext <see cref="AlbumMedia.Metadata"/>).
    /// </summary>
    public static AlbumMediaMetadata? ResolveMediaMetadata(Album? album, AlbumMedia? media, ICryptoService crypto, string? plainAlbumKey)
    {
        if (album == null || media == null)
        {
            return null;
        }

        if (album.IsEncrypted && !string.IsNullOrWhiteSpace(media.EncryptedMetadata))
        {
            return DecryptMetadata(media.EncryptedMetadata, crypto, plainAlbumKey);
        }

        return media.Metadata;
    }
}
