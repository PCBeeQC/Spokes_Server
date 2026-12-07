using Spokes_Server.Core.Constants;

namespace Spokes_Server.Tests.Core.Constants;

public class DefaultPermissionGroupsTests
{
    [Fact]
    public void GetFriendDefaults_ContainsAlbumsViewInAllRoles()
    {
        var groups = DefaultPermissionGroups.GetFriendDefaults();
        Assert.NotEmpty(groups);

        var member = groups.FirstOrDefault(g => g.Id == "friend_member");
        var admin = groups.FirstOrDefault(g => g.Id == "friend_admin");

        Assert.NotNull(member);
        Assert.NotNull(admin);

        Assert.Contains(AppPermissions.Albums.View, member.Permissions);
        Assert.Contains(AppPermissions.Albums.View, admin.Permissions);
    }

    [Fact]
    public void GetFriendDefaults_ReturnsMemberAndAdminGroups()
    {
        var groups = DefaultPermissionGroups.GetFriendDefaults();

        Assert.Equal(2, groups.Count);

        var member = groups.FirstOrDefault(g => g.Id == "friend_member");
        var admin = groups.FirstOrDefault(g => g.Id == "friend_admin");

        Assert.NotNull(member);
        Assert.Equal("Member", member.Name);
        Assert.Equal(7, member.Permissions.Count);
        Assert.Contains(AppPermissions.Chat.Use, member.Permissions);
        Assert.Contains(AppPermissions.Chat.ViewInviteLinks, member.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateInviteLinks, member.Permissions);
        Assert.Contains(AppPermissions.Calendar.View, member.Permissions);
        Assert.Contains(AppPermissions.Albums.View, member.Permissions);
        Assert.Contains(AppPermissions.Meetings.View, member.Permissions);
        Assert.Contains(AppPermissions.Meetings.Create, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Meetings.Manage, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Chat.Moderator, member.Permissions);
        Assert.DoesNotContain(AppPermissions.Chat.CreateChannels, member.Permissions);

        Assert.NotNull(admin);
        Assert.Equal("Administrator", admin.Name);
        Assert.Equal(12, admin.Permissions.Count);
        Assert.Contains(AppPermissions.Chat.Use, admin.Permissions);
        Assert.Contains(AppPermissions.Calendar.View, admin.Permissions);
        Assert.Contains(AppPermissions.Albums.View, admin.Permissions);
        Assert.Contains(AppPermissions.Meetings.View, admin.Permissions);
        Assert.Contains(AppPermissions.Meetings.Create, admin.Permissions);
        Assert.Contains(AppPermissions.Meetings.Manage, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateChannels, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.ViewArchive, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.EditAllPublicChannels, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.Moderator, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.ViewInviteLinks, admin.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateInviteLinks, admin.Permissions);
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
}
