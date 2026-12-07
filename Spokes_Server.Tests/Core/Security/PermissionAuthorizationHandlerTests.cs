namespace Spokes_Server.Tests.Core.Security;

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Tests.Helpers;

public class PermissionAuthorizationHandlerTests
{
    private readonly Mock<EmployeeRepository> _mockEmployeeRepo;
    private readonly Database _db;
    private readonly PermissionAuthorizationHandler _handler;

    public PermissionAuthorizationHandlerTests()
    {
        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns("Data");
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        _mockEmployeeRepo = new Mock<EmployeeRepository>(null!, mockConfig.Object);
        _db = TestDatabaseFactory.Create(null, _mockEmployeeRepo.Object);
        _handler = new PermissionAuthorizationHandler(_mockEmployeeRepo.Object);
    }

    private static AuthorizationHandlerContext CreateContext(
        PermissionRequirement requirement,
        IEnumerable<Claim>? claims = null)
    {
        var identity = claims != null
            ? new ClaimsIdentity(claims, "TestAuth")
            : new ClaimsIdentity();
        var principal = new ClaimsPrincipal(identity);
        return new AuthorizationHandlerContext(new[] { requirement }, principal, null);
    }

    #region Fail-closed when EmployeeId claim is missing or whitespace

    [Fact]
    public async Task HandleRequirementAsync_MissingEmployeeId_UserHasRoleAdmin_DoesNotSucceed()
    {
        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim(ClaimTypes.Role, "Admin")
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_MissingEmployeeId_UserHasMatchingPermissionClaim_DoesNotSucceed()
    {
        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("Permission", AppPermissions.Albums.View)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task HandleRequirementAsync_WhitespaceEmployeeId_UserHasAdminAndPermissionClaims_DoesNotSucceed(string employeeId)
    {
        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId),
            new Claim(ClaimTypes.Role, "Admin"),
            new Claim("Permission", AppPermissions.Albums.View)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_MissingEmployeeId_UserLacksRoleAndMatchingClaim_DoesNotSucceed()
    {
        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("Permission", AppPermissions.Chat.Use)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_MissingEmployeeId_AnonymousUser_DoesNotSucceed()
    {
        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var context = CreateContext(requirement, null);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    #endregion


    #region Valid EmployeeId claim

    [Fact]
    public async Task HandleRequirementAsync_ValidEmployeeId_EmployeeNotFoundInDatabase_DoesNotSucceed()
    {
        const string employeeId = "emp-unknown";
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns((Employee?)null);

        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId),
            new Claim(ClaimTypes.Role, "Admin")
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_AdminRequirement_EmployeeIsAdmin_Succeeds()
    {
        const string employeeId = "emp-admin";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = true,
            IsActive = true
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Admin.RoleName);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_AdminRequirement_EmployeeIsNotAdmin_DoesNotSucceed()
    {
        const string employeeId = "emp-nonadmin";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = false,
            IsActive = true,
            Permissions = new List<string> { AppPermissions.Albums.View }
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Admin.RoleName);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Theory]
    [InlineData("emp-admin-suspended", true, true, false)]
    [InlineData("emp-admin-banned", true, false, true)]
    [InlineData("emp-admin-inactive", false, false, false)]
    public async Task HandleRequirementAsync_AdminRequirement_DisallowedEmployeeStatus_DoesNotSucceed(string employeeId, bool isActive, bool isSuspended, bool isBanned)
    {
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = true,
            IsActive = isActive,
            IsSuspended = isSuspended,
            IsBanned = isBanned
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Admin.RoleName);
        var claims = new[] { new Claim("EmployeeId", employeeId) };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_RegularPermission_EmployeeHasPermission_Succeeds()
    {
        const string employeeId = "emp-worker";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = false,
            IsActive = true,
            Permissions = new List<string> { AppPermissions.Albums.View }
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_RegularPermission_EmployeeLacksPermission_DoesNotSucceed()
    {
        const string employeeId = "emp-worker";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = false,
            IsActive = true,
            Permissions = new List<string> { AppPermissions.Chat.CreateChannels }
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_RegularPermission_EmployeeIsAdmin_Succeeds()
    {
        const string employeeId = "emp-admin-regular";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = true,
            IsActive = true,
            Permissions = new List<string>()
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_ValidEmployeeId_UserHasPermissionClaim_StillFailsIfEmployeeLacksPermissionInDb()
    {
        const string employeeId = "emp-worker";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = false,
            IsActive = true,
            Permissions = new List<string>()
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);

        var requirement = new PermissionRequirement(AppPermissions.Albums.View);
        var claims = new[]
        {
            new Claim("EmployeeId", employeeId),
            new Claim("Permission", AppPermissions.Albums.View)
        };
        var context = CreateContext(requirement, claims);

        await _handler.HandleAsync(context);

        Assert.False(context.HasSucceeded);
    }

    #endregion


    #region Suspended Read-Only Mode & Banned/Inactive Enforcement

    [Theory]
    [InlineData(AppPermissions.Chat.Use, true)]
    [InlineData(AppPermissions.Chat.ViewArchive, true)]
    [InlineData(AppPermissions.Albums.View, true)]
    [InlineData(AppPermissions.Calendar.View, true)]
    [InlineData(AppPermissions.Chat.CreateChannels, false)]
    [InlineData(AppPermissions.Admin.ManageUsers, false)]
    [InlineData(AppPermissions.Admin.RoleName, false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsReadOnlyAllowed_ReturnsExpectedClassification(string? permission, bool expected)
    {
        Assert.Equal(expected, AppPermissions.IsReadOnlyAllowed(permission));
    }

    [Fact]
    public async Task HandleRequirementAsync_SuspendedEmployee_AllowsReadOnlyPermissionsTheyHold_AndBlocksWritePermissions()
    {
        const string employeeId = "emp-suspended-rw";
        var employee = new Employee
        {
            Id = employeeId,
            IsActive = true,
            IsSuspended = true,
            Permissions = new List<string>
            {
                AppPermissions.Calendar.View,
                AppPermissions.Chat.CreateInviteLinks,
                AppPermissions.Chat.Use,
                AppPermissions.Chat.CreateChannels
            }
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);
        var claims = new[] { new Claim("EmployeeId", employeeId) };

        // Read-only permissions held by the employee succeed
        var viewCalendarCtx = CreateContext(new PermissionRequirement(AppPermissions.Calendar.View), claims);
        await _handler.HandleAsync(viewCalendarCtx);
        Assert.True(viewCalendarCtx.HasSucceeded);

        var chatUseCtx = CreateContext(new PermissionRequirement(AppPermissions.Chat.Use), claims);
        await _handler.HandleAsync(chatUseCtx);
        Assert.True(chatUseCtx.HasSucceeded);

        // Read-only permissions NOT held by the employee still fail
        var viewAlbumsCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), claims);
        await _handler.HandleAsync(viewAlbumsCtx);
        Assert.False(viewAlbumsCtx.HasSucceeded);

        // Write/create permissions held by the employee are blocked in Read-Only Mode
        var createShareCtx = CreateContext(new PermissionRequirement(AppPermissions.Chat.CreateInviteLinks), claims);
        await _handler.HandleAsync(createShareCtx);
        Assert.False(createShareCtx.HasSucceeded);

        var createChannelsCtx = CreateContext(new PermissionRequirement(AppPermissions.Chat.CreateChannels), claims);
        await _handler.HandleAsync(createChannelsCtx);
        Assert.False(createChannelsCtx.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_SuspendedEmployeeWithPermissionGroup_AllowsReadOnlyAndBlocksWritePermissions()
    {
        const string employeeId = "emp-suspended-grp";
        var group = new PermissionGroup
        {
            Id = "grp-member",
            Name = "Members",
            Permissions = new List<string> { AppPermissions.Calendar.View, AppPermissions.Albums.View, AppPermissions.Chat.CreateChannels, AppPermissions.Meetings.Manage }
        };
        var employee = new Employee
        {
            Id = employeeId,
            IsActive = true,
            IsSuspended = true,
            PermissionGroupIds = [group.Id],
            PermissionGroups = [group]
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);
        var claims = new[] { new Claim("EmployeeId", employeeId) };

        var viewCalCtx = CreateContext(new PermissionRequirement(AppPermissions.Calendar.View), claims);
        await _handler.HandleAsync(viewCalCtx);
        Assert.True(viewCalCtx.HasSucceeded);

        var viewAlbumCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), claims);
        await _handler.HandleAsync(viewAlbumCtx);
        Assert.True(viewAlbumCtx.HasSucceeded);

        var createChanCtx = CreateContext(new PermissionRequirement(AppPermissions.Chat.CreateChannels), claims);
        await _handler.HandleAsync(createChanCtx);
        Assert.False(createChanCtx.HasSucceeded);

        var manageMeetingsCtx = CreateContext(new PermissionRequirement(AppPermissions.Meetings.Manage), claims);
        await _handler.HandleAsync(manageMeetingsCtx);
        Assert.False(manageMeetingsCtx.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_SuspendedAdmin_AllowsReadOnlyViews_AndBlocksAllAdminAndWritePermissions()
    {
        const string employeeId = "emp-suspended-admin";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = true,
            IsActive = true,
            IsSuspended = true
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);
        var claims = new[] { new Claim("EmployeeId", employeeId) };

        var viewAlbumsCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), claims);
        await _handler.HandleAsync(viewAlbumsCtx);
        Assert.True(viewAlbumsCtx.HasSucceeded);

        var manageUsersCtx = CreateContext(new PermissionRequirement(AppPermissions.Admin.ManageUsers), claims);
        await _handler.HandleAsync(manageUsersCtx);
        Assert.False(manageUsersCtx.HasSucceeded);

        var createChannelsCtx = CreateContext(new PermissionRequirement(AppPermissions.Chat.CreateChannels), claims);
        await _handler.HandleAsync(createChannelsCtx);
        Assert.False(createChannelsCtx.HasSucceeded);
    }

    [Theory]
    [InlineData(false, false)] // Inactive
    [InlineData(true, true)]   // Banned
    public async Task HandleRequirementAsync_BannedOrInactiveEmployee_BlocksEvenReadOnlyPermissions(bool isActive, bool isBanned)
    {
        const string employeeId = "emp-blocked";
        var employee = new Employee
        {
            Id = employeeId,
            IsAdmin = true,
            IsActive = isActive,
            IsBanned = isBanned,
            Permissions = new List<string> { AppPermissions.Chat.Use, AppPermissions.Albums.View }
        };
        _mockEmployeeRepo.Setup(r => r.GetById(employeeId)).Returns(employee);
        var claims = new[] { new Claim("EmployeeId", employeeId) };

        var chatCtx = CreateContext(new PermissionRequirement(AppPermissions.Chat.Use), claims);
        await _handler.HandleAsync(chatCtx);
        Assert.False(chatCtx.HasSucceeded);

        var albumsCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), claims);
        await _handler.HandleAsync(albumsCtx);
        Assert.False(albumsCtx.HasSucceeded);
    }

    [Fact]
    public async Task HandleRequirementAsync_WithSessionService_RequiresActiveUnrevokedUnexpiredDeviceSession()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_PermSess_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        using var persistence = new DiskPersistenceService(Mock.Of<ILogger<DiskPersistenceService>>());
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = tempDir , ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"})
                .Build();
            var sessionRepo = new DeviceSessionRepository(persistence, config);
            var empRepo = new EmployeeRepository(persistence, config);
            var sessionService = new SessionService(sessionRepo, empRepo);
            var handler = new PermissionAuthorizationHandler(empRepo, sessionService: sessionService);

            const string empId = "emp-sess-admin";
            empRepo.Save(new Employee { Id = empId, IsAdmin = true, IsActive = true });

            var activeSession = new DeviceSession
            {
                Id = "sess-active-1",
                EmployeeId = empId,
                ExpiresAt = DateTime.UtcNow.AddDays(1)
            };
            sessionRepo.Save(activeSession);

            var activeClaims = new[]
            {
                new Claim("EmployeeId", empId),
                new Claim("SessionId", activeSession.Id)
            };
            var okCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), activeClaims);
            await handler.HandleAsync(okCtx);
            Assert.True(okCtx.HasSucceeded);

            // Revoke the session -> existing principal must now fail authorization
            activeSession.RevokedAt = DateTime.UtcNow;
            sessionRepo.Save(activeSession);

            var revokedCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), activeClaims);
            await handler.HandleAsync(revokedCtx);
            Assert.False(revokedCtx.HasSucceeded);

            // Expired session must also fail authorization
            var expiredSession = new DeviceSession
            {
                Id = "sess-expired-1",
                EmployeeId = empId,
                ExpiresAt = DateTime.UtcNow.AddMinutes(-5)
            };
            sessionRepo.Save(expiredSession);

            var expiredClaims = new[]
            {
                new Claim("EmployeeId", empId),
                new Claim("SessionId", expiredSession.Id)
            };
            var expiredCtx = CreateContext(new PermissionRequirement(AppPermissions.Albums.View), expiredClaims);
            await handler.HandleAsync(expiredCtx);
            Assert.False(expiredCtx.HasSucceeded);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Theory]
    [InlineData(AppPermissions.Chat.Use, true)]
    [InlineData(AppPermissions.Albums.View, true)]
    [InlineData(AppPermissions.Calendar.View, true)]
    [InlineData(AppPermissions.Admin.ManageUsers, true)]
    public async Task HandleRequirementAsync_FamilyEdition_DeniesAllBusinessPermissionsEvenForAdminOrTeamLeader(
        string permission,
        bool expectedAllowed)
    {
        var persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);
        var tempDir = Path.Combine(Path.GetTempPath(), $"SpokesPermFamily_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = tempDir, ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!" })
                .Build();
            var empRepo = new EmployeeRepository(persistence, config);
            var teamRepo = new TeamRepository(persistence, config);
            var profileRepo = new CompanyProfileRepository(persistence, config);
            var profile = profileRepo.Get();
            profile.Edition = "Family";
            profileRepo.Save(profile);

            var adminLeader = new Employee
            {
                Id = "emp-family-admin",
                IsAdmin = true,
                IsActive = true,
                Permissions = [permission]
            };
            empRepo.Save(adminLeader);
            teamRepo.Save(new Team { Id = "team-family-1", Name = "Home Team", LeaderId = adminLeader.Id });

            var handler = new PermissionAuthorizationHandler(empRepo, teamRepo, profileRepo);
            var ctx = CreateContext(new PermissionRequirement(permission), [new Claim("EmployeeId", adminLeader.Id)]);
            await handler.HandleAsync(ctx);

            Assert.Equal(expectedAllowed, ctx.HasSucceeded);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Theory]
    [InlineData(ServerFeature.Calendar, AppPermissions.Calendar.View)]
    [InlineData(ServerFeature.Albums, AppPermissions.Albums.View)]
    [InlineData(ServerFeature.Meetings, AppPermissions.Meetings.View)]
    [InlineData(ServerFeature.Meetings, AppPermissions.Meetings.Create)]
    [InlineData(ServerFeature.Meetings, AppPermissions.Meetings.Manage)]
    [InlineData(ServerFeature.ChatInviteLinks, AppPermissions.Chat.ViewInviteLinks)]
    [InlineData(ServerFeature.ChatInviteLinks, AppPermissions.Chat.CreateInviteLinks)]
    public async Task HandleRequirementAsync_OptionalFeatureDisabled_DeniesPermissionEvenForAdminUntilReEnabled(
        ServerFeature feature,
        string permission)
    {
        var persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);
        var tempDir = Path.Combine(Path.GetTempPath(), $"SpokesPermFeature_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = tempDir, ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!" })
                .Build();
            var empRepo = new EmployeeRepository(persistence, config);
            var teamRepo = new TeamRepository(persistence, config);
            var profileRepo = new CompanyProfileRepository(persistence, config);

            var admin = new Employee
            {
                Id = "emp-feature-admin",
                IsAdmin = true,
                IsActive = true,
                Permissions = [permission]
            };
            empRepo.Save(admin);

            var profile = profileRepo.Get();
            switch (feature)
            {
                case ServerFeature.Calendar: profile.Calendar.Enabled = false; break;
                case ServerFeature.Albums: profile.Albums.Enabled = false; break;
                case ServerFeature.Meetings: profile.Meetings.Enabled = false; break;
                case ServerFeature.ChatInviteLinks: profile.ExternalShare.AllowGuestVoiceChannelInvites = false; break;
            }
            profileRepo.Save(profile);

            var handler = new PermissionAuthorizationHandler(empRepo, teamRepo, profileRepo);
            var deniedCtx = CreateContext(new PermissionRequirement(permission), [new Claim("EmployeeId", admin.Id)]);
            await handler.HandleAsync(deniedCtx);
            Assert.False(deniedCtx.HasSucceeded);

            // Re-enable feature and confirm access returns immediately
            switch (feature)
            {
                case ServerFeature.Calendar: profile.Calendar.Enabled = true; break;
                case ServerFeature.Albums: profile.Albums.Enabled = true; break;
                case ServerFeature.Meetings: profile.Meetings.Enabled = true; break;
                case ServerFeature.ChatInviteLinks: profile.ExternalShare.AllowGuestVoiceChannelInvites = true; break;
            }
            profileRepo.Save(profile);

            var allowedCtx = CreateContext(new PermissionRequirement(permission), [new Claim("EmployeeId", admin.Id)]);
            await handler.HandleAsync(allowedCtx);
            Assert.True(allowedCtx.HasSucceeded);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    #endregion
}
