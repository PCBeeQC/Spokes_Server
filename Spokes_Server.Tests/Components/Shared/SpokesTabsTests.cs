using System;
using System.Linq;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Shared;
using Spokes_Server.Core.Services.Communication.Presence;
using Xunit;

namespace Spokes_Server.Tests.Components.Shared;

public class SpokesTabsTests : BunitContext
{
    private readonly UserCircuitContext _circuitContext = new();

    public SpokesTabsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddSingleton(_circuitContext);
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
    public async Task MobileDropdownEnabled_OnMobileViewport_RendersMenuSelectorAndSwitchesActivePanel()
    {
        _circuitContext.IsMobileViewport = true;
        int? changedIndex = null;

        var popoverProvider = Render<MudPopoverProvider>();
        var cut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.MobileDropdown, true)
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

        // Initial render reflects the first tab in the mobile dropdown button and renders panel 1
        var menuButton = cut.Find(".d-block.d-sm-none button");
        Assert.Contains("Active Meetings", menuButton.TextContent);
        Assert.Contains("Panel One Body", cut.Markup);

        // Open mobile dropdown and select the second tab
        await cut.InvokeAsync(() => menuButton.Click());
        var secondItem = popoverProvider.FindAll(".mud-menu-item")
            .First(el => el.TextContent.Contains("My Shared Links", StringComparison.Ordinal));
        await cut.InvokeAsync(() => secondItem.Click());

        Assert.Equal(1, changedIndex);
        Assert.Contains("My Shared Links", cut.Find(".d-block.d-sm-none button").TextContent);
        Assert.Contains("Panel Two Body", cut.Markup);
    }

    [Fact]
    public void MobileDropdownEnabled_OnDesktopViewport_SkipsDropdownAndAvoidsExtraRenderPass()
    {
        _circuitContext.IsMobileViewport = false;

        RenderFragment panels = builder =>
        {
            builder.OpenComponent<MudTabPanel>(0);
            builder.AddAttribute(1, "Text", "Active Meetings");
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(b => b.AddContent(3, "Panel One Body")));
            builder.CloseComponent();

            builder.OpenComponent<MudTabPanel>(4);
            builder.AddAttribute(5, "Text", "My Shared Links");
            builder.AddAttribute(6, "ChildContent", (RenderFragment)(b => b.AddContent(7, "Panel Two Body")));
            builder.CloseComponent();
        };

        var disabledCut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.MobileDropdown, false)
            .AddChildContent(panels));

        var desktopCut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.MobileDropdown, true)
            .AddChildContent(panels));

        Assert.Empty(desktopCut.FindAll(".d-block.d-sm-none"));
        Assert.Equal(disabledCut.RenderCount, desktopCut.RenderCount);
        Assert.Contains("Panel One Body", desktopCut.Markup);
    }

    [Fact]
    public async Task MobileDropdownEnabled_TogglingViewportToMobile_MountsDropdownReactively()
    {
        _circuitContext.IsMobileViewport = false;
        Render<MudPopoverProvider>();

        var cut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.MobileDropdown, true)
            .AddChildContent(builder =>
            {
                builder.OpenComponent<MudTabPanel>(0);
                builder.AddAttribute(1, "Text", "Tab One");
                builder.AddAttribute(2, "ChildContent", (RenderFragment)(b => b.AddContent(3, "Body One")));
                builder.CloseComponent();

                builder.OpenComponent<MudTabPanel>(4);
                builder.AddAttribute(5, "Text", "Tab Two");
                builder.AddAttribute(6, "ChildContent", (RenderFragment)(b => b.AddContent(7, "Body Two")));
                builder.CloseComponent();
            }));

        Assert.Empty(cut.FindAll(".d-block.d-sm-none"));

        await cut.InvokeAsync(() => _circuitContext.IsMobileViewport = true);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".d-block.d-sm-none button")));
    }

    [Fact]
    public void MobileDropdownDisabled_DoesNotRenderDropdownWrapper()
    {
        _circuitContext.IsMobileViewport = true;
        var cut = Render<SpokesTabs>(parameters => parameters
            .Add(p => p.MobileDropdown, false)
            .AddChildContent(builder =>
            {
                builder.OpenComponent<MudTabPanel>(0);
                builder.AddAttribute(1, "Text", "Tab A");
                builder.AddAttribute(2, "ChildContent", (RenderFragment)(b => b.AddContent(3, "Body A")));
                builder.CloseComponent();

                builder.OpenComponent<MudTabPanel>(4);
                builder.AddAttribute(5, "Text", "Tab B");
                builder.AddAttribute(6, "ChildContent", (RenderFragment)(b => b.AddContent(7, "Body B")));
                builder.CloseComponent();
            }));

        Assert.Empty(cut.FindAll(".d-block.d-sm-none"));
    }
}
