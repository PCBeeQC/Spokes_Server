using System.Threading.Tasks;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Spokes_Server.Components.Pages.Chat;
using Spokes_Server.Core.Models.Communication;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Chat;

public class ChatHeaderTests : BunitContext
{
    public ChatHeaderTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        ComponentFactories.AddStub<ChatSearchBar>();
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
    public async Task MobileSearch_RegistersBackStackEntry_AndHandleMobileSearchBackClosesSearch()
    {
        var channel = new ChatChannel { Id = "general", Name = "General" };

        var cut = Render<ChatHeader>(parameters => parameters
            .Add(p => p.Channel, channel)
            .Add(p => p.DisplayName, "General")
            .Add(p => p.IsMobile, true)
            .Add(p => p.CanSearchMessages, true));

        // Open mobile search
        var searchBtn = cut.Find("button[aria-label='Search messages']");
        await cut.InvokeAsync(() => searchBtn.Click());

        Assert.NotEmpty(cut.FindAll(".chat-header-mobile-search"));
        Assert.Contains(JSInterop.Invocations, inv =>
            inv.Identifier == "SpokesBridge.backStack.registerServerEntry" &&
            inv.Arguments.Count >= 1 &&
            Equals(inv.Arguments[0], "mobileChatSearch"));

        // Simulate Android Back pressing into HandleMobileSearchBack
        var handled = await cut.InvokeAsync(() => cut.Instance.HandleMobileSearchBack());
        Assert.True(handled);
        Assert.Empty(cut.FindAll(".chat-header-mobile-search"));
        Assert.Contains(JSInterop.Invocations, inv =>
            inv.Identifier == "SpokesBridge.backStack.remove" &&
            inv.Arguments.Count >= 1 &&
            Equals(inv.Arguments[0], "mobileChatSearch"));

        // Pressing Back again when mobile search is already closed returns false
        var handledAgain = await cut.InvokeAsync(() => cut.Instance.HandleMobileSearchBack());
        Assert.False(handledAgain);
    }
}
