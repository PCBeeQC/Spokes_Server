using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.Core.Services.Security;

public class AdminBackupMigrationAndOAuthStateTests : TestDataTestBase
{
    private readonly ServiceProvider _provider;
    private readonly Database _db;
    private readonly IConfiguration _config;

    public AdminBackupMigrationAndOAuthStateTests()
    {
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _testDataPath,
                ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLocalization();
        services.AddLogging();
        services.AddSingleton(_config);
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();

        _provider = services.BuildServiceProvider();
        _db = _provider.GetRequiredService<Database>();
        _db.Initialize();
    }

    public override void Dispose()
    {
        _provider.Dispose();
        base.Dispose();
    }

    private BackupController CreateBackupController(ClaimsPrincipal user, bool includeUserService = true)
    {
        UserService? userService = null;
        if (includeUserService)
        {
            var mockAuth = new Mock<AuthenticationStateProvider>();
            mockAuth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(user));
            userService = new UserService(mockAuth.Object, _db.HrContext, _db.CoreContext);
        }

        var backupService = new BackupService(NullLogger<BackupService>.Instance, _db.CompanyProfile, _config);
        var controller = new BackupController(backupService, _config, userService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            }
        };
        return controller;
    }

    private static ClaimsPrincipal CreatePrincipal(string employeeId) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, employeeId),
            new Claim("EmployeeId", employeeId)
        ], "TestAuth"));

    [Fact]
    public void OAuthStateNonceService_SingleUseConsumeAndReplayRejection()
    {
        var service = new OAuthStateNonceService();
        var nonce = service.IssueNonce("emp-1", "sess-1", "gdrive");

        Assert.True(service.TryConsumeNonce("emp-1", "sess-1", "gdrive", nonce));
        Assert.False(service.TryConsumeNonce("emp-1", "sess-1", "gdrive", nonce));
    }

    [Fact]
    public void OAuthStateNonceService_WrongBindings_FailAndInvalidateNonce()
    {
        var service = new OAuthStateNonceService();

        var n1 = service.IssueNonce("emp-1", "sess-1", "gdrive");
        Assert.False(service.TryConsumeNonce("emp-2", "sess-1", "gdrive", n1));
        Assert.False(service.TryConsumeNonce("emp-1", "sess-1", "gdrive", n1));

        var n2 = service.IssueNonce("emp-1", "sess-1", "gdrive");
        Assert.False(service.TryConsumeNonce("emp-1", "sess-other", "gdrive", n2));
        Assert.False(service.TryConsumeNonce("emp-1", "sess-1", "gdrive", n2));

        var n3 = service.IssueNonce("emp-1", "sess-1", "gdrive");
        Assert.False(service.TryConsumeNonce("emp-1", "sess-1", "github", n3));
        Assert.False(service.TryConsumeNonce("emp-1", "sess-1", "gdrive", n3));
    }

    [Fact]
    public void OAuthStateNonceService_ExpiredNonce_ReturnsFalse()
    {
        var service = new OAuthStateNonceService();
        var nonce = service.IssueNonce("emp-1", "sess-1", "gdrive", TimeSpan.FromMilliseconds(1));
        Thread.Sleep(25);

        Assert.False(service.TryConsumeNonce("emp-1", "sess-1", "gdrive", nonce));
    }

    [Fact]
    public void BackupController_DownloadBackup_EnforcesActiveUnsuspendedEffectiveAdmin()
    {
        var backupsDir = Path.Combine(_testDataPath, "Backups");
        Directory.CreateDirectory(backupsDir);
        const string fileName = "Spokes_Backup_2026-11-14.zip";
        File.WriteAllText(Path.Combine(backupsDir, fileName), "zip-content");

        var activeAdmin = new Employee { Id = "admin-ok", IsActive = true, IsAdmin = true };
        var suspendedAdmin = new Employee { Id = "admin-susp", IsActive = true, IsAdmin = true, IsSuspended = true };
        var settingsManager = new Employee { Id = "mgr-only", IsActive = true, IsAdmin = false, Permissions = [AppPermissions.Admin.ManageSettings] };
        _db.Employees.Save(activeAdmin);
        _db.Employees.Save(suspendedAdmin);
        _db.Employees.Save(settingsManager);

        static void AssertForbidden(IActionResult result)
        {
            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal(403, obj.StatusCode);
            var payload = Assert.IsType<SpokesResult>(obj.Value);
            Assert.False(payload.IsSuccess);
        }

        AssertForbidden(CreateBackupController(new ClaimsPrincipal(new ClaimsIdentity())).DownloadBackup(fileName));
        AssertForbidden(CreateBackupController(CreatePrincipal(activeAdmin.Id), includeUserService: false).DownloadBackup(fileName));
        AssertForbidden(CreateBackupController(CreatePrincipal(suspendedAdmin.Id)).DownloadBackup(fileName));
        AssertForbidden(CreateBackupController(CreatePrincipal(settingsManager.Id)).DownloadBackup(fileName));

        var ok = CreateBackupController(CreatePrincipal(activeAdmin.Id)).DownloadBackup(fileName);
        Assert.IsType<PhysicalFileResult>(ok);
    }

    [Fact]
    public void UserService_FilterAllowedPermissions_DoesNotBypassForSuspendedAdmin()
    {
        var suspendedAdmin = new Employee
        {
            Id = "susp-admin",
            IsActive = true,
            IsAdmin = true,
            IsSuspended = true,
            Permissions = [AppPermissions.Chat.Use]
        };

        var filtered = UserService.FilterAllowedPermissions(
            suspendedAdmin,
            [AppPermissions.Chat.Use, AppPermissions.Admin.ManageSettings]);

        Assert.DoesNotContain(AppPermissions.Admin.ManageSettings, filtered);
    }
}
