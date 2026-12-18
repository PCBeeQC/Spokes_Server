using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Helpers;

public enum SidebarSectionKind
{
    Silo,
    GlobalCategory
}

public sealed record SidebarSectionItem(
    string Key,
    SidebarSectionKind Kind,
    string? SiloId,
    string? CategoryId);

/// <summary>
/// Single source of truth for Silo, top-level sidebar section (Silos + Group Chats + Direct Messages),
/// and ChatCategory ordering math shared across SiloService, ChatService, ChatSidebar, and dialogs.
/// </summary>
public static class SidebarOrderHelper
{
    public const string PublicCategoryId = "sys_public";
    public const string ProjectsCategoryId = "sys_projects";
    public const string TeamsCategoryId = "sys_teams";
    public const string GroupsCategoryId = "sys_groups";
    public const string DirectCategoryId = "sys_direct";
    public const string ArchiveCategoryId = "sys_archive";
    public const int ArchiveDisplayOrder = 10000;
    public const string SiloSectionPrefix = "silo:";

    public static string GetSiloSectionKey(string siloId) => $"{SiloSectionPrefix}{siloId}";

    public static bool DoesCategoryBelongToSilo(ChatCategory cat, string siloId, string? defaultCategoryId = null)
    {
        if (cat == null || string.IsNullOrWhiteSpace(siloId)) return false;
        if (string.Equals(cat.Id, ArchiveCategoryId, StringComparison.Ordinal)) return false;

        if (!string.IsNullOrWhiteSpace(cat.SiloId) &&
            string.Equals(SiloConstants.NormalizeSiloId(cat.SiloId), siloId, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(defaultCategoryId) &&
            string.Equals(cat.Id, defaultCategoryId, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(cat.Id, PublicCategoryId, StringComparison.Ordinal) &&
            string.Equals(siloId, SiloConstants.DefaultSiloId, StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    public static string? ResolveCategorySiloId(ChatCategory cat, IReadOnlyList<Silo>? silos = null)
    {
        if (cat == null || string.Equals(cat.Id, ArchiveCategoryId, StringComparison.Ordinal))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(cat.SiloId))
        {
            return SiloConstants.NormalizeSiloId(cat.SiloId);
        }

        if (silos != null)
        {
            var match = silos.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(s.DefaultCategoryId) &&
                string.Equals(s.DefaultCategoryId, cat.Id, StringComparison.Ordinal));
            if (match != null)
            {
                return match.Id;
            }
        }

        if (string.Equals(cat.Id, PublicCategoryId, StringComparison.Ordinal))
        {
            return SiloConstants.DefaultSiloId;
        }

        return null;
    }

    /// <summary>
    /// Orders silos using an optional user-specific CustomSiloOrder map, falling back cleanly
    /// to server default Silo.DisplayOrder, CreatedAtUtc, and Name.
    /// </summary>
    public static List<Silo> OrderSilos(IEnumerable<Silo> silos, IReadOnlyDictionary<string, int>? customSiloOrder)
    {
        if (silos == null) return [];

        if (customSiloOrder is { Count: > 0 })
        {
            return silos
                .OrderBy(s => customSiloOrder.ContainsKey(s.Id) ? 0 : 1)
                .ThenBy(s => customSiloOrder.TryGetValue(s.Id, out var customOrder) ? customOrder : s.DisplayOrder)
                .ThenBy(s => s.DisplayOrder)
                .ThenBy(s => s.CreatedAtUtc)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return silos
            .OrderBy(s => s.DisplayOrder)
            .ThenBy(s => s.CreatedAtUtc)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Orders all chat categories for either server-default mode or a user's personal custom order.
    /// Newly created categories inside an already-customized silo sort directly after that silo's
    /// sibling categories instead of falling to the bottom of the sidebar.
    /// </summary>
    public static List<ChatCategory> OrderCategoriesForUser(
        IReadOnlyList<ChatCategory> allCategories,
        Employee? user,
        bool useGlobalOrder,
        IReadOnlyList<Silo>? orderedSilos = null)
    {
        if (allCategories == null || allCategories.Count == 0) return [];

        if (useGlobalOrder || user is not { UsesCustomSidebarOrder: true } || user.CustomCategoryOrder == null)
        {
            return allCategories
                .OrderBy(c => string.Equals(c.Id, ArchiveCategoryId, StringComparison.Ordinal) ? ArchiveDisplayOrder : c.DisplayOrder)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToList();
        }

        var customOrder = user.CustomCategoryOrder;
        var siloRankMap = new Dictionary<string, int>(StringComparer.Ordinal);
        if (orderedSilos != null)
        {
            for (int i = 0; i < orderedSilos.Count; i++)
            {
                siloRankMap[orderedSilos[i].Id] = i;
            }
        }

        // Track the last explicit custom order position per silo so newly created categories
        // inside an already-ordered silo stay grouped with their silo.
        var maxCustomOrderBySilo = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var cat in allCategories)
        {
            if (!customOrder.TryGetValue(cat.Id, out var ord)) continue;
            var catSiloId = ResolveCategorySiloId(cat, orderedSilos);
            if (string.IsNullOrWhiteSpace(catSiloId)) continue;
            if (!maxCustomOrderBySilo.TryGetValue(catSiloId, out var existingMax) || ord > existingMax)
            {
                maxCustomOrderBySilo[catSiloId] = ord;
            }
        }

        return allCategories
            .OrderBy(cat => ComputePersonalSortKey(cat, customOrder, maxCustomOrderBySilo, siloRankMap, orderedSilos))
            .ThenBy(cat => cat.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static (int Bucket, int Primary, int Secondary, int Tertiary) ComputePersonalSortKey(
        ChatCategory cat,
        IReadOnlyDictionary<string, int> customOrder,
        IReadOnlyDictionary<string, int> maxCustomOrderBySilo,
        IReadOnlyDictionary<string, int> siloRankMap,
        IReadOnlyList<Silo>? orderedSilos)
    {
        if (string.Equals(cat.Id, ArchiveCategoryId, StringComparison.Ordinal))
        {
            return (3, ArchiveDisplayOrder, 0, 0);
        }

        if (customOrder.TryGetValue(cat.Id, out var explicitOrder))
        {
            return (0, explicitOrder, 0, 0);
        }

        var catSiloId = ResolveCategorySiloId(cat, orderedSilos);
        if (!string.IsNullOrWhiteSpace(catSiloId))
        {
            if (maxCustomOrderBySilo.TryGetValue(catSiloId, out var maxSiblingOrder))
            {
                return (0, maxSiblingOrder, 1, cat.DisplayOrder);
            }

            var siloRank = siloRankMap.TryGetValue(catSiloId, out var rank) ? rank : int.MaxValue;
            return (1, siloRank, cat.DisplayOrder, 0);
        }

        return (2, cat.DisplayOrder, 0, 0);
    }

    /// <summary>
    /// Derives the top-level section list (Silos + Group Chats + Direct Messages + optional Business sections)
    /// ordered according to the current category ordering (with silo order tie-breaking).
    /// </summary>
    public static List<SidebarSectionItem> BuildSectionList(
        IReadOnlyList<Silo> orderedSilos,
        IReadOnlyList<ChatCategory> orderedCategories,
        bool includeProjects,
        bool includeTeams)
    {
        var categoryPositions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < orderedCategories.Count; i++)
        {
            var cat = orderedCategories[i];
            if (!string.Equals(cat.Id, ArchiveCategoryId, StringComparison.Ordinal))
            {
                categoryPositions[cat.Id] = i;
            }
        }

        var candidates = new List<(SidebarSectionItem Item, int Position, int TieBreak)>();
        int tieBreak = 0;

        foreach (var silo in orderedSilos)
        {
            int minPos = int.MaxValue;
            foreach (var cat in orderedCategories)
            {
                if (DoesCategoryBelongToSilo(cat, silo.Id, silo.DefaultCategoryId) &&
                    categoryPositions.TryGetValue(cat.Id, out var pos) &&
                    pos < minPos)
                {
                    minPos = pos;
                }
            }

            candidates.Add((
                new SidebarSectionItem(GetSiloSectionKey(silo.Id), SidebarSectionKind.Silo, silo.Id, null),
                minPos,
                tieBreak++));
        }

        var globalCategoryIds = new List<string>();
        if (includeProjects) globalCategoryIds.Add(ProjectsCategoryId);
        if (includeTeams) globalCategoryIds.Add(TeamsCategoryId);
        globalCategoryIds.Add(GroupsCategoryId);
        globalCategoryIds.Add(DirectCategoryId);

        foreach (var catId in globalCategoryIds)
        {
            int pos = categoryPositions.TryGetValue(catId, out var idx) ? idx : int.MaxValue;
            candidates.Add((
                new SidebarSectionItem(catId, SidebarSectionKind.GlobalCategory, null, catId),
                pos,
                tieBreak++));
        }

        return candidates
            .OrderBy(c => c.Position)
            .ThenBy(c => c.TieBreak)
            .Select(c => c.Item)
            .ToList();
    }

    /// <summary>
    /// Expands an ordered list of top-level sections into monotonic category DisplayOrder values
    /// (pinning sys_archive at 10000). Each silo's categories are grouped contiguously together
    /// in their preserved internal relative order.
    /// </summary>
    public static Dictionary<string, int> BuildCategoryOrdersFromSectionOrder(
        IReadOnlyList<ChatCategory> currentOrderedCategories,
        IReadOnlyList<SidebarSectionItem> reorderedSections,
        IReadOnlyList<Silo>? silos = null,
        bool includeUnreferencedCategories = true)
    {
        var siloDefaultCatMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (silos != null)
        {
            foreach (var s in silos)
            {
                siloDefaultCatMap[s.Id] = string.IsNullOrWhiteSpace(s.DefaultCategoryId)
                    ? SiloConstants.GetDefaultCategoryId(s.Id)
                    : s.DefaultCategoryId;
            }
        }

        var nonArchiveCategories = currentOrderedCategories
            .Where(c => !string.Equals(c.Id, ArchiveCategoryId, StringComparison.Ordinal))
            .ToList();

        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var orderedResult = new List<ChatCategory>(nonArchiveCategories.Count);

        foreach (var section in reorderedSections)
        {
            if (section.Kind == SidebarSectionKind.Silo && !string.IsNullOrWhiteSpace(section.SiloId))
            {
                var defaultCatId = siloDefaultCatMap.TryGetValue(section.SiloId, out var defId)
                    ? defId
                    : SiloConstants.GetDefaultCategoryId(section.SiloId);

                foreach (var cat in nonArchiveCategories)
                {
                    if (!emitted.Contains(cat.Id) && DoesCategoryBelongToSilo(cat, section.SiloId, defaultCatId))
                    {
                        orderedResult.Add(cat);
                        emitted.Add(cat.Id);
                    }
                }
            }
            else if (section.Kind == SidebarSectionKind.GlobalCategory && !string.IsNullOrWhiteSpace(section.CategoryId))
            {
                var match = nonArchiveCategories.FirstOrDefault(c =>
                    string.Equals(c.Id, section.CategoryId, StringComparison.Ordinal));
                if (match != null && emitted.Add(match.Id))
                {
                    orderedResult.Add(match);
                }
            }
        }

        if (includeUnreferencedCategories)
        {
            foreach (var cat in nonArchiveCategories)
            {
                if (emitted.Add(cat.Id))
                {
                    orderedResult.Add(cat);
                }
            }
        }

        var orders = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < orderedResult.Count; i++)
        {
            orders[orderedResult[i].Id] = i;
        }

        if (currentOrderedCategories.Any(c => string.Equals(c.Id, ArchiveCategoryId, StringComparison.Ordinal)))
        {
            orders[ArchiveCategoryId] = ArchiveDisplayOrder;
        }

        return orders;
    }

    /// <summary>
    /// Synchronizes global ChatCategory.DisplayOrder when an Admin reorders Silos in Admin Settings,
    /// swapping silo blocks cleanly into existing silo slots while preserving global bucket positions
    /// (Direct Messages, Group Chats, Projects, Teams) and internal category order within each silo.
    /// </summary>
    public static Dictionary<string, int> BuildCategoryOrdersForSiloReorder(
        IReadOnlyList<ChatCategory> currentOrderedCategories,
        IReadOnlyList<Silo> reorderedSilos)
    {
        if (currentOrderedCategories == null || currentOrderedCategories.Count == 0)
        {
            return new Dictionary<string, int>(StringComparer.Ordinal);
        }

        var includeProjects = currentOrderedCategories.Any(c => string.Equals(c.Id, ProjectsCategoryId, StringComparison.Ordinal));
        var includeTeams = currentOrderedCategories.Any(c => string.Equals(c.Id, TeamsCategoryId, StringComparison.Ordinal));

        var currentSections = BuildSectionList(reorderedSilos, currentOrderedCategories, includeProjects, includeTeams);

        var updatedSections = new List<SidebarSectionItem>(currentSections.Count);
        int siloCursor = 0;
        foreach (var section in currentSections)
        {
            if (section.Kind == SidebarSectionKind.Silo && siloCursor < reorderedSilos.Count)
            {
                var nextSilo = reorderedSilos[siloCursor++];
                updatedSections.Add(new SidebarSectionItem(
                    GetSiloSectionKey(nextSilo.Id),
                    SidebarSectionKind.Silo,
                    nextSilo.Id,
                    null));
            }
            else
            {
                updatedSections.Add(section);
            }
        }

        return BuildCategoryOrdersFromSectionOrder(
            currentOrderedCategories,
            updatedSections,
            reorderedSilos,
            includeUnreferencedCategories: true);
    }

    /// <summary>
    /// Maps a reordered subset of categories onto the sorted existing DisplayOrder slots of the original list
    /// (with strictly monotonic tie-breaking and sys_archive pinned at 10000) so reordering a single silo's
    /// categories never collides with or overwrites global system categories or other silos.
    /// </summary>
    public static Dictionary<string, int> BuildSlotPreservingCategoryOrders(
        IReadOnlyList<ChatCategory> originalOrder,
        IReadOnlyList<ChatCategory> reordered)
    {
        var orders = new Dictionary<string, int>(StringComparer.Ordinal);
        if (reordered.Count == 0)
        {
            return orders;
        }

        var nonArchiveSlots = originalOrder
            .Where(c => !string.Equals(c.Id, ArchiveCategoryId, StringComparison.Ordinal))
            .Select(c => c.DisplayOrder)
            .OrderBy(o => o)
            .ToList();

        int slotIndex = 0;
        int? previousAssigned = null;
        foreach (var cat in reordered)
        {
            if (string.Equals(cat.Id, ArchiveCategoryId, StringComparison.Ordinal))
            {
                orders[cat.Id] = ArchiveDisplayOrder;
                continue;
            }

            int candidate = slotIndex < nonArchiveSlots.Count ? nonArchiveSlots[slotIndex] : slotIndex;
            if (previousAssigned.HasValue && candidate <= previousAssigned.Value)
            {
                candidate = previousAssigned.Value + 1;
            }

            orders[cat.Id] = candidate;
            previousAssigned = candidate;
            slotIndex++;
        }

        return orders;
    }
}
