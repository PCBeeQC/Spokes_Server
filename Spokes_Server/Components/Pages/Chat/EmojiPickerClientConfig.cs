using System.Text.Json.Serialization;
using Microsoft.Extensions.Localization;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Components.Pages.Chat;

/// <summary>
/// Builds the <c>window.__spokesBootConfig.emojiPicker</c> section consumed by the client-side
/// emoji/GIF picker (<c>wwwroot/js/spokes-emoji-picker.js</c>): localized strings, localized
/// emoji category names, and whether a GIF provider is configured (never the API key).
/// Rendered once per page load in <c>App.razor</c>, so opening the picker needs no interop.
/// </summary>
public static class EmojiPickerClientConfig
{
    public const string DefaultGifProvider = "Spokes Default Provider";

    public static EmojiPickerClientConfigDto Build(IStringLocalizer loc, CompanyProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(loc);

        var strings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["emojis"] = loc["Emojis"].Value,
            ["gifs"] = loc["GIFs"].Value,
            ["searchEmoji"] = loc["Search emoji..."].Value,
            ["searchGifs"] = loc["Search GIFs..."].Value,
            ["searchKlipy"] = loc["Search KLIPY"].Value,
            ["noEmojis"] = loc["No emojis found"].Value,
            ["noGifs"] = loc["No GIFs found"].Value,
            ["typeToSearchGifs"] = loc["Type to search GIFs"].Value,
            ["retry"] = loc["Retry"].Value,
            ["removeEmoji"] = loc["Remove Emoji"].Value,
            ["gifError"] = loc["Error fetching GIFs. Please check your connection."].Value
        };

        // Keys match the gemoji category names in wwwroot/data/emoji.json.
        var categories = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Recent"] = loc["Recent"].Value,
            ["Smileys & Emotion"] = loc["Smileys & Emotion"].Value,
            ["People & Body"] = loc["People & Body"].Value,
            ["Animals & Nature"] = loc["Animals & Nature"].Value,
            ["Food & Drink"] = loc["Food & Drink"].Value,
            ["Travel & Places"] = loc["Travel & Places"].Value,
            ["Activities"] = loc["Activities"].Value,
            ["Objects"] = loc["Objects"].Value,
            ["Symbols"] = loc["Symbols"].Value,
            ["Flags"] = loc["Flags"].Value
        };

        return new EmojiPickerClientConfigDto(strings, categories, BuildGifConfig(profile));
    }

    public static EmojiPickerGifConfigDto BuildGifConfig(CompanyProfile? profile)
    {
        var provider = profile?.GifProvider ?? string.Empty;
        var enabled = !string.IsNullOrEmpty(provider) &&
                      provider != "None" &&
                      (provider == DefaultGifProvider || !string.IsNullOrEmpty(profile?.GifApiKey));
        if (!enabled)
        {
            return new EmojiPickerGifConfigDto(false, string.Empty);
        }

        return new EmojiPickerGifConfigDto(true, provider == DefaultGifProvider ? "Klipy" : provider);
    }
}

public sealed record EmojiPickerClientConfigDto(
    [property: JsonPropertyName("strings")] IReadOnlyDictionary<string, string> Strings,
    [property: JsonPropertyName("categories")] IReadOnlyDictionary<string, string> Categories,
    [property: JsonPropertyName("gifs")] EmojiPickerGifConfigDto Gifs);

public sealed record EmojiPickerGifConfigDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("provider")] string Provider);
