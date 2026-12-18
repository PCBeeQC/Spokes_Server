using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Shared;
using Xunit;

namespace Spokes_Server.Tests.Components.Shared;

public class SpokesNavLinkTests : BunitContext, IAsyncLifetime
{
    public SpokesNavLinkTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddMudServices();
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await base.DisposeAsync();

    [Theory]
    [InlineData(1, "1")]
    [InlineData(42, "42")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    [InlineData(250, "99+")]
    public void Render_PositiveBadgeCount_RendersExpandedAndUnclippedMiniBadgeWith99Cap(int count, string expectedText)
    {
        var cut = Render<SpokesNavLink>(p => p
            .Add(x => x.Href, "admin/moderation")
            .Add(x => x.Match, NavLinkMatch.Prefix)
            .Add(x => x.Icon, Icons.Material.Filled.Hub)
            .Add(x => x.Title, "Silo Admin")
            .Add(x => x.BadgeCount, count));

        var link = cut.Find("a.mud-nav-link");
        Assert.Equal("admin/moderation", link.GetAttribute("href"));

        var navText = cut.Find(".mud-nav-link-text");
        var expandedBadge = navText.QuerySelector(".notification-badge");
        Assert.NotNull(expandedBadge);
        Assert.Equal(expectedText, expandedBadge!.TextContent.Trim());

        var allBadges = cut.FindAll(".notification-badge");
        Assert.Equal(2, allBadges.Count);

        var miniBadge = allBadges.Single(b => !navText.Contains(b));
        Assert.Equal(expectedText, miniBadge.TextContent.Trim());
        Assert.Equal("true", miniBadge.GetAttribute("aria-hidden"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void Render_NonPositiveBadgeCount_OmitsBadges(int count)
    {
        var cut = Render<SpokesNavLink>(p => p
            .Add(x => x.Href, "chat")
            .Add(x => x.Icon, Icons.Material.Filled.Chat)
            .Add(x => x.Title, "Chat")
            .Add(x => x.BadgeCount, count));

        Assert.Empty(cut.FindAll(".notification-badge"));
        Assert.Contains("Chat", cut.Find(".mud-nav-link-text").TextContent);
    }

    [Fact]
    public void Render_WithTrailingContent_PreservesTitleBadgeAndTrailingActions()
    {
        var cut = Render<SpokesNavLink>(p => p
            .Add(x => x.Href, "chat")
            .Add(x => x.Icon, Icons.Material.Filled.Chat)
            .Add(x => x.Title, "Chat")
            .Add(x => x.BadgeCount, 3)
            .Add(x => x.TrailingContent, (RenderFragment)(builder =>
            {
                builder.OpenElement(0, "button");
                builder.AddAttribute(1, "data-trailing-action", "favorite");
                builder.AddContent(2, "Pin");
                builder.CloseElement();
            })));

        var navText = cut.Find(".mud-nav-link-text");
        Assert.Contains("Chat", navText.TextContent);
        Assert.Equal("3", navText.QuerySelector(".notification-badge")?.TextContent.Trim());
        Assert.NotNull(navText.QuerySelector("button[data-trailing-action='favorite']"));
    }

    [Fact]
    public void NotificationBadge_ForwardsUnmatchedAttributesAndPreservesDefaultCap()
    {
        var cut = Render<NotificationBadge>(p => p
            .Add(x => x.Count, 15)
            .AddUnmatched("aria-hidden", "true")
            .AddUnmatched("data-badge-slot", "mini"));

        var badge = cut.Find("span.notification-badge");
        Assert.Equal("9+", badge.TextContent.Trim());
        Assert.Equal("true", badge.GetAttribute("aria-hidden"));
        Assert.Equal("mini", badge.GetAttribute("data-badge-slot"));
    }
}
