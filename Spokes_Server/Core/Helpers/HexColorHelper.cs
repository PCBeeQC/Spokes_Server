using System;
using System.Text.RegularExpressions;

namespace Spokes_Server.Core.Helpers;

/// <summary>
/// Canonical hex color validator and normalizer shared across profile, team, silo, bot, embed,
/// avatar, and collaborative accent colors. Accepts #RGB, #RRGGBB, and #RRGGBBAA (stripping alpha
/// to #RRGGBB for CSS and SkiaSharp parity) and rejects arbitrary CSS injection payloads.
/// </summary>
public static partial class HexColorHelper
{
    [GeneratedRegex("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    public static bool TryNormalizeHex(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (!HexColorRegex().IsMatch(trimmed))
        {
            return false;
        }

        if (trimmed.Length == 4)
        {
            // Expand #RGB to #RRGGBB for consistent SkiaSharp / CSS / hex-alpha suffixing
            normalized = $"#{trimmed[1]}{trimmed[1]}{trimmed[2]}{trimmed[2]}{trimmed[3]}{trimmed[3]}".ToUpperInvariant();
            return true;
        }

        if (trimmed.Length == 9)
        {
            // Strip #RRGGBBAA alpha channel to #RRGGBB
            normalized = trimmed[..7].ToUpperInvariant();
            return true;
        }

        normalized = trimmed.ToUpperInvariant();
        return true;
    }

    public static string NormalizeOrDefault(string? raw, string defaultHex) =>
        TryNormalizeHex(raw, out var normalized) ? normalized : defaultHex;

    public static string? NormalizeOrNull(string? raw) =>
        TryNormalizeHex(raw, out var normalized) ? normalized : null;
}
