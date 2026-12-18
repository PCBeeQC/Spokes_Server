using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Xunit;

namespace Spokes_Server.Tests.Core.Helpers;

public class SidebarOrderHelperTests
{
    private static Silo MakeSilo(string id, string name, int order) => new()
    {
        Id = id,
        Name = name,
        DisplayOrder = order,
        DefaultCategoryId = SiloConstants.GetDefaultCategoryId(id),
        CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(order)
    };

    private static ChatCategory MakeCat(string id, int order, string? siloId = null, bool isSystem = false, bool isSiloDefault = false) => new()
    {
        Id = id,
        Name = id,
        DisplayOrder = order,
        SiloId = siloId,
        IsSystem = isSystem,
        IsSiloDefault = isSiloDefault
    };

    [Fact]
    public void OrderSilos_AppliesPersonalCustomSiloOrderAndFallsBackToServerDefaultForNewSilos()
    {
        var sA = MakeSilo("default", "Family", 0);
        var sB = MakeSilo("silo-b", "Gaming", 1);
        var sC = MakeSilo("silo-c", "Work", 2);

        var ordered = SidebarOrderHelper.OrderSilos(
            [sA, sB, sC],
            new Dictionary<string, int> { ["silo-b"] = 0, ["default"] = 1 });

        Assert.Equal(["silo-b", "default", "silo-c"], ordered.Select(s => s.Id));
    }

    [Fact]
    public void BuildSectionList_And_BuildCategoryOrdersFromSectionOrder_ReGroupsInterleavedSiloCategoriesAndPlacesDms()
    {
        var sA = MakeSilo("default", "Family", 0);
        var sB = MakeSilo("silo-b", "Gaming", 1);

        // Simulate free-form interleaved categories where Family's custom category was moved below Direct Messages
        var interleaved = new List<ChatCategory>
        {
            MakeCat("sys_public", 0, "default", isSystem: true, isSiloDefault: true),
            MakeCat("sys_direct", 1, isSystem: true),
            MakeCat("cat-fam-photos", 2, "default"),
            MakeCat("silo_cat_silo-b", 3, "silo-b", isSystem: true, isSiloDefault: true),
            MakeCat("cat-gam-raids", 4, "silo-b"),
            MakeCat("sys_groups", 5, isSystem: true),
            MakeCat("sys_projects", 6, isSystem: true),
            MakeCat("sys_archive", 10000, isSystem: true)
        };

        var sections = SidebarOrderHelper.BuildSectionList([sA, sB], interleaved, includeProjects: false, includeTeams: false);
        Assert.Equal(
            [SidebarOrderHelper.GetSiloSectionKey("default"), "sys_direct", SidebarOrderHelper.GetSiloSectionKey("silo-b"), "sys_groups"],
            sections.Select(s => s.Key));

        // Reorder: Direct Messages -> Gaming -> Group Chats -> Family
        var reorderedSections = new List<SidebarSectionItem>
        {
            new("sys_direct", SidebarSectionKind.GlobalCategory, null, "sys_direct"),
            new(SidebarOrderHelper.GetSiloSectionKey("silo-b"), SidebarSectionKind.Silo, "silo-b", null),
            new("sys_groups", SidebarSectionKind.GlobalCategory, null, "sys_groups"),
            new(SidebarOrderHelper.GetSiloSectionKey("default"), SidebarSectionKind.Silo, "default", null)
        };

        var orders = SidebarOrderHelper.BuildCategoryOrdersFromSectionOrder(
            interleaved,
            reorderedSections,
            [sA, sB],
            includeUnreferencedCategories: true);

        var sortedIds = interleaved
            .OrderBy(c => orders[c.Id])
            .Select(c => c.Id)
            .ToList();

        // Family's two categories are cleanly re-grouped together in their original internal order,
        // hidden sys_projects is preserved before sys_archive, and sys_archive stays pinned at 10000.
        Assert.Equal(
            ["sys_direct", "silo_cat_silo-b", "cat-gam-raids", "sys_groups", "sys_public", "cat-fam-photos", "sys_projects", "sys_archive"],
            sortedIds);
        Assert.Equal(10000, orders["sys_archive"]);
    }

    [Fact]
    public void BuildCategoryOrdersForSiloReorder_SwapsSiloBlocksWithoutMovingGlobalBuckets()
    {
        var sA = MakeSilo("default", "Family", 0);
        var sB = MakeSilo("silo-b", "Gaming", 1);

        var current = new List<ChatCategory>
        {
            MakeCat("sys_direct", 0, isSystem: true),
            MakeCat("sys_public", 1, "default", isSystem: true, isSiloDefault: true),
            MakeCat("cat-fam-1", 2, "default"),
            MakeCat("sys_groups", 3, isSystem: true),
            MakeCat("silo_cat_silo-b", 4, "silo-b", isSystem: true, isSiloDefault: true),
            MakeCat("sys_archive", 10000, isSystem: true)
        };

        // Admin swaps Gaming above Family in Admin Settings -> Silos
        var orders = SidebarOrderHelper.BuildCategoryOrdersForSiloReorder(current, [sB, sA]);
        var sortedIds = current.OrderBy(c => orders[c.Id]).Select(c => c.Id).ToList();

        Assert.Equal(
            ["sys_direct", "silo_cat_silo-b", "sys_groups", "sys_public", "cat-fam-1", "sys_archive"],
            sortedIds);
    }

    [Fact]
    public void OrderCategoriesForUser_PlacesNewlyAddedCategoryInsideItsOwningSiloAndNewSiloBeforeArchive()
    {
        var sA = MakeSilo("default", "Family", 0);
        var sB = MakeSilo("silo-b", "Gaming", 1);
        var sC = MakeSilo("silo-c", "Book Club", 2);

        var user = new Employee
        {
            Id = "emp-1",
            UsesCustomSidebarOrder = true,
            CustomSiloOrder = new Dictionary<string, int> { ["silo-b"] = 0, ["default"] = 1 },
            CustomCategoryOrder = new Dictionary<string, int>
            {
                ["sys_direct"] = 0,
                ["silo_cat_silo-b"] = 1,
                ["sys_public"] = 2,
                ["sys_groups"] = 3,
                ["sys_archive"] = 10000
            }
        };

        var categories = new List<ChatCategory>
        {
            MakeCat("sys_public", -600, "default", isSystem: true, isSiloDefault: true),
            MakeCat("silo_cat_silo-b", -599, "silo-b", isSystem: true, isSiloDefault: true),
            MakeCat("cat-gaming-new", -598, "silo-b"), // newly added inside already-ordered Gaming silo
            MakeCat("silo_cat_silo-c", -597, "silo-c", isSystem: true, isSiloDefault: true), // newly joined silo
            MakeCat("sys_groups", -300, isSystem: true),
            MakeCat("sys_direct", -200, isSystem: true),
            MakeCat("sys_archive", 10000, isSystem: true)
        };

        var ordered = SidebarOrderHelper.OrderCategoriesForUser(categories, user, useGlobalOrder: false, [sB, sA, sC]);

        Assert.Equal(
            ["sys_direct", "silo_cat_silo-b", "cat-gaming-new", "sys_public", "sys_groups", "silo_cat_silo-c", "sys_archive"],
            ordered.Select(c => c.Id));
    }
}
