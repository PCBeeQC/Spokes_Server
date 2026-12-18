using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Dialogs.Communication.Chat;
using Spokes_Server.Components.Pages.Chat;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Tests.TestHelpers;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Chat;

public class ChannelInfoPanelTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly Employee _alex;
    private readonly Employee _sophie;

    public ChannelInfoPanelTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_ChannelInfoPanelTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddAuthorization().SetAuthorized("alex@acme.test");
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddMemoryCache();
        Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        Services.AddHttpContextAccessor();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataPath"] = _testDataDir,
            ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
        }).Build();

        Services.AddSingleton<IConfiguration>(config);
        Services.AddSpokesConfiguration(config);
        Services.AddSpokesDatabase();
        Services.AddSpokesCoreServices();
        Services.AddTestSessionService(asSingleton: true);
        Services.AddTestUserService();

        _db = Services.GetRequiredService<Database>();

        _alex = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            Email = "alex@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _sophie = new Employee
        {
            Id = "emp-sophie",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(_alex);
        _db.Employees.Save(_sophie);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { if (Directory.Exists(_testDataDir)) Directory.Delete(_testDataDir, recursive: true); } catch { }
        }
        base.Dispose(disposing);
    }

    [Fact]
    public async Task CloseButton_InvokesOnCloseCallback()
    {
        var channel = new ChatChannel
        {
            Id = "chan-general",
            Name = "General",
            ChannelType = ChatChannelType.General
        };
        _db.ChatChannels.Save(channel);

        bool closed = false;
        Render<MudPopoverProvider>();
        var cut = Render<ChannelInfoPanel>(p => p
            .Add(c => c.Channel, channel)
            .Add(c => c.DisplayName, "General")
            .Add(c => c.Employees, [_alex, _sophie])
            .Add(c => c.CurrentUserId, _alex.Id)
            .Add(c => c.OnClose, EventCallback.Factory.Create(this, () => closed = true)));

        var closeBtn = cut.Find("button[aria-label='Close']");
        await cut.InvokeAsync(() => closeBtn.Click());

        Assert.True(closed);
    }

    [Fact]
    public async Task ChannelInfoDialog_CloseButton_DismissesDialog()
    {
        var channel = new ChatChannel
        {
            Id = "chan-general",
            Name = "General",
            ChannelType = ChatChannelType.General
        };
        _db.ChatChannels.Save(channel);

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var parameters = new DialogParameters<ChannelInfoDialog>
        {
            { x => x.Channel, channel },
            { x => x.DisplayName, "General" },
            { x => x.Employees, [_alex, _sophie] },
            { x => x.CurrentUserId, _alex.Id }
        };
        var options = new DialogOptions
        {
            FullScreen = true,
            CloseButton = false,
            NoHeader = true,
            CloseOnEscapeKey = true
        };

        IDialogReference? dialogRef = null;
        await dialogProvider.InvokeAsync(async () =>
        {
            dialogRef = await dialogService.ShowAsync<ChannelInfoDialog>("", parameters, options);
        });

        Assert.NotEmpty(dialogProvider.FindAll(".mud-dialog"));

        var closeBtn = dialogProvider.Find("button[aria-label='Close']");
        await dialogProvider.InvokeAsync(() => closeBtn.Click());

        var result = await dialogRef!.Result;
        Assert.NotNull(result);
        Assert.Empty(dialogProvider.FindAll(".mud-dialog"));
    }

    [Fact]
    public async Task AccessTypeSelect_WhenMakePublicIsCancelled_RevertsToRestrictedAndAllowsRetry()
    {
        _alex.IsAdmin = true;
        _db.Employees.Save(_alex);

        var channel = new ChatChannel
        {
            Id = "chan-restricted",
            Name = "Project Alpha",
            ChannelType = ChatChannelType.General,
            CreatedById = _alex.Id,
            ParticipantIds = [_alex.Id, _sophie.Id]
        };
        _db.ChatChannels.Save(channel);

        var popoverProvider = Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var cut = Render<ChannelInfoPanel>(p => p
            .Add(c => c.Channel, channel)
            .Add(c => c.DisplayName, "Project Alpha")
            .Add(c => c.Employees, [_alex, _sophie])
            .Add(c => c.CurrentUserId, _alex.Id));

        // Open the Settings tab where Access Control lives
        var settingsTab = cut.FindAll(".mud-tab")
            .Single(t => t.TextContent.Contains("Settings", StringComparison.Ordinal));
        await cut.InvokeAsync(() => settingsTab.Click());

        async Task AttemptSwitchToPublicAndCancelAsync()
        {
            var accessSelect = cut.FindComponents<MudSelect<string>>()
                .Single(s => s.Instance.Label == "Access Type");
            await accessSelect.Find("div.mud-input-control").MouseDownAsync();

            var publicOption = popoverProvider.FindAll("div.mud-list-item")
                .Single(el => el.TextContent.Contains("Public (Everyone)", StringComparison.Ordinal));
            var clickTask = publicOption.ClickAsync();

            dialogProvider.WaitForAssertion(() =>
                Assert.Contains("Make Channel Public", dialogProvider.Markup, StringComparison.Ordinal));

            var cancelBtn = dialogProvider.FindAll("button")
                .Single(b => b.TextContent.Contains("Cancel", StringComparison.Ordinal));
            await dialogProvider.InvokeAsync(() => cancelBtn.Click());
            await clickTask;
        }

        await AttemptSwitchToPublicAndCancelAsync();

        Assert.Equal(2, channel.ParticipantIds.Count);
        var revertedSelect = cut.FindComponents<MudSelect<string>>()
            .Single(s => s.Instance.Label == "Access Type");
        Assert.Contains("Restricted", revertedSelect.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Public (Everyone)", revertedSelect.Markup, StringComparison.Ordinal);

        // Retrying Public must open the confirmation dialog again (proving internal state reverted)
        await AttemptSwitchToPublicAndCancelAsync();

        Assert.Equal(2, channel.ParticipantIds.Count);
        var retriedSelect = cut.FindComponents<MudSelect<string>>()
            .Single(s => s.Instance.Label == "Access Type");
        Assert.Contains("Restricted", retriedSelect.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Public (Everyone)", retriedSelect.Markup, StringComparison.Ordinal);
    }
}
