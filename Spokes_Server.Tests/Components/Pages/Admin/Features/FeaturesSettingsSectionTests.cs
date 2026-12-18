using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Dialogs.Admin;
using Spokes_Server.Components.Pages.Admin.Features;
using Spokes_Server.Components.Shared;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Admin.Features;

public class FeaturesSettingsSectionTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly Employee _admin;

    public FeaturesSettingsSectionTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_FeaturesSettings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _testDataDir,
                ["DatabasePath"] = _testDataDir,
                ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
            })
            .Build();
        Services.AddSingleton<IConfiguration>(config);

        Services.AddSingleton<EncryptionService>();
        Services.AddSpokesDatabase();
        Services.AddSingleton<Spokes_Server.Core.Modules.ISpokesModuleRegistry>(new Spokes_Server.Core.Modules.SpokesModuleRegistry([]));
        Services.AddSingleton<Spokes_Server.Core.Security.IPermissionCatalogService, Spokes_Server.Core.Security.PermissionCatalogService>();
        Services.AddSingleton<AppLabelService>(_ => new AppLabelService());
        Services.AddSingleton(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new ExternalShareService(
                db.CoreContext,
                db.HrContext,
                [],
                sp.GetRequiredService<EncryptionService>(),
                NullLogger<ExternalShareService>.Instance);
        });

        _admin = new Employee
        {
            Id = "emp-admin",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            IsAdmin = true,
            Permissions = [AppPermissions.Admin.ManageSettings]
        };

        var authProviderMock = new Mock<AuthenticationStateProvider>();
        authProviderMock
            .Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, _admin.Id),
                new Claim("EmployeeId", _admin.Id),
                new Claim(ClaimTypes.Role, AppPermissions.Admin.RoleName)
            ], "TestAuth"))));
        Services.AddSingleton<AuthenticationStateProvider>(authProviderMock.Object);
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestUserService(Services);

        _db = Services.GetRequiredService<Database>();
        _db.Initialize();
        _db.Employees.Save(_admin);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch { }
            }
        }

        base.Dispose(disposing);
    }

    [Fact]
    public void Render_AutoExpandsEnabledFeaturesAndCollapsesDisabledFeatures()
    {
        var profile = new CompanyProfile();
        profile.Calendar.Enabled = true;
        profile.Meetings.Enabled = false;
        profile.ArrivalCheckIns.Enabled = false;

        var cut = Render<FeaturesSettingsSection>(p => p
            .Add(c => c.Profile, profile));

        var cards = cut.FindComponents<FeatureSettingsCard>();
        Assert.Equal(3, cards.Count);

        // Enabled cards start expanded; disabled cards start collapsed
        Assert.True(cards[0].FindComponent<MudCollapse>().Instance.Expanded);
        Assert.False(cards[1].FindComponent<MudCollapse>().Instance.Expanded);
        Assert.False(cards[2].FindComponent<MudCollapse>().Instance.Expanded);

        // Enabling Meetings auto-expands it and updates Profile.Meetings.Enabled
        cards[1].FindComponent<MudSwitch<bool>>().Find("input[type='checkbox']").Change(true);
        Assert.True(profile.Meetings.Enabled);
        Assert.True(cards[1].FindComponent<MudCollapse>().Instance.Expanded);

        // Enabling Home Safe auto-expands it and updates Profile.ArrivalCheckIns.Enabled
        cards[2].FindComponent<MudSwitch<bool>>().Find("input[type='checkbox']").Change(true);
        Assert.True(profile.ArrivalCheckIns.Enabled);
        Assert.True(cards[2].FindComponent<MudCollapse>().Instance.Expanded);

        // Disabling Calendar auto-collapses it and updates Profile.Calendar.Enabled
        cards[0].FindComponent<MudSwitch<bool>>().Find("input[type='checkbox']").Change(false);
        Assert.False(profile.Calendar.Enabled);
        Assert.False(cards[0].FindComponent<MudCollapse>().Instance.Expanded);

        // Promoted Albums section toggles & auto-expands independently
        profile.Albums.Enabled = false;
        var albumsCut = Render<AlbumsSettingsSection>(p => p.Add(c => c.Profile, profile));
        var albumsCard = Assert.Single(albumsCut.FindComponents<FeatureSettingsCard>());
        Assert.False(albumsCard.FindComponent<MudCollapse>().Instance.Expanded);
        albumsCard.FindComponent<MudSwitch<bool>>().Find("input[type='checkbox']").Change(true);
        Assert.True(profile.Albums.Enabled);
        Assert.True(albumsCard.FindComponent<MudCollapse>().Instance.Expanded);
    }

    [Fact]
    public async Task LinkLifetimePicker_HidesNumericFieldOnNever_AndRestoresOnTimedUnits()
    {
        var duration = new LinkLifetimeDuration { Value = 7, Unit = LinkLifetimeUnit.Days };
        var cut = Render<Spokes_Server.Components.Shared.ExternalShare.LinkLifetimePicker>(p => p
            .Add(c => c.Duration, duration)
            .Add(c => c.AllowNever, true));

        // Timed unit renders the numeric field
        Assert.Single(cut.FindComponents<MudNumericField<int>>());

        // Switching to Never hides the numeric field
        var select = cut.FindComponent<MudSelect<LinkLifetimeUnit>>();
        await cut.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(LinkLifetimeUnit.Never));
        Assert.Equal(LinkLifetimeUnit.Never, duration.Unit);
        Assert.Empty(cut.FindComponents<MudNumericField<int>>());

        // Switching to Years restores the numeric field and clamps value to MaxYears
        duration.Value = 500;
        await cut.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(LinkLifetimeUnit.Years));
        Assert.Equal(LinkLifetimeUnit.Years, duration.Unit);
        Assert.Equal(LinkLifetimeDuration.MaxYears, duration.Value);
        Assert.Single(cut.FindComponents<MudNumericField<int>>());
    }

    [Fact]
    public void LegacyCompanyProfileJson_WithoutFeatureFlags_DefaultsCoreFeaturesEnabledAndMeetingsDisabled_AndMigratesLegacyHours()
    {
        var legacy = JsonSerializer.Deserialize<CompanyProfile>("""{"Id":"GlobalProfile","Edition":"Family"}""")!;

        Assert.True(legacy.IsCalendarEnabled);
        Assert.True(legacy.IsAlbumsEnabled);
        Assert.False(legacy.IsMeetingsEnabled);
        Assert.True(legacy.IsExternalSharingEnabled);
        Assert.True(legacy.IsVoiceChannelGuestInvitesEnabled);
        Assert.True(legacy.ExternalShare.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeMeeting));
        Assert.Equal(7, legacy.ExternalShare.MaxLinkLifetime.Value);
        Assert.Equal(LinkLifetimeUnit.Days, legacy.ExternalShare.MaxLinkLifetime.Unit);

        var legacyHours = JsonSerializer.Deserialize<ExternalShareConfig>(
            """{"Enabled":true,"MaxLinkLifetimeHours":48}""")!;
        Assert.Equal(2, legacyHours.MaxLinkLifetime.Value);
        Assert.Equal(LinkLifetimeUnit.Days, legacyHours.MaxLinkLifetime.Unit);

        // Re-serializing must write canonical MaxLinkLifetime and never dual-write legacy MaxLinkLifetimeHours
        var reserialized = JsonSerializer.Serialize(legacyHours);
        Assert.Contains("MaxLinkLifetime", reserialized);
        Assert.DoesNotContain("MaxLinkLifetimeHours", reserialized);
    }

    [Fact]
    public void ExternalShareConfig_WhenDeserializedWithNullOrMixedCaseResourceTypes_RemainsSafeToToggle()
    {
        var profile = new CompanyProfile
        {
            ExternalShare = JsonSerializer.Deserialize<ExternalShareConfig>(
                """{"Enabled":true,"EnabledResourceTypes":null}""")!
        };
        profile.Meetings.Enabled = true;

        Assert.NotNull(profile.ExternalShare.EnabledResourceTypes);
        Assert.False(profile.ExternalShare.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeMeeting));

        var cut = Render<ExternalSharingSettingsSection>(p => p
            .Add(c => c.Profile, profile)
            .Add(c => c.CurrentUser, _admin));

        var externalCard = Assert.Single(cut.FindComponents<FeatureSettingsCard>());
        var switches = externalCard.FindComponents<MudSwitch<bool>>();
        // switches[0] is the card master switch; switches[1] is "Allow Guest Meeting Links"
        switches[1].Find("input[type='checkbox']").Change(true);
        Assert.True(profile.ExternalShare.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeMeeting));

        // Disabling External Sharing auto-collapses the promoted card
        switches[0].Find("input[type='checkbox']").Change(false);
        Assert.False(profile.ExternalShare.Enabled);
        Assert.False(externalCard.FindComponent<MudCollapse>().Instance.Expanded);

        var mixedCase = JsonSerializer.Deserialize<ExternalShareConfig>(
            """{"Enabled":true,"EnabledResourceTypes":{"MEETING":true,"meeting":false}}""")!;
        Assert.False(mixedCase.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeMeeting));
    }

    [Fact]
    public async Task PermissionGroupDialog_WhenFeaturesDisabled_DisablesCheckboxesAndPreservesSavedPermissions()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Edition = "Family";
        profile.Calendar.Enabled = false;
        profile.Albums.Enabled = false;
        profile.Meetings.Enabled = false;
        profile.ExternalShare.Enabled = false;
        profile.Integrations.Enabled = false;
        _db.CompanyProfile.Save(profile);

        var group = new PermissionGroup
        {
            Id = "grp-family",
            Name = "Family Member",
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View, AppPermissions.Albums.View, AppPermissions.Meetings.View, AppPermissions.Meetings.Create, AppPermissions.Chat.CreateInviteLinks, AppPermissions.Chat.ManageWebhooks]
        };

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var parameters = new DialogParameters<PermissionGroupDialog> { { x => x.Group, group } };
        await dialogProvider.InvokeAsync(() => dialogService.ShowAsync<PermissionGroupDialog>("Edit Group", parameters));

        Assert.Contains("Disabled in Features", dialogProvider.Markup);

        var checkboxes = dialogProvider.FindComponents<MudCheckBox<bool>>();
        var disabledCheckboxes = checkboxes.Where(cb => cb.Instance.Disabled).ToList();

        // Calendar.View ("View"), Albums.View ("View"), Meetings.View ("View"), Meetings.Create ("Create"),
        // Meetings.Manage ("Manage"), Chat.ViewInviteLinks ("ViewInviteLinks"), Chat.CreateInviteLinks ("CreateInviteLinks"),
        // Chat.ManageWebhooks ("ManageWebhooks")
        Assert.Equal(8, disabledCheckboxes.Count);
        Assert.Equal(3, disabledCheckboxes.Count(cb => cb.Instance.Label == "View" && cb.Find("input[type='checkbox']").HasAttribute("checked")));
        Assert.Contains(disabledCheckboxes, cb => cb.Instance.Label == "Create" && cb.Find("input[type='checkbox']").HasAttribute("checked"));
        Assert.Contains(disabledCheckboxes, cb => cb.Instance.Label == "Manage" && !cb.Find("input[type='checkbox']").HasAttribute("checked"));
        Assert.Contains(disabledCheckboxes, cb => cb.Instance.Label == "CreateInviteLinks" && cb.Find("input[type='checkbox']").HasAttribute("checked"));
        Assert.Contains(disabledCheckboxes, cb => cb.Instance.Label == "ViewInviteLinks" && !cb.Find("input[type='checkbox']").HasAttribute("checked"));
        Assert.Contains(disabledCheckboxes, cb => cb.Instance.Label == "ManageWebhooks" && cb.Find("input[type='checkbox']").HasAttribute("checked"));
        // Core Chat.Use stays enabled even when ExternalShare/ChatInviteLinks is disabled
        Assert.Contains(checkboxes, cb => cb.Instance.Label == "Use" && !cb.Instance.Disabled);

        // Saving the group must preserve existing permissions for disabled features
        await dialogProvider.InvokeAsync(() =>
            dialogProvider.FindAll("button").Single(b => b.TextContent.Contains("Save Changes")).Click());
        Assert.Contains(AppPermissions.Calendar.View, group.Permissions);
        Assert.Contains(AppPermissions.Albums.View, group.Permissions);
        Assert.Contains(AppPermissions.Meetings.View, group.Permissions);
        Assert.Contains(AppPermissions.Meetings.Create, group.Permissions);
        Assert.Contains(AppPermissions.Chat.CreateInviteLinks, group.Permissions);
    }
}
