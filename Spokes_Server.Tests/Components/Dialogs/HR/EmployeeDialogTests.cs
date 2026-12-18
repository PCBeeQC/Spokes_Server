using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Dialogs.HR;
using Spokes_Server.Components.Shared;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.Dialogs.HR;

public class EmployeeDialogTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly Employee _admin;
    private readonly Mock<ISiloService> _siloServiceMock;

    public EmployeeDialogTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_EmployeeDialog_{Guid.NewGuid():N}");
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
        Services.AddSingleton<ISpokesModuleRegistry>(new SpokesModuleRegistry([]));
        Services.AddSingleton<IPermissionCatalogService, PermissionCatalogService>();
        Services.AddSingleton<AppLabelService>(_ => new AppLabelService());

        _siloServiceMock = new Mock<ISiloService>();
        _siloServiceMock.Setup(s => s.GetAssignableSilos(It.IsAny<Employee?>())).Returns([]);
        _siloServiceMock.Setup(s => s.GetUserSilos(It.IsAny<string>())).Returns([]);
        Services.AddSingleton(_siloServiceMock.Object);

        _admin = new Employee
        {
            Id = "emp-admin",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "admin@acme.test",
            IsActive = true,
            IsAdmin = true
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

        var profile = _db.CompanyProfile.Get();
        profile.Edition = "Family";
        profile.CompanyName = "Acme Demo Inc.";
        profile.PermissionGroups =
        [
            new PermissionGroup
            {
                Id = "role-member-legacy",
                Name = "Member",
                Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View]
            }
        ];
        _db.CompanyProfile.Save(profile);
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

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference DialogRef)> OpenDialogAsync(
        Employee target,
        EmployeeDialogTab initialTab = EmployeeDialogTab.Profile)
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var parameters = new DialogParameters<EmployeeDialog>
        {
            { x => x.Employee, target },
            { x => x.AllEmployees, [_admin, target] },
            { x => x.AllTeams, [] },
            { x => x.AllOpenIdAccounts, [] },
            { x => x.InitialTab, initialTab }
        };

        IDialogReference dialogRef = default!;
        await provider.InvokeAsync(async () =>
        {
            dialogRef = await dialogService.ShowAsync<EmployeeDialog>("Edit Member", parameters);
        });
        return (provider, dialogRef);
    }

    [Fact]
    public async Task SaveChanges_FromAccessTab_SucceedsWhenLastNameAndEmailAreEmpty_AndPersistsDirectSiloRequestOnTopOfRole()
    {
        var member = new Employee
        {
            Id = "emp-single-name",
            FirstName = "Alex",
            LastName = "",
            Email = "",
            IsActive = true,
            IsAdmin = false,
            PermissionGroupIds = ["role-member-legacy"],
            Permissions = []
        };
        _db.Employees.Save(member);

        var (provider, dialogRef) = await OpenDialogAsync(member);

        // Switch to Access tab
        var accessTab = provider.FindAll(".mud-tab").First(t => t.TextContent.Contains("Access", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => accessTab.Click());

        // Role-inherited Chat.Use should be checked, disabled, and tagged as "From role"
        var grid = provider.FindComponent<PermissionCategoryGrid>();
        var checkboxes = grid.FindComponents<MudCheckBox<bool>>();

        var chatUseBox = checkboxes.First(c => c.Instance.Label == "Use");
        var chatUseInput = chatUseBox.Find("input[type='checkbox']");
        Assert.True(chatUseInput.HasAttribute("checked"));
        Assert.True(chatUseInput.HasAttribute("disabled"));
        Assert.Contains("From role", grid.Markup, StringComparison.OrdinalIgnoreCase);

        // Non-inherited Silos.Request should remain enabled and toggleable
        var requestBox = checkboxes.First(c => c.Instance.Label == "Request");
        var requestInput = requestBox.Find("input[type='checkbox']");
        Assert.False(requestInput.HasAttribute("checked"));
        Assert.False(requestInput.HasAttribute("disabled"));

        await provider.InvokeAsync(() => requestInput.Change(true));

        // Click Save Changes
        var saveBtn = provider.FindAll("button").First(b => b.TextContent.Contains("Save Changes", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => saveBtn.Click());

        var result = await dialogRef.Result;
        Assert.NotNull(result);
        Assert.False(result!.Canceled);

        var saved = Assert.IsType<Employee>(result.Data);
        Assert.Contains(AppPermissions.Silos.Request, saved.Permissions);
        Assert.Contains("role-member-legacy", saved.PermissionGroupIds);
    }

    [Fact]
    public async Task SaveChanges_WithMissingFirstNameOnHiddenProfileTab_ShowsWarningAndSwitchesBackToProfileTab()
    {
        var member = new Employee
        {
            Id = "emp-missing-first",
            FirstName = "",
            LastName = "",
            Email = "",
            IsActive = true,
            IsAdmin = false
        };
        _db.Employees.Save(member);

        var (provider, dialogRef) = await OpenDialogAsync(member);
        var snackbar = Services.GetRequiredService<ISnackbar>();

        // Switch to Access tab so the invalid FirstName field is hidden
        var accessTab = provider.FindAll(".mud-tab").First(t => t.TextContent.Contains("Access", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => accessTab.Click());

        var tabs = provider.FindComponent<SpokesTabs>();
        Assert.Equal(1, tabs.Instance.ActivePanelIndex);

        var saveBtn = provider.FindAll("button").First(b => b.TextContent.Contains("Save Changes", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => saveBtn.Click());

        // Dialog remains open, switches back to Profile tab (0), and shows a warning snackbar
        Assert.False(dialogRef.Result.IsCompleted);
        Assert.Equal(0, tabs.Instance.ActivePanelIndex);
        Assert.Contains(snackbar.ShownSnackbars, s => s.Severity == Severity.Warning);
    }

    [Fact]
    public async Task InitialTabAccess_OpensDirectlyToAccessTabAndSavesCustomPermission()
    {
        var member = new Employee
        {
            Id = "emp-initial-access",
            FirstName = "Taylor",
            LastName = "Morgan",
            IsActive = true,
            IsAdmin = false,
            PermissionGroupIds = ["role-member-legacy"],
            Permissions = []
        };
        _db.Employees.Save(member);

        var (provider, dialogRef) = await OpenDialogAsync(member, EmployeeDialogTab.Access);

        var tabs = provider.FindComponent<SpokesTabs>();
        Assert.Equal(1, tabs.Instance.ActivePanelIndex);

        var grid = provider.FindComponent<PermissionCategoryGrid>();
        var requestBox = grid.FindComponents<MudCheckBox<bool>>().First(c => c.Instance.Label == "Request");
        await provider.InvokeAsync(() => requestBox.Find("input[type='checkbox']").Change(true));

        var saveBtn = provider.FindAll("button").First(b => b.TextContent.Contains("Save Changes", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => saveBtn.Click());

        var result = await dialogRef.Result;
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        var saved = Assert.IsType<Employee>(result.Data);
        Assert.Contains(AppPermissions.Silos.Request, saved.Permissions);
    }
}
