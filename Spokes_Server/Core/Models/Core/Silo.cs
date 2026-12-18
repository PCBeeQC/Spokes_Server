using System;
using System.Collections.Generic;
using System.Linq;
using MudBlazor;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Core.Models.Core;

public static class SiloConstants
{
    public const string DefaultSiloId = "default";
    public const string DefaultSiloCategoryId = "sys_public";
    public const string SiloCategoryPrefix = "silo_cat_";
    public const string DefaultColor = "#1E88E5";
    public static readonly string DefaultIcon = Icons.Material.Filled.Hub;

    /// <summary>
    /// Expanded accessible palette of 20 visually distinct silo accent colors.
    /// </summary>
    public static readonly IReadOnlyList<string> ColorPalette =
    [
        "#1E88E5", // Blue
        "#43A047", // Green
        "#8E24AA", // Purple
        "#FB8C00", // Orange
        "#E53935", // Red
        "#00897B", // Teal
        "#D81B60", // Pink
        "#546E7A", // Slate
        "#3949AB", // Indigo
        "#00ACC1", // Cyan
        "#7CB342", // Light Green
        "#F4511E", // Deep Orange
        "#5E35B1", // Deep Purple
        "#039BE5", // Sky Blue
        "#C0CA33", // Lime
        "#FFB300", // Amber
        "#6D4C41", // Brown
        "#AD1457", // Berry
        "#2E7D32", // Forest
        "#283593"  // Navy
    ];

    /// <summary>
    /// Curated fallback Material Filled icons used when auto-assigning a unique icon to a new silo.
    /// </summary>
    public static readonly IReadOnlyList<string> SuggestedIcons =
    [
        Icons.Material.Filled.Hub,
        Icons.Material.Filled.Home,
        Icons.Material.Filled.Groups,
        Icons.Material.Filled.Diversity1,
        Icons.Material.Filled.SportsEsports,
        Icons.Material.Filled.Work,
        Icons.Material.Filled.School,
        Icons.Material.Filled.Celebration,
        Icons.Material.Filled.Favorite,
        Icons.Material.Filled.Public,
        Icons.Material.Filled.Star,
        Icons.Material.Filled.Shield,
        Icons.Material.Filled.AutoAwesome,
        Icons.Material.Filled.Pets,
        Icons.Material.Filled.MusicNote,
        Icons.Material.Filled.Flight,
        Icons.Material.Filled.Restaurant,
        Icons.Material.Filled.FitnessCenter,
        Icons.Material.Filled.Park,
        Icons.Material.Filled.Palette
    ];

    public static string ResolveColor(string? color) =>
        HexColorHelper.NormalizeOrDefault(color, DefaultColor);

    public static string ResolveIcon(string? icon) =>
        SvgIconValidator.SanitizeOrDefault(icon, DefaultIcon);

    public static string GetDefaultCategoryId(string siloId) =>
        string.Equals(siloId, DefaultSiloId, StringComparison.Ordinal)
            ? DefaultSiloCategoryId
            : $"{SiloCategoryPrefix}{siloId}";

    public static string NormalizeSiloId(string? siloId) =>
        string.IsNullOrWhiteSpace(siloId) ? DefaultSiloId : siloId.Trim();
}

/// <summary>
/// A standalone community workspace ("virtual server") inside a single Spokes instance.
/// Members can belong to multiple silos; channels, categories, groups, invites, and
/// delegated management/moderation are strictly scoped to each silo.
/// </summary>
public class Silo : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Icon { get; set; }
    public string Color { get; set; } = SiloConstants.DefaultColor;

    /// <summary>
    /// Marks the server's primary default silo created during bootstrap/upgrade.
    /// Cannot be deleted while it is the only silo.
    /// </summary>
    public bool IsDefault { get; set; }

    /// <summary>
    /// Category ID of this silo's default channel bucket (e.g. "sys_public" for the default silo).
    /// </summary>
    public string DefaultCategoryId { get; set; } = string.Empty;

    public int DisplayOrder { get; set; }

    /// <summary>
    /// Canonical list of Employee IDs belonging to this silo.
    /// Invariant: every entry in <see cref="ManagerIds"/> is also in <see cref="MemberIds"/>.
    /// </summary>
    public List<string> MemberIds { get; set; } = [];

    /// <summary>
    /// Employee IDs with delegated Silo Manager authority for this silo.
    /// </summary>
    public List<string> ManagerIds { get; set; } = [];

    /// <summary>
    /// Employee IDs currently suspended (read-only) within this silo.
    /// Invariant: every entry is in <see cref="MemberIds"/> and not in <see cref="ManagerIds"/>.
    /// </summary>
    public List<string> SuspendedMemberIds { get; set; } = [];

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string CreatedById { get; set; } = string.Empty;

    public bool IsMember(string? employeeId) =>
        !string.IsNullOrWhiteSpace(employeeId) &&
        MemberIds != null &&
        MemberIds.Contains(employeeId, StringComparer.Ordinal);

    public bool IsManager(string? employeeId) =>
        !string.IsNullOrWhiteSpace(employeeId) &&
        ManagerIds != null &&
        ManagerIds.Contains(employeeId, StringComparer.Ordinal);

    public bool IsSuspendedMember(string? employeeId) =>
        !string.IsNullOrWhiteSpace(employeeId) &&
        SuspendedMemberIds != null &&
        SuspendedMemberIds.Contains(employeeId, StringComparer.Ordinal);

    public void Normalize()
    {
        MemberIds ??= [];
        ManagerIds ??= [];
        SuspendedMemberIds ??= [];

        var distinctMembers = MemberIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var distinctManagers = ManagerIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Managers are always members of the silo they manage
        foreach (var managerId in distinctManagers)
        {
            if (!distinctMembers.Contains(managerId, StringComparer.Ordinal))
            {
                distinctMembers.Add(managerId);
            }
        }

        MemberIds = distinctMembers;
        ManagerIds = distinctManagers;

        var memberSet = new HashSet<string>(distinctMembers, StringComparer.Ordinal);
        var managerSet = new HashSet<string>(distinctManagers, StringComparer.Ordinal);
        SuspendedMemberIds = SuspendedMemberIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && memberSet.Contains(id) && !managerSet.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Color = SiloConstants.ResolveColor(Color);
        if (!string.IsNullOrWhiteSpace(Icon))
        {
            Icon = SvgIconValidator.SanitizeOrNull(Icon);
        }

        if (string.IsNullOrWhiteSpace(DefaultCategoryId) && !string.IsNullOrWhiteSpace(Id))
        {
            DefaultCategoryId = SiloConstants.GetDefaultCategoryId(Id);
        }
    }

    public Silo Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        Icon = Icon,
        Color = Color,
        IsDefault = IsDefault,
        DefaultCategoryId = DefaultCategoryId,
        DisplayOrder = DisplayOrder,
        MemberIds = MemberIds != null ? [.. MemberIds] : [],
        ManagerIds = ManagerIds != null ? [.. ManagerIds] : [],
        SuspendedMemberIds = SuspendedMemberIds != null ? [.. SuspendedMemberIds] : [],
        CreatedAtUtc = CreatedAtUtc,
        CreatedById = CreatedById
    };

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is Silo other && string.Equals(Id, other.Id, StringComparison.Ordinal);
    }

    public override int GetHashCode() => Id?.GetHashCode(StringComparison.Ordinal) ?? base.GetHashCode();
}
