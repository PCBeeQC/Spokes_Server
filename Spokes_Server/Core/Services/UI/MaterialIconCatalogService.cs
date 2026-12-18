using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MudBlazor;

namespace Spokes_Server.Core.Services.UI;

public sealed record MaterialIconEntry(string Name, string SearchKey, string Svg, string Style);

/// <summary>
/// Process-wide statically cached catalog of MudBlazor Material icons (Suggested, Filled, Outlined)
/// serialized once as UTF-8 JSON for zero-RTT client-side rendering in <c>IconPicker</c>.
/// </summary>
public sealed partial class MaterialIconCatalogService
{
    private readonly Lazy<(byte[] JsonBytes, string ETag, int TotalCount, HashSet<string> ValidSvgs)> _cachedPayload;
    private static readonly Lazy<HashSet<string>> BuiltInValidSvgs = new(BuildValidSvgSet, isThreadSafe: true);

    public MaterialIconCatalogService()
    {
        _cachedPayload = new Lazy<(byte[], string, int, HashSet<string>)>(BuildPayload, isThreadSafe: true);
    }

    public byte[] GetCatalogJsonBytes() => _cachedPayload.Value.JsonBytes;
    public string GetETag() => _cachedPayload.Value.ETag;
    public int TotalCount => _cachedPayload.Value.TotalCount;

    public bool IsKnownCatalogSvg(string? svg) =>
        !string.IsNullOrWhiteSpace(svg) && _cachedPayload.Value.ValidSvgs.Contains(svg.Trim());

    public static bool IsKnownBuiltInSvg(string? svg) =>
        !string.IsNullOrWhiteSpace(svg) && BuiltInValidSvgs.Value.Contains(svg.Trim());

    private static HashSet<string> BuildValidSvgSet()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var icon in ExtractIcons(typeof(Icons.Material.Filled), "filled"))
            set.Add(icon.Svg.Trim());
        foreach (var icon in ExtractIcons(typeof(Icons.Material.Outlined), "outlined"))
            set.Add(icon.Svg.Trim());
        foreach (var icon in BuildSuggestedIcons())
            set.Add(icon.Svg.Trim());
        return set;
    }

    [GeneratedRegex("(?<=[a-z0-9])([A-Z])|(?<=[A-Z])([A-Z][a-z])|(?<=[a-zA-Z])([0-9])", RegexOptions.Compiled)]
    private static partial Regex FriendlyNameRegex();

    internal static string FormatDisplayName(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return string.Empty;
        return FriendlyNameRegex().Replace(fieldName, " $1$2$3").Trim();
    }

    private static (byte[] JsonBytes, string ETag, int TotalCount, HashSet<string> ValidSvgs) BuildPayload()
    {
        var filled = ExtractIcons(typeof(Icons.Material.Filled), "filled");
        var outlined = ExtractIcons(typeof(Icons.Material.Outlined), "outlined");
        var suggested = BuildSuggestedIcons();

        var validSvgs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in filled) validSvgs.Add(i.Svg.Trim());
        foreach (var i in outlined) validSvgs.Add(i.Svg.Trim());
        foreach (var i in suggested) validSvgs.Add(i.Svg.Trim());

        var dto = new
        {
            suggested = suggested.Select(i => new { n = i.Name, k = i.SearchKey, s = i.Svg, t = i.Style }),
            filled = filled.Select(i => new { n = i.Name, k = i.SearchKey, s = i.Svg, t = i.Style }),
            outlined = outlined.Select(i => new { n = i.Name, k = i.SearchKey, s = i.Svg, t = i.Style })
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        var hash = Convert.ToHexString(SHA256.HashData(bytes))[..16];
        var etag = $"\"icons-{hash}\"";

        return (bytes, etag, filled.Count + outlined.Count, validSvgs);
    }

    private static List<MaterialIconEntry> ExtractIcons(Type type, string style)
    {
        var list = new List<MaterialIconEntry>(2400);
        var seenSvg = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
        {
            if (!field.IsLiteral || field.IsInitOnly || field.FieldType != typeof(string))
                continue;

            var svg = field.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(svg) || !seenSvg.Add(svg))
                continue;

            var friendly = FormatDisplayName(field.Name);
            var searchKey = $"{field.Name} {friendly} {style}".ToLowerInvariant();
            list.Add(new MaterialIconEntry(friendly, searchKey, svg, style));
        }

        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return list;
    }

    private static List<MaterialIconEntry> BuildSuggestedIcons()
    {
        (string Name, string Svg)[] items =
        [
            ("Hub", Icons.Material.Filled.Hub),
            ("Home", Icons.Material.Filled.Home),
            ("Groups", Icons.Material.Filled.Groups),
            ("Family", Icons.Material.Filled.Diversity1),
            ("Gaming", Icons.Material.Filled.SportsEsports),
            ("Work", Icons.Material.Filled.Work),
            ("School", Icons.Material.Filled.School),
            ("Celebration", Icons.Material.Filled.Celebration),
            ("Favorite", Icons.Material.Filled.Favorite),
            ("Public", Icons.Material.Filled.Public),
            ("Star", Icons.Material.Filled.Star),
            ("Shield", Icons.Material.Filled.Shield),
            ("Sparkles", Icons.Material.Filled.AutoAwesome),
            ("Pets", Icons.Material.Filled.Pets),
            ("Music", Icons.Material.Filled.MusicNote),
            ("Travel", Icons.Material.Filled.Flight),
            ("Dining", Icons.Material.Filled.Restaurant),
            ("Fitness", Icons.Material.Filled.FitnessCenter),
            ("Nature", Icons.Material.Filled.Park),
            ("Art", Icons.Material.Filled.Palette),
            ("Forum", Icons.Material.Filled.Forum),
            ("Chat", Icons.Material.Filled.Chat),
            ("Announcements", Icons.Material.Filled.Campaign),
            ("Ideas", Icons.Material.Filled.Lightbulb),
            ("Code", Icons.Material.Filled.Code),
            ("Build", Icons.Material.Filled.Build),
            ("Shopping", Icons.Material.Filled.ShoppingCart),
            ("Auto", Icons.Material.Filled.DirectionsCar),
            ("Cafe", Icons.Material.Filled.LocalCafe),
            ("Anchor", Icons.Material.Filled.Anchor),
            ("Bolt", Icons.Material.Filled.Bolt),
            ("Nature", Icons.Material.Filled.Forest),
            ("Wellness", Icons.Material.Filled.Spa),
            ("Rocket", Icons.Material.Filled.RocketLaunch),
            ("Books", Icons.Material.Filled.MenuBook),
            ("Headphones", Icons.Material.Filled.Headphones),
            ("Arcade", Icons.Material.Filled.VideogameAsset),
            ("Hiking", Icons.Material.Filled.Hiking),
            ("Beach", Icons.Material.Filled.BeachAccess),
            ("Kitchen", Icons.Material.Filled.Kitchen),
            ("Community", Icons.Material.Filled.VolunteerActivism),
            ("Birthday", Icons.Material.Filled.Cake),
            ("Photos", Icons.Material.Filled.PhotoLibrary),
            ("Calendar", Icons.Material.Filled.CalendarMonth),
            ("Movie", Icons.Material.Filled.Movie),
            ("Key", Icons.Material.Filled.Key),
            ("Lock", Icons.Material.Filled.Lock),
            ("Tag", Icons.Material.Filled.Tag)
        ];

        return items
            .Select(i => new MaterialIconEntry(i.Name, $"{i.Name} suggested filled".ToLowerInvariant(), i.Svg, "filled"))
            .ToList();
    }
}
