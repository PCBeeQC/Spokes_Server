using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Tests.Core.Constants;

public class DefaultPermissionGroupsTests
{
    [Fact]
    public void GetFriendDefaults_ReturnsMemberAndAdminGroups()
    {
        var groups = DefaultPermissionGroups.GetFriendDefaults();

        Assert.Equal(2, groups.Count);

        var member = groups.FirstOrDefault(g => g.Id == "friend_member");
        var admin = groups.FirstOrDefault(g => g.Id == "friend_admin");

        Assert.NotNull(member);
        Assert.Equal("Member", member.Name);
        Assert.Equal(8, member.Permissions.Count);
        Assert.Contains(AppPermissions.Chat.Use, member.Permissions);
        Assert.Contains(AppPermissions.Chat.ViewInviteLinks, member.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateInviteLinks, member.Permissions);
        Assert.Contains(AppPermissions.Calendar.View, member.Permissions);
        Assert.Contains(AppPermissions.Albums.View, member.Permissions);
        Assert.Contains(AppPermissions.Meetings.View, member.Permissions);
        Assert.Contains(AppPermissions.Meetings.Create, member.Permissions);
        Assert.Contains(AppPermissions.Silos.Request, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Silos.Create, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Silos.ManageAll, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Meetings.Manage, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Chat.Moderator, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Chat.CreateChannels, member.Permissions);

        Assert.NotNull(admin);
        Assert.Equal("Administrator", admin.Name);
        Assert.Equal(14, admin.Permissions.Count);
        Assert.Contains(AppPermissions.Chat.Use, admin.Permissions);
        Assert.Contains(AppPermissions.Calendar.View, admin.Permissions);
        Assert.Contains(AppPermissions.Albums.View, admin.Permissions);
        Assert.Contains(AppPermissions.Meetings.View, admin.Permissions);
        Assert.Contains(AppPermissions.Meetings.Create, admin.Permissions);
        Assert.Contains(AppPermissions.Meetings.Manage, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateChannels, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.ViewArchive, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.Moderator, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.ViewInviteLinks, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateInviteLinks, admin.Permissions);
        Assert.Contains(AppPermissions.Silos.Request, admin.Permissions);
        Assert.Contains(AppPermissions.Silos.Create, admin.Permissions);
        Assert.Contains(AppPermissions.Silos.ManageAll, admin.Permissions);
    }

    [Fact]
    public void GetFriendDefaults_ReturnsNewInstancesEachTime()
    {
        var friend1 = DefaultPermissionGroups.GetFriendDefaults();
        var friend2 = DefaultPermissionGroups.GetFriendDefaults();

        Assert.NotSame(friend1, friend2);
        Assert.NotSame(friend1[0], friend2[0]);
        Assert.NotSame(friend1[0].Permissions, friend2[0].Permissions);
    }

    [Fact]
    public void NormalizePermissionGroups_DeduplicatesIdenticalDuplicateIds_AndPreservesDistinctCollisions()
    {
        var groups = new List<PermissionGroup>
        {
            new() { Id = "friend_member", Name = "Member", Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] },
            new() { Id = "friend_admin", Name = "Administrator", Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.Moderator] },
            // Exact duplicate legacy entry (same Id, name, permissions — different ordering)
            new() { Id = "friend_member", Name = "Member ", Permissions = [AppPermissions.Calendar.View, AppPermissions.Chat.Use] },
            // Distinct custom role colliding on the same Id
            new() { Id = "friend_member", Name = "Custom Member", Permissions = [AppPermissions.Chat.Use] },
            // Missing Id
            new() { Id = "", Name = "Guest", Permissions = [AppPermissions.Chat.Use] }
        };

        bool changed = DefaultPermissionGroups.NormalizePermissionGroups(groups);

        Assert.True(changed);
        Assert.Equal(4, groups.Count);
        Assert.Equal(4, groups.Select(g => g.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(groups, g => Assert.False(string.IsNullOrWhiteSpace(g.Id)));
        Assert.Contains(groups, g => g.Name == "Custom Member" && g.Id != "friend_member");
        Assert.Contains(groups, g => g.Name == "Guest");

        // Second normalization pass is a no-op
        Assert.False(DefaultPermissionGroups.NormalizePermissionGroups(groups));
    }
}
