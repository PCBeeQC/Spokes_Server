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
    }

    [Fact]
    public void GetAll_ContainsAllExpectedFamilyCategories_AndPermissionsAreNonEmpty()
    {
        var expectedCategories = new[]
        {
            "Admin",
            "Silos",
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
