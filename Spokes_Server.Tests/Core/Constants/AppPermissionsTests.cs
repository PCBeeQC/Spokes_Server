using Spokes_Server.Core.Constants;
using System.Linq;

namespace Spokes_Server.Tests.Core.Constants;

public class AppPermissionsTests
{
    [Fact]
    public void GetAll_ReturnsCompleteFamilyDictionary()
    {
        var permissions = AppPermissions.GetAll();

        Assert.NotNull(permissions);
        Assert.Contains("Admin", permissions.Keys);
        Assert.Contains("Chat", permissions.Keys);
        Assert.Contains("Calendar", permissions.Keys);
        Assert.Contains("Albums", permissions.Keys);
        Assert.Contains("Meetings", permissions.Keys);
        Assert.DoesNotContain("External Sharing", permissions.Keys);

        Assert.Contains(AppPermissions.Admin.ManageUsers, permissions["Admin"]);
        Assert.Contains(AppPermissions.Chat.Use, permissions["Chat"]);
        Assert.Contains(AppPermissions.Chat.ViewInviteLinks, permissions["Chat"]);
        Assert.Contains(AppPermissions.Chat.CreateInviteLinks, permissions["Chat"]);
        Assert.Contains(AppPermissions.Calendar.View, permissions["Calendar"]);
        Assert.Contains(AppPermissions.Albums.View, permissions["Albums"]);
        Assert.Contains(AppPermissions.Meetings.View, permissions["Meetings"]);
        Assert.Contains(AppPermissions.Meetings.Create, permissions["Meetings"]);
        Assert.Contains(AppPermissions.Meetings.Manage, permissions["Meetings"]);
        Assert.Equal("Allows viewing and interacting with albums.", AppPermissions.GetDescription(AppPermissions.Albums.View));
        Assert.Equal("Allows viewing Meetings in navigation, seeing and joining active meetings, and copying their guest invite links.", AppPermissions.GetDescription(AppPermissions.Meetings.View));
    }

    [Fact]
    public void GetAll_ContainsAllExpectedFamilyCategories_AndPermissionsAreNonEmpty()
    {
        var expectedCategories = new[]
        {
            "Admin",
            "Chat",
            "Albums",
            "Meetings",
            "Calendar"
        };

        var permissions = AppPermissions.GetAll();

        Assert.NotNull(permissions);
        Assert.Equal(expectedCategories.Length, permissions.Count);

        foreach (var category in expectedCategories)
        {
            Assert.True(permissions.ContainsKey(category), $"Missing category: {category}");
            Assert.NotEmpty(permissions[category]);
        }

        var allPermissions = permissions.Values.SelectMany(p => p).ToList();
        Assert.Equal(allPermissions.Distinct().Count(), allPermissions.Count);
        Assert.All(allPermissions, p => Assert.False(string.IsNullOrWhiteSpace(p)));
    }

    [Theory]
    [InlineData(AppPermissions.Admin.ManageUsers, "Full admin access to manage user access permissions, roles, and account activation.")]
    [InlineData(AppPermissions.Admin.ManageSettings, "Access to system-wide settings and configurations.")]
    [InlineData(AppPermissions.Chat.Use, "Allows using the team chat.")]
    [InlineData(AppPermissions.Chat.CreateChannels, "Allows creating new chat channels.")]
    [InlineData(AppPermissions.Chat.ViewArchive, "Allows viewing archived chat channels.")]
    [InlineData(AppPermissions.Chat.EditAllPublicChannels, "Allows editing all public channels, even if not the creator.")]
    [InlineData(AppPermissions.Chat.Moderator, "Allows moderating chat channels (e.g. deleting reported messages and managing voice channel invite links).")]
    [InlineData(AppPermissions.Chat.ViewInviteLinks, "Allows viewing and copying active guest invite links on accessible voice channels.")]
    [InlineData(AppPermissions.Chat.CreateInviteLinks, "Allows creating and revoking your own guest invite links on accessible voice channels.")]
    [InlineData(AppPermissions.Meetings.View, "Allows viewing Meetings in navigation, seeing and joining active meetings, and copying their guest invite links.")]
    [InlineData(AppPermissions.Meetings.Create, "Allows creating temporary standalone meetings and managing meetings you host.")]
    [InlineData(AppPermissions.Meetings.Manage, "Allows managing, locking, ending, and revoking links for any standalone meeting on the server.")]
    [InlineData(AppPermissions.Albums.View, "Allows viewing and interacting with albums.")]
    [InlineData(AppPermissions.Calendar.View, "Allows accessing the calendar.")]
    public void GetDescription_KnownPermissions_ReturnsExpectedDescription(string permission, string expectedDescription)
    {
        var description = AppPermissions.GetDescription(permission);
        Assert.Equal(expectedDescription, description);
    }

    [Theory]
    [InlineData("Unknown.Permission")]
    [InlineData("Admin.NonExistent")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("random_string")]
    public void GetDescription_UnknownPermission_ReturnsUnknownPermissionFallback(string? permission)
    {
        var description = AppPermissions.GetDescription(permission!);
        Assert.Equal("Unknown permission.", description);
    }

    [Fact]
    public void GetAll_AllPermissionsHaveMappedDescriptions()
    {
        var allPermissions = AppPermissions.GetAll().Values.SelectMany(p => p);

        Assert.All(allPermissions, permission =>
        {
            var description = AppPermissions.GetDescription(permission);
            Assert.NotEqual("Unknown permission.", description);
            Assert.False(string.IsNullOrWhiteSpace(description));
        });
    }
}
