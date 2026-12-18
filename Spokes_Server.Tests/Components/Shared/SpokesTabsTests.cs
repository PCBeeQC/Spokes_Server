using System;
using System.Linq;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Shared;
using Xunit;

namespace Spokes_Server.Tests.Components.Shared;

public class SpokesTabsTests : BunitContext
{
    public SpokesTabsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    [Fact]
    public async Task PanelWrappingMode_ClickingSecondTab_SwitchesRenderedPanelAndRaisesCallback()
    {
        int? changedIndex = null;

        var cut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.ActivePanelIndex, 0)
            .Add(p => p.ActivePanelIndexChanged, EventCallback.Factory.Create<int>(this, idx => changedIndex = idx))
            .AddChildContent(builder =>
            {
                builder.OpenComponent<MudTabPanel>(0);
                builder.AddAttribute(1, "Text", "Active Meetings");
                builder.AddAttribute(2, "ChildContent", (RenderFragment)(b => b.AddContent(3, "Panel One Body")));
                builder.CloseComponent();

                builder.OpenComponent<MudTabPanel>(4);
                builder.AddAttribute(5, "Text", "My Shared Links");
                builder.AddAttribute(6, "ChildContent", (RenderFragment)(b => b.AddContent(7, "Panel Two Body")));
                builder.CloseComponent();
            }));

        Assert.Contains("Panel One Body", cut.Markup);
        Assert.DoesNotContain("Panel Two Body", cut.Markup);

        var secondTab = cut.FindAll(".mud-tab")
            .First(el => el.TextContent.Contains("My Shared Links", StringComparison.Ordinal));
        await cut.InvokeAsync(() => secondTab.Click());

        Assert.Equal(1, changedIndex);
        Assert.Contains("Panel Two Body", cut.Markup);
        Assert.DoesNotContain("Panel One Body", cut.Markup);
    }

    [Fact]
    public async Task HeaderOnlyMode_HidesPanelContainerWhileStillNotifyingTabSelection()
    {
        int selectedIndex = 0;

        var cut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.HeaderOnly, true)
            .Add(p => p.ActivePanelIndex, selectedIndex)
            .Add(p => p.ActivePanelIndexChanged, EventCallback.Factory.Create<int>(this, idx => selectedIndex = idx))
            .AddChildContent(builder =>
            {
                builder.OpenComponent<MudTabPanel>(0);
                builder.AddAttribute(1, "Text", "All");
                builder.CloseComponent();

                builder.OpenComponent<MudTabPanel>(2);
                builder.AddAttribute(3, "Text", "My Albums");
                builder.CloseComponent();

                builder.OpenComponent<MudTabPanel>(4);
                builder.AddAttribute(5, "Text", "Shared");
                builder.CloseComponent();
            }));

        var panelsHost = cut.Find(".mud-tabs-panels");
        Assert.Contains("d-none", panelsHost.ClassName);

        var sharedTab = cut.FindAll(".mud-tab")
            .First(el => el.TextContent.Contains("Shared", StringComparison.Ordinal));
        await cut.InvokeAsync(() => sharedTab.Click());

        Assert.Equal(2, selectedIndex);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(5, "5")]
    [InlineData(99, "99")]
    [InlineData(120, "99+")]
    public void SpokesTabLabel_FormatsAndTogglesInlineBadgeFromCount(int count, string? expectedBadge)
    {
        var cut = Render<SpokesTabLabel>(parameters => parameters
            .Add(p => p.Text, "Inbox")
            .Add(p => p.Icon, Icons.Material.Filled.Inbox)
            .Add(p => p.BadgeCount, count)
            .Add(p => p.BadgeColor, Color.Error));

        Assert.Contains("Inbox", cut.Markup);
        var badges = cut.FindAll(".spokes-tab-inline-badge");
        if (expectedBadge == null)
        {
            Assert.Empty(badges);
        }
        else
        {
            var badge = Assert.Single(badges);
            Assert.Equal(expectedBadge, badge.TextContent.Trim());
        }
    }

    [Fact]
    public async Task SpokesTabs_TabContentWithPropertyBoundBadge_ClearsImmediatelyOnSingleRerender()
    {
        var cut = Render<DynamicBadgeTabsHost>();

        var badge = Assert.Single(cut.FindAll(".spokes-tab-inline-badge"));
        Assert.Equal("1", badge.TextContent.Trim());

        await cut.InvokeAsync(() => cut.Find("button#clear-badge").Click());
        Assert.Empty(cut.FindAll(".spokes-tab-inline-badge"));

        await cut.InvokeAsync(() => cut.Find("button#raise-badge").Click());
        badge = Assert.Single(cut.FindAll(".spokes-tab-inline-badge"));
        Assert.Equal("2", badge.TextContent.Trim());
    }

    private sealed class DynamicBadgeTabsHost : ComponentBase
    {
        private int _badgeCount = 1;

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<SpokesTabs>(0);
            builder.AddAttribute(1, nameof(SpokesTabs.HeaderOnly), true);
            builder.AddAttribute(2, nameof(SpokesTabs.ChildContent), (RenderFragment)(b2 =>
            {
                b2.OpenComponent<MudTabPanel>(3);
                b2.AddAttribute(4, nameof(MudTabPanel.TabContent), (RenderFragment)(b3 =>
                {
                    b3.OpenComponent<SpokesTabLabel>(5);
                    b3.AddAttribute(6, nameof(SpokesTabLabel.Text), "Inbox");
                    b3.AddAttribute(7, nameof(SpokesTabLabel.BadgeCount), _badgeCount);
                    b3.CloseComponent();
                }));
                b2.CloseComponent();
            }));
            builder.CloseComponent();

            builder.OpenElement(8, "button");
            builder.AddAttribute(9, "id", "clear-badge");
            builder.AddAttribute(10, "onclick", EventCallback.Factory.Create(this, () => _badgeCount = 0));
            builder.CloseElement();

            builder.OpenElement(11, "button");
            builder.AddAttribute(12, "id", "raise-badge");
            builder.AddAttribute(13, "onclick", EventCallback.Factory.Create(this, () => _badgeCount = 2));
            builder.CloseElement();
        }
    }
}
