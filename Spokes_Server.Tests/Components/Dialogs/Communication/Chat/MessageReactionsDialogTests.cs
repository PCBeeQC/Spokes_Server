using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Dialogs.Communication.Chat;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.Dialogs.Communication.Chat;

public class MessageReactionsDialogTests : BunitContext
{
    public MessageReactionsDialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton(new Mock<ISpokesModuleRegistry>().Object);
        Services.AddScoped<EmployeeDisplayService>();
        var voiceState = new VoiceStateService();
        Services.AddSingleton(voiceState);
        Services.AddSingleton(new PresenceStateService(voiceState));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    private async Task<IRenderedComponent<MudDialogProvider>> OpenDialogAsync(DialogParameters<MessageReactionsDialog> parameters)
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        await provider.InvokeAsync(() => dialogService.ShowAsync<MessageReactionsDialog>("Reactions", parameters));
        return provider;
    }

    private static List<Employee> CreateSyntheticEmployees() =>
    [
        new Employee { Id = "u-1", FirstName = "Alex", LastName = "Tremblay" },
        new Employee { Id = "u-2", FirstName = "Sophie", LastName = "Martin" },
        new Employee { Id = "u-3", FirstName = "Jordan", LastName = "Patel" }
    ];

    [Fact]
    public async Task ReactionsMode_PreselectsInitialEmojiTab_AndSwitchesReactorsOnTabClick()
    {
        var message = new ChatMessage
        {
            Id = "msg-1",
            Reactions = ["👍:u-1", "😂:u-2", "😂:u-3"]
        };

        var parameters = new DialogParameters<MessageReactionsDialog>
        {
            { x => x.Message, message },
            { x => x.Employees, CreateSyntheticEmployees() },
            { x => x.InitialEmoji, "😂" }
        };

        var provider = await OpenDialogAsync(parameters);

        var tabs = provider.FindAll("button[role='tab']");
        Assert.Equal(2, tabs.Count);
        Assert.Equal("false", tabs[0].GetAttribute("aria-selected"));
        Assert.Equal("true", tabs[1].GetAttribute("aria-selected"));
        Assert.Equal("😂", tabs[1].GetAttribute("data-reaction-tab"));

        var panelText = provider.Find("[role='tabpanel']").TextContent;
        Assert.Contains("Jordan Patel", panelText);
        Assert.Contains("Sophie Martin", panelText);
        Assert.DoesNotContain("Alex Tremblay", panelText);

        // Clicking the first tab switches to the 👍 reactors
        await provider.InvokeAsync(() => tabs[0].Click());

        tabs = provider.FindAll("button[role='tab']");
        Assert.Equal("true", tabs[0].GetAttribute("aria-selected"));
        Assert.Equal("false", tabs[1].GetAttribute("aria-selected"));

        panelText = provider.Find("[role='tabpanel']").TextContent;
        Assert.Contains("Alex Tremblay", panelText);
        Assert.DoesNotContain("Sophie Martin", panelText);
    }

    [Fact]
    public async Task ReactionsMode_WhenInitialEmojiMissingOrNull_DefaultsToFirstEmojiTab()
    {
        var message = new ChatMessage
        {
            Id = "msg-2",
            Reactions = ["🔥:u-1", "❤️:u-2"]
        };

        var parameters = new DialogParameters<MessageReactionsDialog>
        {
            { x => x.Message, message },
            { x => x.Employees, CreateSyntheticEmployees() },
            { x => x.InitialEmoji, "🎉" }
        };

        var provider = await OpenDialogAsync(parameters);

        var firstTab = provider.FindAll("button[role='tab']")[0];
        Assert.Equal("🔥", firstTab.GetAttribute("data-reaction-tab"));
        Assert.Equal("true", firstTab.GetAttribute("aria-selected"));
        Assert.Contains("Alex Tremblay", provider.Find("[role='tabpanel']").TextContent);
    }

    [Fact]
    public async Task ReactionsMode_WhenAnonymized_PreservesExactTabCountsAndHidesUserIdentities()
    {
        var message = new ChatMessage
        {
            Id = "msg-3",
            Reactions = ["👍:u-1", "👍:u-undiscoverable", "🔥:u-2"]
        };

        var parameters = new DialogParameters<MessageReactionsDialog>
        {
            { x => x.Message, message },
            // Even if Employees is empty in a restricted channel, tab counts must still match Message.Reactions.
            { x => x.Employees, new List<Employee>() },
            { x => x.AnonymizeUsers, true },
            { x => x.InitialEmoji, "👍" }
        };

        var provider = await OpenDialogAsync(parameters);

        var tabs = provider.FindAll("button[role='tab']");
        Assert.Equal(2, tabs.Count);
        Assert.Contains("2", tabs[0].TextContent);
        Assert.Contains("1", tabs[1].TextContent);

        var panelText = provider.Find("[role='tabpanel']").TextContent;
        Assert.Contains("User identities are hidden in this channel.", panelText);
        Assert.DoesNotContain("Alex Tremblay", panelText);
    }

    [Fact]
    public async Task ReadReceiptsMode_RendersGroupedCardWithoutEmojiTabs_AndExcludesSender()
    {
        var message = new ChatMessage
        {
            Id = "msg-4",
            SenderId = "u-1"
        };

        var parameters = new DialogParameters<MessageReactionsDialog>
        {
            { x => x.Message, message },
            { x => x.Employees, CreateSyntheticEmployees() },
            { x => x.IsReadReceiptMode, true },
            { x => x.ReadReceiptUserIds, new List<string> { "u-1", "u-2", "u-3" } }
        };

        var provider = await OpenDialogAsync(parameters);

        Assert.Empty(provider.FindAll("button[role='tab']"));
        var text = provider.Markup;
        Assert.Contains("Sophie Martin", text);
        Assert.Contains("Jordan Patel", text);
        Assert.DoesNotContain("Alex Tremblay", text);
    }
}
