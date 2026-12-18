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
using Spokes_Server.Components.Dialogs.Admin;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.Dialogs.Admin;

public class PermissionGroupDialogTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly Employee _admin;

    public PermissionGroupDialogTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_PermGroupDialog_{Guid.NewGuid():N}");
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
    public async Task Submit_WithEmptyGroupName_StaysOpenAndShowsWarningSnackbar()
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var snackbar = Services.GetRequiredService<ISnackbar>();

        var group = new PermissionGroup { Id = "grp-1", Name = "" };
        var parameters = new DialogParameters<PermissionGroupDialog>
        {
            { x => x.Group, group }
        };

        IDialogReference dialogRef = default!;
        await provider.InvokeAsync(async () =>
        {
            dialogRef = await dialogService.ShowAsync<PermissionGroupDialog>("Edit Role", parameters);
        });

        var saveBtn = provider.FindAll("button").First(b => b.TextContent.Contains("Save Changes", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => saveBtn.Click());

        Assert.False(dialogRef.Result.IsCompleted);
        Assert.Contains(snackbar.ShownSnackbars, s => s.Severity == Severity.Warning);
    }

    [Fact]
    public async Task Submit_WithValidGroupName_ClosesWithUpdatedGroup()
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var group = new PermissionGroup { Id = "grp-2", Name = "Moderators", Permissions = [] };
        var parameters = new DialogParameters<PermissionGroupDialog>
        {
            { x => x.Group, group }
        };

        IDialogReference dialogRef = default!;
        await provider.InvokeAsync(async () =>
        {
            dialogRef = await dialogService.ShowAsync<PermissionGroupDialog>("Edit Role", parameters);
        });

        var saveBtn = provider.FindAll("button").First(b => b.TextContent.Contains("Save Changes", StringComparison.OrdinalIgnoreCase));
        await provider.InvokeAsync(() => saveBtn.Click());

        var result = await dialogRef.Result;
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        var saved = Assert.IsType<PermissionGroup>(result.Data);
        Assert.Equal("Moderators", saved.Name);
    }
}
