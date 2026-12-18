using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Migrations;

namespace Spokes_Server.Tests.Core.Services.Identity;

public class UserServiceTests : IDisposable
    {
        private readonly string _testDataDir;
        private readonly IConfiguration _config;
        private readonly DiskPersistenceService _persistence;

        private readonly EmployeeRepository _employees;
        private readonly OpenIdAccountRepository _openIdAccounts;
        private readonly CompanyProfileRepository _companyProfiles;
        private readonly TeamRepository _teams;
        private readonly Mock<AuthenticationStateProvider> _mockAuth;
        private readonly UserService _service;

        public UserServiceTests()
        {
            _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_User_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDataDir);

            Dictionary<string, string?> configDict = new() { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } };
            _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();

            _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

            _employees = new EmployeeRepository(_persistence, _config);
            _openIdAccounts = new OpenIdAccountRepository(_persistence, _config);
            _companyProfiles = new CompanyProfileRepository(_persistence, _config);
            _teams = new TeamRepository(_persistence, _config);
            _mockAuth = new Mock<AuthenticationStateProvider>();

            var hrCtx = new HrContext(_employees, _teams, null!);
            var coreCtx = new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!);
            _service = new UserService(_mockAuth.Object, hrCtx, coreCtx);
        }

        public void Dispose()
        {
            _persistence.Dispose();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup error: {ex.Message}"); }
            }
        }

        private void SetupUser(string sub)
        {
            var identity = new ClaimsIdentity([new Claim("sub", sub)], "test");
            var user = new ClaimsPrincipal(identity);
            _mockAuth.Setup(a => a.GetAuthenticationStateAsync())
                     .ReturnsAsync(new AuthenticationState(user));
        }

        [Fact]
        public void Constructor_WithNullAuthStateProvider_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new UserService(null!, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!)));
        }

        [Fact]
        public async Task GetEmployeeAsync_ReturnsLinkedEmployee_ViaOpenIdAccount()
        {
            var sub = "oidc-123";
            var empId = "emp-111";
            _employees.Save(new Employee { Id = empId, FirstName = "Linked", LastName = "User" });
            _openIdAccounts.Save(new OpenIdAccount { Sub = sub, LinkedEmployeeId = empId });

            SetupUser(sub);

            var result = await _service.GetEmployeeAsync();
            Assert.NotNull(result);
            Assert.Equal(empId, result.Id);
        }

        [Fact]
        public async Task GetBySub_ReturnsNull_WhenNoLinkageExists()
        {
            var sub = "legacy-sub";
            var empId = "emp-legacy";
            _employees.Save(new Employee { Id = empId });

            var result = _service.GetBySub(sub);
            Assert.Null(result);
        }

        [Fact]
        public async Task IsAdminAsync_ReturnsTrue_ForAdminEmployee()
        {
            var sub = "admin-sub";
            _employees.Save(new Employee { Id = "a", IsAdmin = true });
            _openIdAccounts.Save(new OpenIdAccount { Sub = sub, LinkedEmployeeId = "a" });
            SetupUser(sub);

            Assert.True(await _service.IsAdminAsync());
        }

        [Theory]
        [InlineData("admin-inactive", false, false, false)]
        [InlineData("admin-suspended", true, true, false)]
        [InlineData("admin-banned", true, false, true)]
        public async Task IsAdminAsync_ReturnsFalse_WhenAdminIsNotEligible(string empId, bool isActive, bool isSuspended, bool isBanned)
        {
            var sub = $"{empId}-sub";
            _employees.Save(new Employee { Id = empId, IsAdmin = true, IsActive = isActive, IsSuspended = isSuspended, IsBanned = isBanned });
            _openIdAccounts.Save(new OpenIdAccount { Sub = sub, LinkedEmployeeId = empId });
            SetupUser(sub);

            Assert.False(await _service.IsAdminAsync());
        }

        [Fact]
        public async Task GetEmployeeAsync_CachesResult()
        {
            SetupUser("sub-1");
            _employees.Save(new Employee { Id = "e1" });
            _openIdAccounts.Save(new OpenIdAccount { Sub = "sub-1", LinkedEmployeeId = "e1" });

            var first = await _service.GetEmployeeAsync();
            var second = await _service.GetEmployeeAsync();

            Assert.Same(first, second);
            _mockAuth.Verify(a => a.GetAuthenticationStateAsync(), Times.Once);
        }

        [Fact]
        public async Task ClearCache_ForcesRefetch()
        {
            SetupUser("sub-1");
            _employees.Save(new Employee { Id = "e1" });
            _openIdAccounts.Save(new OpenIdAccount { Sub = "sub-1", LinkedEmployeeId = "e1" });

            await _service.GetEmployeeAsync();
            _service.ClearCache();
            await _service.GetEmployeeAsync();

            _mockAuth.Verify(a => a.GetAuthenticationStateAsync(), Times.Exactly(2));
        }

        [Fact]
        public async Task GetEmployeeAsync_Unauthenticated_ReturnsNull()
        {
            var identity = new ClaimsIdentity();
            var user = new ClaimsPrincipal(identity);
            _mockAuth.Setup(a => a.GetAuthenticationStateAsync())
                     .ReturnsAsync(new AuthenticationState(user));

            var result = await _service.GetEmployeeAsync();

            Assert.Null(result);
        }

        [Fact]
        public async Task GetEmployeeAsync_HeadlessRendererOrSystemRenderer_EvenWithInternalClaim_ReturnsNull()
        {
            var identity = new ClaimsIdentity([
                new Claim("sub", "headless-renderer"),
                new Claim("EmployeeId", Spokes_Server.Core.Security.SpokesInternalAuthConstants.SystemRendererId),
                new Claim(Spokes_Server.Core.Security.SpokesInternalAuthConstants.InternalRendererClaimType, "true")
            ], "test");
            var user = new ClaimsPrincipal(identity);
            _mockAuth.Setup(a => a.GetAuthenticationStateAsync())
                     .ReturnsAsync(new AuthenticationState(user));

            var result = await _service.GetEmployeeAsync();
            Assert.Null(result);
        }

        [Fact]
        public void GetEmployee_DelegatedInternalRenderer_ResolvesInitiatingRealEmployee()
        {
            var initiator = new Employee
            {
                Id = "emp-delegated-renderer",
                FirstName = "Alice",
                LastName = "Engineer",
                IsActive = true,
                Permissions = [AppPermissions.Chat.Use]
            };
            _employees.Save(initiator);

            var identity = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, initiator.Id),
                new Claim("sub", initiator.Id),
                new Claim("EmployeeId", initiator.Id),
                new Claim(Spokes_Server.Core.Security.SpokesInternalAuthConstants.InternalRendererClaimType, "true"),
                new Claim(Spokes_Server.Core.Security.SpokesInternalAuthConstants.RenderScopeClaimType, Spokes_Server.Core.Security.SpokesInternalAuthConstants.DocumentExportScope)
            ], "test");
            var user = new ClaimsPrincipal(identity);

            var result = _service.GetEmployee(user);

            Assert.NotNull(result);
            Assert.Equal(initiator.Id, result.Id);
            Assert.False(result.IsSystem);
            Assert.Contains(AppPermissions.Chat.Use, result.Permissions);
        }

        [Fact]
        public async Task GetEmployeeAsync_HeadlessRenderer_WithoutInternalClaim_ReturnsNull()
        {
            SetupUser("headless-renderer");

            var result = await _service.GetEmployeeAsync();

            Assert.Null(result);
        }

        [Fact]
        public async Task GetSessionIdAsync_Unauthenticated_ReturnsNull()
        {
            var identity = new ClaimsIdentity();
            var user = new ClaimsPrincipal(identity);
            _mockAuth.Setup(a => a.GetAuthenticationStateAsync())
                     .ReturnsAsync(new AuthenticationState(user));

            var result = await _service.GetSessionIdAsync();

            Assert.Null(result);
        }

        [Fact]
        public async Task GetSessionIdAsync_Authenticated_ReturnsSessionIdClaim()
        {
            var identity = new ClaimsIdentity([new Claim("SessionId", "sess-123")], "test");
            var user = new ClaimsPrincipal(identity);
            _mockAuth.Setup(a => a.GetAuthenticationStateAsync())
                     .ReturnsAsync(new AuthenticationState(user));

            var result = await _service.GetSessionIdAsync();

            Assert.Equal("sess-123", result);
        }

        [Fact]
        public void GetEmployee_WithEmployeeIdClaim_ResolvesDirectly()
        {
            var empId = "emp-claim-1";
            var emp = new Employee { Id = empId, FirstName = "Direct", LastName = "User" };
            _employees.Save(emp);

            var identity = new ClaimsIdentity([new Claim("EmployeeId", empId)], "test");
            var user = new ClaimsPrincipal(identity);

            var result = _service.GetEmployee(user);

            Assert.NotNull(result);
            Assert.Equal(empId, result.Id);
            Assert.Equal("Direct", result.FirstName);
        }

        [Fact]
        public async Task LegacyOidcSubMigrationStep_MigratesLegacyEmployeeToOpenIdAccount()
        {
            var sub = "sub-legacy-read";
            var emp = new Employee { Id = "emp-legacy-read-1", MigratedOidcSub = sub, FirstName = "Legacy", LastName = "User", Email = "legacy@example.com" };
            _employees.Save(emp);

            var step = new LegacyOidcSubMigrationStep(_employees, _openIdAccounts);
            Assert.Equal("20260107_LegacyOidcSubToOpenIdAccount", step.MigrationKey);
            Assert.Equal(70, step.Order);

            await step.ExecuteAsync();

            var result = _service.GetBySub(sub);
            Assert.NotNull(result);
            Assert.Equal(emp.Id, result.Id);

            var account = _openIdAccounts.GetBySub(sub);
            Assert.NotNull(account);
            Assert.Equal(emp.Id, account.LinkedEmployeeId);
            Assert.Equal(sub, account.Sub);

            // Migrated employee field was cleared
            var updatedEmp = _employees.GetById(emp.Id);
            Assert.NotNull(updatedEmp);
            Assert.Null(updatedEmp.MigratedOidcSub);
        }

        [Fact]
        public async Task LegacyOidcSubMigrationStep_LinksExistingUnlinkedOpenIdAccount()
        {
            var sub = "sub-legacy";
            var emp = new Employee { Id = "emp-legacy-1", MigratedOidcSub = sub, Email = "emp1@example.com" };
            _employees.Save(emp);

            var account = new OpenIdAccount { Sub = sub, LinkedEmployeeId = "" };
            _openIdAccounts.Save(account);

            var step = new LegacyOidcSubMigrationStep(_employees, _openIdAccounts);
            await step.ExecuteAsync();

            var result = _service.GetBySub(sub);
            Assert.NotNull(result);
            Assert.Equal(emp.Id, result.Id);

            var updatedAccount = _openIdAccounts.GetBySub(sub);
            Assert.NotNull(updatedAccount);
            Assert.Equal(emp.Id, updatedAccount.LinkedEmployeeId);
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_EmptySub_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentException>(() => _service.ProvisionOrSyncOidcUser("", "Alice", "alice@example.com"));
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_FirstTimeLogin_CreatesOpenIdAccountAndAdminEmployee()
        {
            var result = _service.ProvisionOrSyncOidcUser("sub-alice", "Alice Smith", "alice@example.com");

            Assert.True(result.IsFirstTimeLogin);
            Assert.NotNull(result.Account);
            Assert.Equal("sub-alice", result.Account.Sub);
            Assert.Equal("Alice Smith", result.Account.Name);
            Assert.Equal("alice@example.com", result.Account.Email);
            Assert.NotNull(result.Employee);
            Assert.Equal("Alice", result.Employee.FirstName);
            Assert.Equal("Smith", result.Employee.LastName);
            Assert.Equal("alice@example.com", result.Employee.Email);
            Assert.True(result.Employee.IsActive);
            Assert.True(result.Employee.IsAdmin); // First employee is admin
            Assert.Equal(result.Employee.Id, result.Account.LinkedEmployeeId);
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_SecondEmployee_CreatesNonAdminWithDefaultPermissions()
        {
            // First user becomes admin
            _service.ProvisionOrSyncOidcUser("sub-first", "First Admin", "admin@example.com");

            // Second user becomes non-admin
            var result = _service.ProvisionOrSyncOidcUser("sub-second", "Bob Jones", "bob@example.com");

            Assert.True(result.IsFirstTimeLogin);
            Assert.NotNull(result.Employee);
            Assert.False(result.Employee.IsAdmin);
            Assert.Contains(AppPermissions.Chat.Use, result.Employee.Permissions);
            Assert.Contains(AppPermissions.Calendar.View, result.Employee.Permissions);
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_ExistingOpenIdAccount_UpdatesNameAndEmail()
        {
            _service.ProvisionOrSyncOidcUser("sub-repeat", "Old Name", "old@example.com");

            var result = _service.ProvisionOrSyncOidcUser("sub-repeat", "New Name", "new@example.com");

            Assert.False(result.IsFirstTimeLogin);
            Assert.Equal("New Name", result.Account.Name);
            Assert.Equal("new@example.com", result.Account.Email);
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_ExistingEmployeeWithSameEmail_CreatesDistinctNewEmployeeWithoutAutoLinking()
        {
            var emp = new Employee
            {
                Id = "emp-pre-existing",
                FirstName = "Existing",
                LastName = "User",
                Email = "match@example.com",
                IsAdmin = true,
                IsActive = true
            };
            _employees.Save(emp);

            var result = _service.ProvisionOrSyncOidcUser("sub-match", "Match User", "match@example.com");

            Assert.True(result.IsFirstTimeLogin);
            Assert.NotNull(result.Employee);
            Assert.NotEqual(emp.Id, result.Employee.Id);
            Assert.Equal(result.Employee.Id, result.Account.LinkedEmployeeId);
            Assert.False(result.Employee.IsAdmin);
            Assert.Equal(2, _employees.GetAll().Count());
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_ExistingEmployeeWithSameDisplayName_CreatesDistinctNewEmployeeWithoutAutoLinking()
        {
            var emp = new Employee
            {
                Id = "emp-alice",
                FirstName = "Alice",
                LastName = "Admin",
                Email = "alice@example.com",
                IsAdmin = true,
                IsActive = true
            };
            _employees.Save(emp);

            var result = _service.ProvisionOrSyncOidcUser("sub-imposter", "Alice Admin", "other@example.com");

            Assert.NotNull(result.Employee);
            Assert.NotEqual(emp.Id, result.Employee.Id);
            Assert.Equal(result.Employee.Id, result.Account.LinkedEmployeeId);
            Assert.False(result.Employee.IsAdmin);
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_WhenAutoCreateDisabled_LeavesAccountUnlinkedEvenWhenEmailMatches()
        {
            var profile = _companyProfiles.GetOrCreate();
            profile.AutoCreateEmployeeOnFirstLogin = false;
            _companyProfiles.Save(profile);

            var emp = new Employee
            {
                Id = "emp-existing",
                FirstName = "Target",
                LastName = "Admin",
                Email = "target@example.com",
                IsAdmin = true,
                IsActive = true
            };
            _employees.Save(emp);

            var service = new UserService(_mockAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!));
            var result = service.ProvisionOrSyncOidcUser("sub-pending", "Target Admin", "target@example.com");

            Assert.True(result.IsFirstTimeLogin);
            Assert.Null(result.Employee);
            Assert.True(string.IsNullOrEmpty(result.Account.LinkedEmployeeId));
        }

        [Fact]
        public void GetCurrentUser_NeverFallsBackToEmailOrDisplayName()
        {
            var victim = new Employee
            {
                Id = "emp-victim",
                FirstName = "Victim",
                LastName = "User",
                Email = "victim@example.com",
                IsActive = true
            };
            _employees.Save(victim);

            var unlinkedPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", "unlinked-sub"),
                new Claim(ClaimTypes.NameIdentifier, victim.Id),
                new Claim(ClaimTypes.Name, victim.Email),
                new Claim("email", victim.Email)
            ], "Cookies"));

            Assert.Null(_service.GetEmployee(unlinkedPrincipal));
        }

        [Fact]
        public void SetUserActiveState_DeactivatingUser_PersistsInactiveAndRevokesSessionsAndVault()
        {
            var emp = new Employee
            {
                Id = "emp-deact",
                FirstName = "Deactivate",
                LastName = "Me",
                IsActive = true
            };
            _employees.Save(emp);

            var deviceSessions = new DeviceSessionRepository(_persistence, _config);
            deviceSessions.Save(new DeviceSession
            {
                Id = "sess-deact-1",
                EmployeeId = emp.Id,
                HasVaultCookie = true,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            });

            var globalKeystore = new Spokes_Server.Core.Services.Security.GlobalKeystoreService();
            var mockCrypto = new Mock<Spokes_Server.Core.Services.Security.ICryptoService>();
            mockCrypto.Setup(c => c.DeriveKeyFromPassword(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>())).Returns("kek");
            mockCrypto.Setup(c => c.DecryptAes(It.IsAny<string>(), "kek")).Returns("<RSAKeyValue><Modulus>abc</Modulus></RSAKeyValue>");
            Assert.True(globalKeystore.UnlockVault(emp.Id, "enc_priv_key", "vault_pwd", mockCrypto.Object));

            var sessionService = new Spokes_Server.Core.Services.Security.SessionService(
                deviceSessions,
                _employees,
                globalKeystore: globalKeystore);

            var service = new UserService(_mockAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!), sessionService: sessionService);

            service.SetUserActiveState(emp.Id, isActive: false);
            Assert.False(_employees.GetById(emp.Id)!.IsActive);
            Assert.NotNull(deviceSessions.GetById("sess-deact-1")!.RevokedAt);
            Assert.False(deviceSessions.GetById("sess-deact-1")!.HasVaultCookie);
            Assert.False(globalKeystore.IsUserUnlocked(emp.Id));
        }

        [Fact]
        public void ToggleModerationSuspension_And_ToggleModerationBan_EnforcePermissionsAndRevokeSessions()
        {
            var moderator = new Employee
            {
                Id = "emp-mod-1",
                FirstName = "Mod",
                LastName = "User",
                IsActive = true,
                Permissions = [AppPermissions.Chat.Moderator]
            };
            var admin = new Employee
            {
                Id = "emp-admin-1",
                FirstName = "Admin",
                LastName = "User",
                IsActive = true,
                IsAdmin = true
            };
            var regular = new Employee
            {
                Id = "emp-reg-1",
                FirstName = "Regular",
                LastName = "User",
                IsActive = true
            };

            _employees.Save(moderator);
            _employees.Save(admin);
            _employees.Save(regular);

            var deviceSessions = new DeviceSessionRepository(_persistence, _config);
            deviceSessions.Save(new DeviceSession
            {
                Id = "sess-ban-1",
                EmployeeId = regular.Id,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            });

            var sessionService = new Spokes_Server.Core.Services.Security.SessionService(deviceSessions, _employees);
            var service = new UserService(_mockAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!), sessionService: sessionService);

            Assert.True(UserService.CanModerateUserTarget(moderator, regular));
            Assert.False(UserService.CanModerateUserTarget(moderator, admin));
            Assert.False(UserService.CanModerateUserTarget(regular, moderator));

            // Regular user cannot suspend or ban
            Assert.False(service.ToggleModerationSuspension(regular.Id, moderator.Id).IsSuccess);
            Assert.False(service.ToggleModerationBan(regular.Id, moderator.Id).IsSuccess);

            // Moderator cannot suspend or ban admin
            var forbidAdmin = service.ToggleModerationSuspension(moderator.Id, admin.Id);
            Assert.False(forbidAdmin.IsSuccess);
            Assert.Equal("FORBIDDEN_TARGET", forbidAdmin.Code);

            // Moderator suspends and unsuspends regular user
            var suspendRes = service.ToggleModerationSuspension(moderator.Id, regular.Id);
            Assert.True(suspendRes.IsSuccess);
            Assert.True(suspendRes.Value);
            Assert.True(_employees.GetById(regular.Id)!.IsSuspended);

            var unsuspendRes = service.ToggleModerationSuspension(moderator.Id, regular.Id);
            Assert.True(unsuspendRes.IsSuccess);
            Assert.False(unsuspendRes.Value);
            Assert.False(_employees.GetById(regular.Id)!.IsSuspended);

            // Moderator bans regular user -> quarantines sessions for /banned without setting RevokedAt
            var bannedIds = new List<string>();
            sessionService.OnSessionBanned += id => bannedIds.Add(id);

            var banRes = service.ToggleModerationBan(moderator.Id, regular.Id);
            Assert.True(banRes.IsSuccess);
            Assert.True(banRes.Value);
            Assert.True(_employees.GetById(regular.Id)!.IsBanned);
            Assert.Null(deviceSessions.GetById("sess-ban-1")!.RevokedAt);
            Assert.Equal(string.Empty, deviceSessions.GetById("sess-ban-1")!.TokenHash);
            Assert.Contains("sess-ban-1", bannedIds);
        }

        [Fact]
        public void SetUserBanState_BanningUser_PersistsBanAndQuarantinesSessionsWithoutSettingRevokedAt()
        {
            var emp = new Employee
            {
                Id = "emp-ban-quarantine",
                FirstName = "Ban",
                LastName = "Target",
                IsActive = true
            };
            _employees.Save(emp);

            var deviceSessions = new DeviceSessionRepository(_persistence, _config);
            deviceSessions.Save(new DeviceSession
            {
                Id = "sess-ban-q1",
                EmployeeId = emp.Id,
                TokenHash = "pre_ban_hash",
                IdToken = "preserved_oidc_id_token",
                HasVaultCookie = true,
                ExpiresAt = DateTime.UtcNow.AddDays(30)
            });

            var globalKeystore = new Spokes_Server.Core.Services.Security.GlobalKeystoreService();
            var mockCrypto = new Mock<Spokes_Server.Core.Services.Security.ICryptoService>();
            mockCrypto.Setup(c => c.DeriveKeyFromPassword(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>())).Returns("kek");
            mockCrypto.Setup(c => c.DecryptAes(It.IsAny<string>(), "kek")).Returns("<RSAKeyValue><Modulus>abc</Modulus></RSAKeyValue>");
            Assert.True(globalKeystore.UnlockVault(emp.Id, "enc_priv_key", "vault_pwd", mockCrypto.Object));

            var sessionService = new Spokes_Server.Core.Services.Security.SessionService(
                deviceSessions,
                _employees,
                globalKeystore: globalKeystore);

            var bannedSessions = new List<string>();
            var revokedSessions = new List<string>();
            sessionService.OnSessionBanned += id => bannedSessions.Add(id);
            sessionService.OnSessionRevoked += id => revokedSessions.Add(id);

            var service = new UserService(_mockAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!), sessionService: sessionService);

            service.SetUserBanState(emp.Id, isBanned: true);

            Assert.True(_employees.GetById(emp.Id)!.IsBanned);
            var quarantined = deviceSessions.GetById("sess-ban-q1")!;
            Assert.Null(quarantined.RevokedAt);
            Assert.Equal("preserved_oidc_id_token", quarantined.IdToken);
            Assert.Equal(string.Empty, quarantined.TokenHash);
            Assert.False(quarantined.HasVaultCookie);
            Assert.False(globalKeystore.IsUserUnlocked(emp.Id));
            Assert.Contains("sess-ban-q1", bannedSessions);
            Assert.Empty(revokedSessions);
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_BlankName_FallsBackToEmailLocalPart()
        {
            var service = new UserService(_mockAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!));

            var result = service.ProvisionOrSyncOidcUser("oidc-sub-blank", "   ", "alex.mercer@example.com");

            Assert.NotNull(result.Employee);
            Assert.Equal("alex.mercer", result.Employee!.FirstName);
            Assert.Equal(string.Empty, result.Employee.LastName);
            var account = _openIdAccounts.GetBySub("oidc-sub-blank");
            Assert.NotNull(account);
            Assert.Equal("alex.mercer", account!.Name);
        }

        [Fact]
        public async Task GetEmployeeAsync_WhenSessionRevokedOrExpired_ClearsCacheAndReturnsNull()
        {
            const string empId = "emp-sess-reval";
            const string sessionId = "sess-reval-1";
            _employees.Save(new Employee { Id = empId, FirstName = "Live", LastName = "Session", IsActive = true });

            var deviceSessions = new DeviceSessionRepository(_persistence, _config);
            var session = new DeviceSession
            {
                Id = sessionId,
                EmployeeId = empId,
                ExpiresAt = DateTime.UtcNow.AddHours(2)
            };
            deviceSessions.Save(session);

            var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("EmployeeId", empId),
                new Claim("SessionId", sessionId)
            ], "TestCookie"));
            var mockAuth = new Mock<AuthenticationStateProvider>();
            mockAuth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(principal));

            var sessionService = new Spokes_Server.Core.Services.Security.SessionService(deviceSessions, _employees);
            var service = new UserService(mockAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!), sessionService: sessionService);

            Assert.NotNull(await service.GetEmployeeAsync());

            // Revoke the session -> cached lookup must now reject without returning stale employee
            session.RevokedAt = DateTime.UtcNow;
            deviceSessions.Save(session);
            Assert.Null(await service.GetEmployeeAsync());

            // Expired session on a fresh service must also return null
            var expiredSession = new DeviceSession
            {
                Id = "sess-reval-expired",
                EmployeeId = empId,
                ExpiresAt = DateTime.UtcNow.AddMinutes(-5)
            };
            deviceSessions.Save(expiredSession);

            var expiredPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("EmployeeId", empId),
                new Claim("SessionId", expiredSession.Id)
            ], "TestCookie"));
            var mockExpiredAuth = new Mock<AuthenticationStateProvider>();
            mockExpiredAuth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(expiredPrincipal));
            var expiredService = new UserService(mockExpiredAuth.Object, new HrContext(_employees, _teams, null!), new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!), sessionService: sessionService);

            Assert.Null(await expiredService.GetEmployeeAsync());
        }

        [Fact]
        public async Task GetEmployeeAsync_WhenEmployeeDeleted_DoesNotReturnStaleCachedEmployee()
        {
            const string empId = "emp-deleted-1";
            _employees.Save(new Employee { Id = empId, FirstName = "Going", LastName = "Soon", IsActive = true });

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("EmployeeId", empId)], "TestCookie"));
            _mockAuth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(principal));

            Assert.NotNull(await _service.GetEmployeeAsync());

            _employees.Delete(empId);
            Assert.Null(await _service.GetEmployeeAsync());
        }

        [Fact]
        public void ProvisionOrSyncOidcUser_GrantsAdminOnlyWhenEmployeeRepositoryIsCompletelyEmpty()
        {
            // First ever employee on an empty server receives IsAdmin = true
            var firstResult = _service.ProvisionOrSyncOidcUser("sub-first-ever", "First Admin", "first@example.com");
            Assert.NotNull(firstResult.Employee);
            Assert.True(firstResult.Employee!.IsAdmin);

            // Second employee receives IsAdmin = false
            var secondResult = _service.ProvisionOrSyncOidcUser("sub-second", "Second User", "second@example.com");
            Assert.NotNull(secondResult.Employee);
            Assert.False(secondResult.Employee!.IsAdmin);

            // Even if existing admin loses IsAdmin flag leaving zero admins on a populated server,
            // a new first-time OIDC user must NOT be escalated to IsAdmin
            firstResult.Employee.IsAdmin = false;
            _employees.Save(firstResult.Employee);

            var thirdResult = _service.ProvisionOrSyncOidcUser("sub-third-zero-admins", "Third User", "third@example.com");
            Assert.NotNull(thirdResult.Employee);
            Assert.False(thirdResult.Employee!.IsAdmin);
        }

        [Fact]
        public void IsSoleActiveAdmin_And_SetUserActiveState_ProtectLastActiveAdminInvariant()
        {
            var admin1 = new Employee { Id = "emp-sole-admin-1", FirstName = "Sole", LastName = "Admin", IsActive = true, IsAdmin = true };
            var regular = new Employee { Id = "emp-sole-reg-1", FirstName = "Regular", LastName = "User", IsActive = true, IsAdmin = false };
            _employees.Save(admin1);
            _employees.Save(regular);

            Assert.True(UserService.IsSoleActiveAdmin(_employees, admin1.Id));
            Assert.False(UserService.IsSoleActiveAdmin(_employees, regular.Id));

            // Cannot deactivate the sole active administrator
            Assert.Throws<InvalidOperationException>(() => _service.SetUserActiveState(admin1.Id, isActive: false));
            Assert.True(_employees.GetById(admin1.Id)!.IsActive);

            // Adding a second active admin allows deactivating admin1
            var admin2 = new Employee { Id = "emp-sole-admin-2", FirstName = "Second", LastName = "Admin", IsActive = true, IsAdmin = true };
            _employees.Save(admin2);

            Assert.False(UserService.IsSoleActiveAdmin(_employees, admin1.Id));
            _service.SetUserActiveState(admin1.Id, isActive: false);
            Assert.False(_employees.GetById(admin1.Id)!.IsActive);
            Assert.True(UserService.IsSoleActiveAdmin(_employees, admin2.Id));
        }

        [Fact]
        public void ChatModerator_CannotModerateDelegatedAdmins_OrSanctionedPeerModerators()
        {
            var globalAdmin = new Employee { Id = "emp-ga-1", FirstName = "Global", LastName = "Admin", IsActive = true, IsAdmin = true };
            var modActor = new Employee { Id = "emp-mod-a", FirstName = "Mod", LastName = "One", IsActive = true, Permissions = [AppPermissions.Chat.Moderator] };
            var suspendedPeerMod = new Employee { Id = "emp-mod-b", FirstName = "Mod", LastName = "Two", IsActive = true, IsSuspended = true, Permissions = [AppPermissions.Chat.Moderator] };
            var bannedPeerMod = new Employee { Id = "emp-mod-c", FirstName = "Mod", LastName = "Three", IsActive = true, IsBanned = true, Permissions = [AppPermissions.Chat.Moderator] };
            var delUsersAdmin = new Employee { Id = "emp-del-u", FirstName = "Del", LastName = "Users", IsActive = true, Permissions = [AppPermissions.Admin.ManageUsers] };
            var delSettingsAdmin = new Employee { Id = "emp-del-s", FirstName = "Del", LastName = "Settings", IsActive = true, Permissions = [AppPermissions.Admin.ManageSettings] };

            _employees.Save(globalAdmin);
            _employees.Save(modActor);
            _employees.Save(suspendedPeerMod);
            _employees.Save(bannedPeerMod);
            _employees.Save(delUsersAdmin);
            _employees.Save(delSettingsAdmin);

            Assert.False(UserService.CanModerateUserTarget(modActor, suspendedPeerMod));
            Assert.False(UserService.CanModerateUserTarget(modActor, bannedPeerMod));
            Assert.False(UserService.CanModerateUserTarget(modActor, delUsersAdmin));
            Assert.False(UserService.CanModerateUserTarget(modActor, delSettingsAdmin));

            Assert.True(UserService.CanModerateUserTarget(globalAdmin, suspendedPeerMod));
            Assert.True(UserService.CanModerateUserTarget(globalAdmin, delUsersAdmin));

            Assert.Equal("FORBIDDEN_TARGET", _service.ToggleModerationSuspension(modActor.Id, suspendedPeerMod.Id).Code);
            Assert.Equal("FORBIDDEN_TARGET", _service.ToggleModerationBan(modActor.Id, bannedPeerMod.Id).Code);
            Assert.Equal("FORBIDDEN_TARGET", _service.ToggleModerationBan(modActor.Id, delUsersAdmin.Id).Code);
            Assert.Equal("FORBIDDEN_TARGET", _service.ToggleModerationSuspension(modActor.Id, delSettingsAdmin.Id).Code);
            Assert.True(_employees.GetById(suspendedPeerMod.Id)!.IsSuspended);
            Assert.True(_employees.GetById(bannedPeerMod.Id)!.IsBanned);
            Assert.False(_employees.GetById(delUsersAdmin.Id)!.IsBanned);
        }

        [Fact]
        public void DelegatedAdmin_CannotGrantOrPropagateAdminPermissions_AndSiloManagersAreProtectedFromModerators()
        {
            var delegateAdmin = new Employee
            {
                Id = "emp-del-perm",
                FirstName = "Delegate",
                LastName = "Manager",
                IsActive = true,
                Permissions = [AppPermissions.Admin.ManageSettings, AppPermissions.Admin.ManageUsers, AppPermissions.Chat.Use]
            };

            var filtered = UserService.FilterAllowedPermissions(
                delegateAdmin,
                [AppPermissions.Admin.ManageSettings, AppPermissions.Admin.ManageUsers, AppPermissions.Chat.Use]);
            Assert.DoesNotContain(AppPermissions.Admin.ManageSettings, filtered);
            Assert.DoesNotContain(AppPermissions.Admin.ManageUsers, filtered);
            Assert.Contains(AppPermissions.Chat.Use, filtered);

            var adminTierGroup = new PermissionGroup
            {
                Id = "pg-admin-tier",
                Name = "Settings Delegates",
                Permissions = [AppPermissions.Admin.ManageSettings, AppPermissions.Chat.Use]
            };
            Assert.False(UserService.CanAssignPermissionGroup(delegateAdmin, adminTierGroup));

            var modActor = new Employee { Id = "emp-mod-silo", FirstName = "Mod", LastName = "User", IsActive = true, Permissions = [AppPermissions.Chat.Moderator] };
            var globalSiloMgr = new Employee { Id = "emp-silo-all", FirstName = "Silo", LastName = "Global", IsActive = true, Permissions = [AppPermissions.Silos.ManageAll] };
            var localSiloMgr = new Employee { Id = "emp-silo-mgr", FirstName = "Silo", LastName = "Local", IsActive = true };

            Assert.True(UserService.IsProtectedModerationTarget(globalSiloMgr));
            Assert.False(UserService.CanModerateUserTarget(modActor, globalSiloMgr));

            var silosRepo = new SiloRepository(_persistence, _config);
            silosRepo.Save(new Silo { Id = "silo-protected", Name = "Family", MemberIds = [localSiloMgr.Id], ManagerIds = [localSiloMgr.Id] });
            Assert.True(UserService.IsProtectedModerationTarget(localSiloMgr, silosRepo));
            Assert.False(UserService.CanModerateUserTarget(modActor, localSiloMgr, silosRepo));
        }

        [Fact]
        public async Task UpdateEmployeePermissionGroupsAsync_GlobalAdmin_AssignsMultipleRolesAndPersistsToDisk()
        {
            var profile = _companyProfiles.GetOrCreate();
            profile.PermissionGroups =
            [
                new PermissionGroup { Id = "role-member", Name = "Member", Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] },
                new PermissionGroup { Id = "role-mod", Name = "Moderator", Permissions = [AppPermissions.Chat.Moderator] }
            ];
            _companyProfiles.Save(profile);

            var admin = new Employee { Id = "emp-admin-roles", FirstName = "Sophie", LastName = "Martin", IsActive = true, IsAdmin = true };
            var target = new Employee { Id = "emp-target-roles", FirstName = "Alex", LastName = "Tremblay", IsActive = true, Permissions = [AppPermissions.Silos.Request] };
            _employees.Save(admin);
            _employees.Save(target);

            var result = await _service.UpdateEmployeePermissionGroupsAsync(admin, target.Id, ["role-member", "role-mod", "role-nonexistent"]);

            Assert.True(result.IsSuccess);
            Assert.NotNull(result.Value);
            Assert.Equal(["role-member", "role-mod"], result.Value!.PermissionGroupIds);
            Assert.Equal(2, result.Value.PermissionGroups.Count);

            // Verify persisted on disk across repository reload
            _persistence.FlushAll();
            var reloadedRepo = new EmployeeRepository(_persistence, _config);
            var reloaded = reloadedRepo.GetById(target.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(["role-member", "role-mod"], reloaded!.PermissionGroupIds);
            Assert.Equal([AppPermissions.Silos.Request], reloaded.Permissions);
        }

        [Fact]
        public async Task UpdateEmployeePermissionGroupsAsync_EnforcesManageUsersAndAntiEscalation()
        {
            var profile = _companyProfiles.GetOrCreate();
            profile.PermissionGroups =
            [
                new PermissionGroup { Id = "role-basic", Name = "Basic", Permissions = [AppPermissions.Chat.Use] },
                new PermissionGroup { Id = "role-calendar", Name = "Calendar", Permissions = [AppPermissions.Calendar.View] },
                new PermissionGroup { Id = "role-admin-tier", Name = "Settings Admin", Permissions = [AppPermissions.Admin.ManageSettings, AppPermissions.Chat.Use] }
            ];
            _companyProfiles.Save(profile);

            var admin = new Employee { Id = "emp-global-admin", FirstName = "Sophie", LastName = "Martin", IsActive = true, IsAdmin = true };
            var settingsOnlyCaller = new Employee { Id = "emp-settings-only", FirstName = "Settings", LastName = "Only", IsActive = true, Permissions = [AppPermissions.Admin.ManageSettings] };
            var delegatedManager = new Employee { Id = "emp-delegate-mgr", FirstName = "Alex", LastName = "Manager", IsActive = true, Permissions = [AppPermissions.Admin.ManageUsers, AppPermissions.Chat.Use] };
            var member = new Employee { Id = "emp-member-del", FirstName = "Sam", LastName = "Taylor", IsActive = true, PermissionGroupIds = ["role-admin-tier"] };

            _employees.Save(admin);
            _employees.Save(settingsOnlyCaller);
            _employees.Save(delegatedManager);
            _employees.Save(member);

            // Caller with ManageSettings only (no ManageUsers) is rejected
            var noManageUsers = await _service.UpdateEmployeePermissionGroupsAsync(settingsOnlyCaller, member.Id, ["role-basic"]);
            Assert.False(noManageUsers.IsSuccess);
            Assert.Equal("ACCESS_DENIED", noManageUsers.Code);

            // Delegate cannot modify Global Admin account
            var adminTarget = await _service.UpdateEmployeePermissionGroupsAsync(delegatedManager, admin.Id, ["role-basic"]);
            Assert.False(adminTarget.IsSuccess);
            Assert.Equal("FORBIDDEN_TARGET", adminTarget.Code);

            // Global Admin target rejects role assignment (admins implicitly hold all permissions)
            var adminSelfRole = await _service.UpdateEmployeePermissionGroupsAsync(admin, admin.Id, ["role-basic"]);
            Assert.False(adminSelfRole.IsSuccess);
            Assert.Equal("ADMIN_TARGET", adminSelfRole.Code);

            // Delegate can assign role-basic (holds Chat.Use), cannot assign role-calendar (lacks Calendar.View),
            // and cannot strip the existing higher-privilege role-admin-tier already held by the member
            var delegatedResult = await _service.UpdateEmployeePermissionGroupsAsync(delegatedManager, member.Id, ["role-basic", "role-calendar"]);
            Assert.True(delegatedResult.IsSuccess);
            Assert.Contains("role-admin-tier", delegatedResult.Value!.PermissionGroupIds);
            Assert.Contains("role-basic", delegatedResult.Value.PermissionGroupIds);
            Assert.DoesNotContain("role-calendar", delegatedResult.Value.PermissionGroupIds);
        }

        [Fact]
        public async Task SaveEmployeeDialogChangesAsync_BlocksSoleAdminDemotion_AndStripsAdminElevationForDelegates()
        {
            var profile = _companyProfiles.GetOrCreate();
            profile.PermissionGroups =
            [
                new PermissionGroup { Id = "role-chat", Name = "Chat", Permissions = [AppPermissions.Chat.Use] }
            ];
            _companyProfiles.Save(profile);

            var soleAdmin = new Employee { Id = "emp-sole-admin", FirstName = "Sophie", LastName = "Martin", IsActive = true, IsAdmin = true };
            var delegateMgr = new Employee { Id = "emp-del-save", FirstName = "Alex", LastName = "Manager", IsActive = true, Permissions = [AppPermissions.Admin.ManageUsers, AppPermissions.Chat.Use] };
            var member = new Employee { Id = "emp-member-save", FirstName = "Jordan", LastName = "Lee", IsActive = true };

            _employees.Save(soleAdmin);
            _employees.Save(delegateMgr);
            _employees.Save(member);

            var adminSnapshot = _employees.GetById(soleAdmin.Id)!;
            var demotedAdmin = new Employee
            {
                Id = soleAdmin.Id,
                FirstName = soleAdmin.FirstName,
                LastName = soleAdmin.LastName,
                IsActive = true,
                IsAdmin = false
            };

            var soleAdminRes = await _service.SaveEmployeeDialogChangesAsync(soleAdmin, adminSnapshot, demotedAdmin);
            Assert.False(soleAdminRes.IsSuccess);
            Assert.Equal("SOLE_ACTIVE_ADMIN", soleAdminRes.Code);
            Assert.True(_employees.GetById(soleAdmin.Id)!.IsAdmin);

            var memberSnapshot = _employees.GetById(member.Id)!;
            var escalatedMember = new Employee
            {
                Id = member.Id,
                FirstName = member.FirstName,
                LastName = member.LastName,
                IsActive = true,
                IsAdmin = true,
                Permissions = [AppPermissions.Admin.ManageSettings, AppPermissions.Chat.Use],
                PermissionGroupIds = ["role-chat"]
            };

            var delegateRes = await _service.SaveEmployeeDialogChangesAsync(delegateMgr, memberSnapshot, escalatedMember);
            Assert.True(delegateRes.IsSuccess);
            Assert.False(delegateRes.Value!.IsAdmin);
            Assert.DoesNotContain(AppPermissions.Admin.ManageSettings, delegateRes.Value.Permissions);
            Assert.Contains(AppPermissions.Chat.Use, delegateRes.Value.Permissions);
            Assert.Equal(["role-chat"], delegateRes.Value.PermissionGroupIds);
        }

        [Fact]
        public void GetCustomDirectPermissions_ExcludesInheritedRolePermissionsAndAdmins()
        {
            var groups = new List<PermissionGroup>
            {
                new() { Id = "role-member", Name = "Member", Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] }
            };

            var member = new Employee
            {
                Id = "emp-custom",
                IsActive = true,
                PermissionGroupIds = ["role-member"],
                Permissions = [AppPermissions.Chat.Use, AppPermissions.Silos.Request, AppPermissions.Albums.View]
            };

            var custom = UserService.GetCustomDirectPermissions(member, groups);
            Assert.Equal(2, custom.Count);
            Assert.Contains(AppPermissions.Silos.Request, custom);
            Assert.Contains(AppPermissions.Albums.View, custom);
            Assert.DoesNotContain(AppPermissions.Chat.Use, custom);

            var admin = new Employee { Id = "emp-admin-custom", IsActive = true, IsAdmin = true, Permissions = [AppPermissions.Silos.Request] };
            Assert.Empty(UserService.GetCustomDirectPermissions(admin, groups));
        }

        [Fact]
        public async Task ReactivatingSiloLessUser_AssignsConfiguredDefaultSilo_AndRespectsNoneSetting()
        {
            var silos = new SiloRepository(_persistence, _config);
            var hrCtx = new HrContext(_employees, _teams, null!);
            var coreCtx = new CoreContext(_companyProfiles, _openIdAccounts, null!, null!, null!, null!, null, null, silos);
            var service = new UserService(_mockAuth.Object, hrCtx, coreCtx);

            var admin = new Employee { Id = "emp-react-admin", FirstName = "Alex", LastName = "Admin", IsActive = true, IsAdmin = true };
            var inactiveViaToggle = new Employee { Id = "emp-react-1", FirstName = "Sam", LastName = "One", IsActive = false };
            var inactiveViaDialog = new Employee { Id = "emp-react-2", FirstName = "Pat", LastName = "Two", IsActive = false };
            var inactiveNoneDefault = new Employee { Id = "emp-react-3", FirstName = "Lee", LastName = "Three", IsActive = false };
            _employees.Save(admin);
            _employees.Save(inactiveViaToggle);
            _employees.Save(inactiveViaDialog);
            _employees.Save(inactiveNoneDefault);

            var defaultSilo = new Silo
            {
                Id = SiloConstants.DefaultSiloId,
                Name = "Default",
                IsDefault = true,
                MemberIds = [admin.Id]
            };
            silos.Save(defaultSilo);

            // 1. SetUserActiveState(true) adds silo-less user to default silo
            service.SetUserActiveState(inactiveViaToggle.Id, isActive: true);
            Assert.Contains(inactiveViaToggle.Id, silos.GetById(SiloConstants.DefaultSiloId)!.MemberIds);

            // 2. SaveEmployeeDialogChangesAsync reactivation adds silo-less user to default silo
            var snapshot = new Employee { Id = inactiveViaDialog.Id, FirstName = "Pat", LastName = "Two", IsActive = false };
            var updated = new Employee { Id = inactiveViaDialog.Id, FirstName = "Pat", LastName = "Two", IsActive = true };
            var saveRes = await service.SaveEmployeeDialogChangesAsync(admin, snapshot, updated);
            Assert.True(saveRes.IsSuccess);
            Assert.Contains(inactiveViaDialog.Id, silos.GetById(SiloConstants.DefaultSiloId)!.MemberIds);

            // 3. When DefaultSiloId is explicitly "" ("None"), reactivation leaves user unassigned
            var profile = _companyProfiles.GetOrCreate();
            profile.DefaultSiloId = "";
            _companyProfiles.Save(profile);

            service.SetUserActiveState(inactiveNoneDefault.Id, isActive: true);
            Assert.DoesNotContain(inactiveNoneDefault.Id, silos.GetById(SiloConstants.DefaultSiloId)!.MemberIds);
        }
    }
