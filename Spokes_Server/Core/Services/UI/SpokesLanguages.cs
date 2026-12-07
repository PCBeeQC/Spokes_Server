using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using Spokes_Server.Resources;

namespace Spokes_Server.Core.Services.UI;

/// <summary>
/// Metadata for a display language supported by Spokes.
/// </summary>
public sealed record SpokesLanguageOption(
    string CultureCode,
    string? ResourceCode,
    string DisplayName,
    IReadOnlyList<string> SupportedCultureCodes);

/// <summary>
/// Single source of truth for Spokes display languages, ASP.NET Core RequestLocalization
/// supported UI cultures, and the User Settings language selector.
/// A configured language automatically activates at runtime once its compiled satellite
/// AppResources assembly is present and non-empty.
/// </summary>
public static class SpokesLanguages
{
    public const string DefaultCultureCode = "en-US";

    /// <summary>
    /// Complete ordered catalog of all languages configured for Spokes (English + 17 translations).
    /// </summary>
    public static readonly IReadOnlyList<SpokesLanguageOption> All =
    [
        new("en-US", null, "English (US)", ["en-US", "en"]),
        new("zh-CN", "zh-Hans", "简体中文 (Chinese Simplified)", ["zh-CN", "zh-Hans", "zh"]),
        new("cs-CZ", "cs", "Čeština (Czech)", ["cs-CZ", "cs"]),
        new("da-DK", "da", "Dansk (Danish)", ["da-DK", "da"]),
        new("nl-NL", "nl", "Nederlands (Dutch)", ["nl-NL", "nl"]),
        new("fi-FI", "fi", "Suomi (Finnish)", ["fi-FI", "fi"]),
        new("fr-FR", "fr", "Français (French)", ["fr-FR", "fr"]),
        new("de-DE", "de", "Deutsch (German)", ["de-DE", "de"]),
        new("it-IT", "it", "Italiano (Italian)", ["it-IT", "it"]),
        new("ja-JP", "ja", "日本語 (Japanese)", ["ja-JP", "ja"]),
        new("ko-KR", "ko", "한국어 (Korean)", ["ko-KR", "ko"]),
        new("nb-NO", "nb", "Norsk (Norwegian)", ["nb-NO", "nb", "no"]),
        new("pl-PL", "pl", "Polski (Polish)", ["pl-PL", "pl"]),
        new("pt-PT", "pt", "Português (Portuguese)", ["pt-PT", "pt-BR", "pt"]),
        new("ru-RU", "ru", "Русский (Russian)", ["ru-RU", "ru"]),
        new("es-ES", "es", "Español (Spanish)", ["es-ES", "es"]),
        new("sv-SE", "sv", "Svenska (Swedish)", ["sv-SE", "sv"]),
        new("tr-TR", "tr", "Türkçe (Turkish)", ["tr-TR", "tr"])
    ];

    private static readonly Lazy<IReadOnlyList<SpokesLanguageOption>> _available = new(DiscoverAvailableLanguages);

    /// <summary>
    /// Returns English plus every configured language that has a compiled, non-empty
    /// <see cref="AppResources"/> satellite resource set available at runtime.
    /// </summary>
    public static IReadOnlyList<SpokesLanguageOption> GetAvailable() => _available.Value;

    /// <summary>
    /// Returns all <see cref="CultureInfo"/> entries (specific + neutral/fallback aliases)
    /// for every currently available language, ready for <c>RequestLocalizationOptions.SupportedUICultures</c>.
    /// </summary>
    public static CultureInfo[] GetSupportedUICultures() =>
        GetAvailable()
            .SelectMany(l => l.SupportedCultureCodes)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(CultureInfo.GetCultureInfo)
            .ToArray();

    /// <summary>
    /// Normalizes a stored or browser-detected culture string (e.g. "fr", "fr-CA", "zh-Hans", "no", "pt-BR")
    /// to its matching primary UI dropdown <see cref="SpokesLanguageOption.CultureCode"/>.
    /// </summary>
    public static string NormalizeSelection(string? cultureName, IReadOnlyList<SpokesLanguageOption>? options = null)
    {
        var list = options ?? GetAvailable();
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return DefaultCultureCode;
        }

        var trimmed = cultureName.Trim();

        // 1. Exact match against primary code or configured alias codes
        var direct = list.FirstOrDefault(l =>
            string.Equals(l.CultureCode, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(l.ResourceCode, trimmed, StringComparison.OrdinalIgnoreCase) ||
            l.SupportedCultureCodes.Any(c => string.Equals(c, trimmed, StringComparison.OrdinalIgnoreCase)));
        if (direct != null)
        {
            return direct.CultureCode;
        }

        // 2. Neutral two-letter prefix fallback (e.g. fr-CA -> fr-FR, de-AT -> de-DE, es-MX -> es-ES)
        var dashIdx = trimmed.IndexOf('-');
        if (dashIdx > 0)
        {
            var prefix = trimmed[..dashIdx];
            var byPrefix = list.FirstOrDefault(l =>
                l.SupportedCultureCodes.Any(c => string.Equals(c, prefix, StringComparison.OrdinalIgnoreCase)));
            if (byPrefix != null)
            {
                return byPrefix.CultureCode;
            }
        }

        return DefaultCultureCode;
    }

    private static IReadOnlyList<SpokesLanguageOption> DiscoverAvailableLanguages()
    {
        var rm = new ResourceManager(typeof(AppResources));
        var result = new List<SpokesLanguageOption>();

        foreach (var option in All)
        {
            if (string.IsNullOrEmpty(option.ResourceCode))
            {
                result.Add(option);
                continue;
            }

            if (HasCompiledSatelliteResources(rm, option.ResourceCode))
            {
                result.Add(option);
            }
        }

        return result;
    }

    private static bool HasCompiledSatelliteResources(ResourceManager rm, string resourceCode)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(resourceCode);
            var set = rm.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
            if (set == null)
            {
                return false;
            }

            var enumerator = set.GetEnumerator();
            return enumerator.MoveNext();
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
        catch (MissingManifestResourceException)
        {
            return false;
        }
    }
}
