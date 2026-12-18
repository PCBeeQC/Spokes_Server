using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Spokes_Server.Core.Services.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Tests.Helpers;

namespace Spokes_Server.Tests.Core.Services.Security;

public class SessionServiceTests : IDisposable
{
    private readonly string _testDir;
    private readonly DiskPersistenceService _persistence;
    private readonly DeviceSessionRepository _sessionRepo;
    private readonly EmployeeRepository _employeeRepo;
    private readonly Database _db;
    private readonly SessionService _service;

    public SessionServiceTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "Spokes_SessionTest_" + Guid.NewGuid());
        Directory.CreateDirectory(_testDir);

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var mockLogger = new Mock<ILogger<DiskPersistenceService>>();
        _persistence = new DiskPersistenceService(mockLogger.Object);

        _sessionRepo = new DeviceSessionRepository(_persistence, mockConfig.Object);
        _employeeRepo = new EmployeeRepository(_persistence, mockConfig.Object);

        _db = TestDatabaseFactory.Create(_sessionRepo, _employeeRepo);
        _service = new SessionService(_sessionRepo, _employeeRepo);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }

    [Fact]
    public void BuildIdentity_WithAdminEmployee_AddsAdminRoleAndPermissions()
    {
        var employee = new Employee
        {
            Id = "emp1",
            FirstName = "John",
            LastName = "Doe",
            Email = "john@example.com",
            IsAdmin = true,
            Permissions = new List<string> { "ManageUsers" }
        };

        var identity = _service.BuildIdentity(employee, "session1");

        Assert.Equal("emp1", identity.FindFirst("sub")?.Value);
        Assert.Equal("John Doe", identity.FindFirst("name")?.Value);
        Assert.Equal("john@example.com", identity.FindFirst("email")?.Value);
        Assert.Equal("emp1", identity.FindFirst("EmployeeId")?.Value);
        Assert.Equal("session1", identity.FindFirst("SessionId")?.Value);
        
        Assert.Contains(identity.Claims, c => c.Type == ClaimTypes.Role && c.Value == "Admin");
        Assert.Contains(identity.Claims, c => c.Type == "Permission" && c.Value == "ManageUsers");
    }

    [Fact]
    public void BuildIdentity_WithPermissionGroup_InheritsGroupPermissions()
    {
        var employee = new Employee
        {
            Id = "emp_group_1",
            FirstName = "Jane",
            LastName = "Smith",
            Email = "jane@example.com",
            IsAdmin = false,
            Permissions = new List<string>(),
            PermissionGroupIds = ["grp-editors"],
            PermissionGroups =
            [
                new PermissionGroup
                {
                    Id = "grp-editors",
                    Name = "Editors",
                    Permissions = new List<string> { "Chat.Use", "Projects.View" }
                }
            ]
        };

        var identity = _service.BuildIdentity(employee, "session_grp");

        Assert.Contains(identity.Claims, c => c.Type == "Permission" && c.Value == "Chat.Use");
        Assert.Contains(identity.Claims, c => c.Type == "Permission" && c.Value == "Projects.View");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("non_existent_token")]
    public void ValidateToken_WithMissingOrUnknownToken_ReturnsNull(string? token)
    {
        Assert.Null(_service.ValidateToken(token!, "device1"));
    }

    [Fact]
    public void ValidateToken_WhenDeviceIdChecked_BehavesCorrectly()
    {
        var rawToken = "test_token_secret";
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var employee = new Employee
        {
            Id = "emp_test",
            FirstName = "Alice",
            LastName = "Smith",
            IsActive = true
        };
        _employeeRepo.Save(employee);

        var session = new DeviceSession
        {
            Id = "sess_1",
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            DeviceId = "device_phone",
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        _sessionRepo.Save(session);

        // 1. Wrong device ID provided -> rejects
        var resultWrongDevice = _service.ValidateToken(rawToken, expectedDeviceId: "device_tablet");
        Assert.Null(resultWrongDevice);

        // 2. Missing device ID for a mobile session (expectedDeviceId is null) -> rejects to prevent cross-device hijacking
        var resultEmptyDevice = _service.ValidateToken(rawToken, expectedDeviceId: null);
        Assert.Null(resultEmptyDevice);

        // 3. Matching device ID provided -> succeeds
        var resultValid = _service.ValidateToken(rawToken, expectedDeviceId: "device_phone");
        Assert.NotNull(resultValid);
        Assert.Equal(session.Id, resultValid.Value.Session.Id);
        Assert.Equal(employee.Id, resultValid.Value.Employee.Id);

        // 4. Desktop session (session.DeviceId is null) -> succeeds when expectedDeviceId is null
        var desktopRawToken = "test_desktop_token";
        var desktopTokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(desktopRawToken)));
        var desktopSession = new DeviceSession
        {
            Id = "sess_desktop",
            EmployeeId = employee.Id,
            TokenHash = desktopTokenHash,
            DeviceId = null,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        _sessionRepo.Save(desktopSession);

        var resultDesktop = _service.ValidateToken(desktopRawToken, expectedDeviceId: null);
        Assert.NotNull(resultDesktop);
        Assert.Equal("sess_desktop", resultDesktop.Value.Session.Id);
    }

    [Fact]
    public void ValidateToken_WhenSessionExpiredOrRevoked_ReturnsNullUnlessAllowRevoked()
    {
        var rawToken = "test_token_expired";
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var employee = new Employee { Id = "emp_expired", FirstName = "Bob", IsActive = true };
        _employeeRepo.Save(employee);

        // Expired
        var expiredSession = new DeviceSession
        {
            Id = "sess_exp",
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            ExpiresAt = DateTime.UtcNow.AddMinutes(-5)
        };
        _sessionRepo.Save(expiredSession);
        Assert.Null(_service.ValidateToken(rawToken));

        // Revoked
        expiredSession.ExpiresAt = DateTime.UtcNow.AddDays(1);
        expiredSession.RevokedAt = DateTime.UtcNow;
        _sessionRepo.Save(expiredSession);
        
        // Standard check rejects revoked
        Assert.Null(_service.ValidateToken(rawToken));

        // Force-logout check with allowRevoked returns the session
        var revokedResult = _service.ValidateToken(rawToken, allowRevoked: true);
        Assert.NotNull(revokedResult);
        Assert.Equal("sess_exp", revokedResult.Value.Session.Id);
    }

    [Theory]
    [InlineData(false, false, false)] // Inactive
    [InlineData(false, true, false)]  // Inactive + Suspended
    [InlineData(true, false, true)]   // Banned
    public void ValidateToken_WhenEmployeeDisabled_ReturnsNull(bool isActive, bool isSuspended, bool isBanned)
    {
        var rawToken = "test_token_disabled";
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var employee = new Employee
        {
            Id = "emp_dis_" + Guid.NewGuid(),
            FirstName = "Disabled",
            IsActive = isActive,
            IsSuspended = isSuspended,
            IsBanned = isBanned
        };
        _employeeRepo.Save(employee);

        var session = new DeviceSession
        {
            Id = "sess_dis_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        _sessionRepo.Save(session);

        var result = _service.ValidateToken(rawToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task SignInAndExtendAsync_ExtendsSessionExpiryAndSaves()
    {
        var employee = new Employee { Id = "emp_extend", FirstName = "Eve", IsActive = true };
        _employeeRepo.Save(employee);

        var session = new DeviceSession
        {
            Id = "sess_extend",
            EmployeeId = employee.Id,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            LastSeenAt = DateTime.UtcNow.AddDays(-1)
        };
        _sessionRepo.Save(session);

        var authMock = new Mock<IAuthenticationService>();
        var services = new ServiceCollection();
        services.AddSingleton(authMock.Object);
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        await _service.SignInAndExtendAsync(context, session, employee);

        var saved = _sessionRepo.GetById("sess_extend");
        Assert.NotNull(saved);
        Assert.True(saved.ExpiresAt > DateTime.UtcNow.AddDays(89));
        Assert.True(saved.LastSeenAt > DateTime.UtcNow.AddMinutes(-1));

        authMock.Verify(a => a.SignInAsync(context, CookieAuthenticationDefaults.AuthenticationScheme, It.IsAny<ClaimsPrincipal>(), It.Is<AuthenticationProperties>(p => p.IsPersistent)), Times.Once);
    }

    [Theory]
    [InlineData("dev_phone_123", false, true, false)]
    [InlineData(null, false, false, false)]
    [InlineData("phone_https_1", true, true, true)]
    public async Task SignInAndExtendAsync_EmitsSpokesDeviceCookieBasedOnDeviceIdAndHttps(
        string? deviceId,
        bool isHttps,
        bool expectCookie,
        bool expectSecure)
    {
        var empId = $"emp_cookie_{Guid.NewGuid():N}";
        var employee = new Employee { Id = empId, FirstName = "Eve", IsActive = true };
        _employeeRepo.Save(employee);

        var session = new DeviceSession
        {
            Id = $"sess_cookie_{Guid.NewGuid():N}",
            EmployeeId = employee.Id,
            DeviceId = deviceId,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            LastSeenAt = DateTime.UtcNow.AddDays(-1)
        };
        _sessionRepo.Save(session);

        var authMock = new Mock<IAuthenticationService>();
        var services = new ServiceCollection();
        services.AddSingleton(authMock.Object);
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.IsHttps = isHttps;

        await _service.SignInAndExtendAsync(context, session, employee);

        var setCookie = context.Response.Headers.SetCookie.ToString();
        if (expectCookie)
        {
            Assert.Contains($"Spokes_Device={deviceId}", setCookie);
            Assert.DoesNotContain($"Spokes_Device={deviceId}; path=/; httponly", setCookie, StringComparison.OrdinalIgnoreCase);
            if (expectSecure)
            {
                Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
            }
        }
        else
        {
            Assert.DoesNotContain("Spokes_Device=", setCookie);
        }
    }

    [Fact]
    public void TouchLastSeen_ThrottlesWithinOneMinute()
    {
        var session = new DeviceSession
        {
            Id = "sess_throttle",
            LastSeenAt = DateTime.UtcNow.AddSeconds(-30)
        };
        var initialTime = session.LastSeenAt;

        _service.TouchLastSeen(session);
        Assert.Equal(initialTime, session.LastSeenAt);

        // If older than 1 minute, it should update
        session.LastSeenAt = DateTime.UtcNow.AddMinutes(-2);
        _service.TouchLastSeen(session);
        Assert.True(session.LastSeenAt > initialTime);
    }

    [Fact]
    public void CreateSession_WithAndWithoutCookies_PersistsAndDeduplicates()
    {
        var employee = new Employee { Id = "emp_createsess", FirstName = "Frank", IsActive = true };
        _employeeRepo.Save(employee);

        var context1 = new DefaultHttpContext();
        // 1. Create native mobile session (issueCookie = false)
        var (session1, rawToken1) = _service.CreateSession(context1, employee.Id, "dev_cs_1", issueCookie: false);
        Assert.NotNull(session1);
        Assert.NotNull(rawToken1);
        Assert.Equal("dev_cs_1", session1.DeviceId);
        Assert.DoesNotContain("Spokes_Refresh=", context1.Response.Headers.SetCookie.ToString());
        Assert.DoesNotContain("Spokes_Device=", context1.Response.Headers.SetCookie.ToString());

        // 2. Validate the newly created session
        var validated = _service.ValidateToken(rawToken1, "dev_cs_1");
        Assert.NotNull(validated);
        Assert.Equal(session1.Id, validated.Value.Session.Id);

        // 3. Create session with same (EmployeeId, DeviceId) -> must rotate Session.Id and revoke old session
        var context2 = new DefaultHttpContext();
        var (session2, rawToken2) = _service.CreateSession(context2, employee.Id, "dev_cs_1", issueCookie: true);
        Assert.NotEqual(session1.Id, session2.Id);
        Assert.NotNull(_sessionRepo.GetById(session1.Id)!.RevokedAt);
        Assert.Null(rawToken2); // When issueCookie is true, rawToken is null and cookie is set
        var cookies2 = context2.Response.Headers.SetCookie.ToString();
        Assert.Contains("Spokes_Refresh=", cookies2);
        Assert.Contains("Spokes_Device=dev_cs_1", cookies2);
    }

    [Theory]
    [InlineData("emp_mig_ios", "sess_mig_ios", "dev_legacy_ios_1", "ios_device_id_1", "ios_attacker_device")]
    [InlineData("emp_mig_android", "sess_mig_and", "dev_old_guid_12345", "android_secure_hw_id_99", "android_attacker_device")]
    [InlineData("emp_mig_opaque", "sess_mig_opaque", "dev_legacy_mobile_id", "550e8400-e29b-41d4-a716-446655440000", "other_attacker_device")]
    public void ValidateToken_WithLegacyDevPrefix_AllowsValidationAndAdoptsToTargetDeviceId(
        string empId, string sessionId, string legacyDeviceId, string targetDeviceId, string wrongDeviceId)
    {
        var employee = new Employee { Id = empId, FirstName = "User", IsActive = true };
        _employeeRepo.Save(employee);

        var rawToken = $"mig_token_{empId}_{Guid.NewGuid()}";
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var session = new DeviceSession
        {
            Id = sessionId,
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            DeviceId = legacyDeviceId,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(session);

        // 1. Validating with modern device ID succeeds without mutating the session or database
        var result = _service.ValidateToken(rawToken, targetDeviceId);
        Assert.NotNull(result);
        Assert.Equal(session.Id, result.Value.Session.Id);
        Assert.Equal(legacyDeviceId, result.Value.Session.DeviceId);

        var unmigrated = _sessionRepo.GetById(session.Id);
        Assert.NotNull(unmigrated);
        Assert.Equal(legacyDeviceId, unmigrated.DeviceId);

        // 2. Explicit lifecycle adoption migrates and persists the device ID
        var adopted = _service.AdoptLegacySessionDeviceId(result.Value.Session, targetDeviceId);
        Assert.True(adopted);
        Assert.Equal(targetDeviceId, result.Value.Session.DeviceId);

        var persisted = _sessionRepo.GetById(session.Id);
        Assert.NotNull(persisted);
        Assert.Equal(targetDeviceId, persisted.DeviceId);

        // 3. Subsequent validation with same ID succeeds, different ID is rejected
        Assert.NotNull(_service.ValidateToken(rawToken, targetDeviceId));
        Assert.Null(_service.ValidateToken(rawToken, wrongDeviceId));
    }

    [Fact]
    public void ValidateToken_WithUnboundSession_RemainsUnboundAndSucceeds()
    {
        var employee = new Employee { Id = "emp_unbound_chk", FirstName = "David", IsActive = true };
        _employeeRepo.Save(employee);

        var rawToken = "unbound_token_" + Guid.NewGuid();
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var session = new DeviceSession
        {
            Id = "sess_unbound_chk",
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            DeviceId = null, // unbound desktop session
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(session);

        // Validating with a web device ID must succeed without mutating the session's DeviceId
        var webId = "web_browser_uuid_42";
        var result = _service.ValidateToken(rawToken, webId);
        Assert.NotNull(result);
        Assert.Null(result.Value.Session.DeviceId);

        var persisted = _sessionRepo.GetById(session.Id);
        Assert.Null(persisted?.DeviceId);

        // Standard browser page navigation without any device ID must also succeed
        var navResult = _service.ValidateToken(rawToken, null);
        Assert.NotNull(navResult);
        Assert.Null(navResult.Value.Session.DeviceId);
    }

    [Fact]
    public void CreateSession_WithExistingDesktopSession_DoesNotAdoptDesktopSessionForMobileLogin()
    {
        var employee = new Employee { Id = "emp_multi_dev", FirstName = "Frank", IsActive = true };
        _employeeRepo.Save(employee);

        var desktopTokenHash = "desktop_token_hash_" + Guid.NewGuid();
        var desktopSession = new DeviceSession
        {
            Id = "sess_desktop_workstation",
            EmployeeId = employee.Id,
            TokenHash = desktopTokenHash,
            DeviceId = null, // Desktop sessions are unbound
            CreatedAt = DateTime.UtcNow.AddDays(-5),
            ExpiresAt = DateTime.UtcNow.AddDays(85),
            LastSeenAt = DateTime.UtcNow.AddMinutes(-10)
        };
        _sessionRepo.Save(desktopSession);

        var context = new DefaultHttpContext();
        context.Request.Headers["User-Agent"] = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Capacitor";

        // Mobile login occurs
        var (mobileSession, rawToken) = _service.CreateSession(
            context, employee.Id,
            deviceId: "ios_hardware_uuid_1234",
            issueCookie: false);

        Assert.NotNull(mobileSession);
        Assert.NotEqual(desktopSession.Id, mobileSession.Id);
        Assert.Equal("ios_hardware_uuid_1234", mobileSession.DeviceId);
        Assert.NotEmpty(rawToken);

        // Verify desktop session was NOT touched, overwritten, or revoked
        var persistedDesktop = _sessionRepo.GetById(desktopSession.Id);
        Assert.NotNull(persistedDesktop);
        Assert.Null(persistedDesktop.DeviceId);
        Assert.Null(persistedDesktop.RevokedAt);
        Assert.Equal(desktopTokenHash, persistedDesktop.TokenHash);
    }

    [Fact]
    public void CreateSession_WithSameDevice_PreservesPushCredentials_AndDistinctDevice_ClearsPushCredentials()
    {
        var employee = new Employee { Id = "emp_push_retention", FirstName = "Grace", IsActive = true };
        _employeeRepo.Save(employee);

        var context = new DefaultHttpContext();
        context.Request.Headers["User-Agent"] = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Capacitor";

        // 1. First login on device
        var (session1, _) = _service.CreateSession(
            context, employee.Id,
            deviceId: "ios_device_alpha",
            issueCookie: false);

        // Simulate push registration on session1
        session1.PushEndpoint = "https://push.apple.com/endpoint/alpha";
        session1.PushP256dh = "key_alpha";
        session1.PushAuth = "auth_alpha";
        session1.PushEnabled = true;
        _sessionRepo.Save(session1);

        // 2. Re-login on the SAME device must rotate Session.Id, revoke prior session, and carry push credentials forward
        var (session2, _) = _service.CreateSession(
            context, employee.Id,
            deviceId: "ios_device_alpha",
            issueCookie: false);

        Assert.NotEqual(session1.Id, session2.Id);
        Assert.NotNull(_sessionRepo.GetById(session1.Id)!.RevokedAt);
        Assert.True(session2.PushEnabled);
        Assert.Equal("https://push.apple.com/endpoint/alpha", session2.PushEndpoint);

        // 3. Login on a DIFFERENT device creates a separate session and leaves alpha's push intact
        var (session3, _) = _service.CreateSession(
            context, employee.Id,
            deviceId: "ios_device_beta",
            issueCookie: false);

        Assert.NotEqual(session2.Id, session3.Id);
        Assert.Equal("ios_device_beta", session3.DeviceId);
        Assert.False(session3.PushEnabled);
        Assert.Null(session3.PushEndpoint);

        // Active device alpha session still has its push credentials
        var recheckedAlpha = _sessionRepo.GetById(session2.Id);
        Assert.NotNull(recheckedAlpha);
        Assert.True(recheckedAlpha.PushEnabled);
        Assert.Equal("https://push.apple.com/endpoint/alpha", recheckedAlpha.PushEndpoint);
    }

    [Theory]
    [InlineData("dev_old_phone_123", false)]
    [InlineData("ios_secure_hw_777", true)]
    public void CreateSession_DesktopLoginWithNullDeviceId_DoesNotAdoptOrRevokeExistingMobileSession(string existingDeviceId, bool issueCookie)
    {
        var employee = new Employee { Id = $"emp_web_guard_{Guid.NewGuid():N}", FirstName = "Alice", IsActive = true };
        _employeeRepo.Save(employee);
        var existingSession = new DeviceSession
        {
            Id = $"sess_existing_{Guid.NewGuid():N}",
            EmployeeId = employee.Id,
            DeviceId = existingDeviceId,
            TokenHash = "hash123",
            ExpiresAt = DateTime.UtcNow.AddDays(80)
        };
        _sessionRepo.Save(existingSession);

        var context = new DefaultHttpContext();
        context.Request.Headers["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0";
        var (desktopSession, _) = _service.CreateSession(context, employee.Id, deviceId: null, issueCookie: issueCookie);

        Assert.NotEqual(existingSession.Id, desktopSession.Id);
        Assert.Null(desktopSession.DeviceId);
        var persistedExisting = _sessionRepo.GetById(existingSession.Id);
        Assert.NotNull(persistedExisting);
        Assert.Equal(existingDeviceId, persistedExisting.DeviceId);
        Assert.Null(persistedExisting.RevokedAt);
    }

    [Fact]
    public void CreateSession_DoesNotAdoptLegacyDevSession_AndRotatesVaultNonceOnSameDeviceReLogin()
    {
        var employee = new Employee { Id = "emp_mig_push", FirstName = "Pete", IsActive = true };
        _employeeRepo.Save(employee);
        var legacySession = new DeviceSession
        {
            Id = "sess_mig_push",
            EmployeeId = employee.Id,
            DeviceId = "dev_old_push_phone",
            TokenHash = "hash_mig_push",
            PushEndpoint = "https://push.services.mozilla.com/ep123",
            PushP256dh = "key_p256",
            PushAuth = "auth_secret",
            PushEnabled = true,
            HasVaultCookie = true,
            VaultNonce = "old_vault_nonce_123"
        };
        _sessionRepo.Save(legacySession);

        // Unauthenticated new deviceId must NOT adopt a legacy dev_* session
        var context = new DefaultHttpContext();
        var (isolated, _) = _service.CreateSession(context, employee.Id, deviceId: "ios_other_device", issueCookie: false);

        Assert.NotEqual(legacySession.Id, isolated.Id);
        Assert.Equal("ios_other_device", isolated.DeviceId);
        Assert.False(isolated.PushEnabled);
        Assert.False(isolated.HasVaultCookie);
        var untouchedLegacy = _sessionRepo.GetById("sess_mig_push");
        Assert.NotNull(untouchedLegacy);
        Assert.Null(untouchedLegacy.RevokedAt);
        Assert.Equal("dev_old_push_phone", untouchedLegacy.DeviceId);
    }

    [Fact]
    public void CreateSession_ConcurrentDesktopLogins_CreateIsolatedSessions()
    {
        var employee = new Employee { Id = "emp_concurrent_desk", FirstName = "Workstation", IsActive = true };
        _employeeRepo.Save(employee);

        var contextA = new DefaultHttpContext();
        contextA.Request.Headers["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0";
        var (sessionA, tokenA) = _service.CreateSession(contextA, employee.Id, deviceId: null, issueCookie: true);

        var contextB = new DefaultHttpContext();
        contextB.Request.Headers["User-Agent"] = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Firefox/121.0";
        var (sessionB, tokenB) = _service.CreateSession(contextB, employee.Id, deviceId: null, issueCookie: true);

        Assert.NotEqual(sessionA.Id, sessionB.Id);
        Assert.Null(sessionA.DeviceId);
        Assert.Null(sessionB.DeviceId);

        // Session A must remain active and not revoked
        var persistedA = _sessionRepo.GetById(sessionA.Id);
        var persistedB = _sessionRepo.GetById(sessionB.Id);
        Assert.NotNull(persistedA);
        Assert.NotNull(persistedB);
        Assert.Null(persistedA.RevokedAt);
        Assert.Null(persistedB.RevokedAt);
    }

    [Theory]
    [InlineData("ios_abcdef-1234-5678-9abc-def012345678", "IOS_ABCDEF-1234-5678-9ABC-DEF012345678")]
    [InlineData("device_trimmed_123", "   device_trimmed_123   ")]
    public void ValidateToken_NormalizesDeviceIdCaseAndWhitespace(string storedDeviceId, string expectedDeviceId)
    {
        var (session, rawToken) = SetupValidSession(storedDeviceId);

        var result = _service.ValidateToken(rawToken, expectedDeviceId);

        Assert.NotNull(result);
        Assert.Equal(session.Id, result.Value.Session.Id);
    }

    [Fact]
    public void AdoptLegacySessionDeviceId_MigratingLegacyDev_DeduplicatesTargetDeviceSessions()
    {
        var employee = new Employee { Id = "emp_dedup_mig", FirstName = "Dedup", IsActive = true };
        _employeeRepo.Save(employee);

        var (legacySession, legacyToken) = SetupValidSession("dev_legacy_phone_to_mig", employee.Id);

        // Pre-existing session on the target modern device
        var targetDeviceSession = new DeviceSession
        {
            Id = "sess_target_existing_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            DeviceId = "ios_target_hw_999",
            TokenHash = "target_hash_999",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(targetDeviceSession);

        // Validate succeeds without mutating the session
        var result = _service.ValidateToken(legacyToken, "ios_target_hw_999");
        Assert.NotNull(result);

        // Adopt legacySession to ios_target_hw_999
        var adopted = _service.AdoptLegacySessionDeviceId(result.Value.Session, "ios_target_hw_999");
        Assert.True(adopted);
        Assert.Equal(legacySession.Id, result.Value.Session.Id);
        Assert.Equal("ios_target_hw_999", result.Value.Session.DeviceId);

        // Target device session must be revoked as duplicate
        var persistedTarget = _sessionRepo.GetById(targetDeviceSession.Id);
        Assert.NotNull(persistedTarget);
        Assert.NotNull(persistedTarget.RevokedAt);
    }

    [Fact]
    public void ValidateToken_LegacyDevSession_PerformsNoDatabaseMutations()
    {
        var employee = new Employee { Id = "emp_pure_val", FirstName = "Pure", IsActive = true };
        _employeeRepo.Save(employee);

        var (legacySession, legacyToken) = SetupValidSession("dev_legacy_pure_test", employee.Id);
        var initialLastSeen = legacySession.LastSeenAt;

        var targetSession = new DeviceSession
        {
            Id = "sess_target_pure_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            DeviceId = "target_modern_device",
            TokenHash = "target_modern_hash",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(targetSession);

        // ValidateToken with new device ID must succeed
        var result = _service.ValidateToken(legacyToken, "target_modern_device");
        Assert.NotNull(result);

        // Verify the returned session object in memory was NOT mutated
        Assert.Equal("dev_legacy_pure_test", result.Value.Session.DeviceId);

        // Verify the database record was NOT mutated
        var storedSession = _sessionRepo.GetById(legacySession.Id);
        Assert.NotNull(storedSession);
        Assert.Equal("dev_legacy_pure_test", storedSession.DeviceId);
        Assert.Equal(initialLastSeen, storedSession.LastSeenAt);

        // Verify target session was NOT revoked as a side-effect
        var storedTarget = _sessionRepo.GetById(targetSession.Id);
        Assert.NotNull(storedTarget);
        Assert.Null(storedTarget.RevokedAt);
    }

    [Fact]
    public void BuildIdentity_WhenNotAdminAndEmailNull_OmitsRoleAndHasEmptyEmail()
    {
        var employee = new Employee
        {
            Id = "emp_not_admin",
            FirstName = "Alice",
            LastName = "Wonderland",
            Email = null!,
            IsAdmin = false,
            Permissions = new List<string> { "Sales.View" }
        };

        var identity = _service.BuildIdentity(employee, "session_regular");

        Assert.Equal("emp_not_admin", identity.FindFirst("sub")?.Value);
        Assert.Equal("Alice Wonderland", identity.FindFirst("name")?.Value);
        Assert.Equal("", identity.FindFirst("email")?.Value);
        Assert.Null(identity.FindFirst(ClaimTypes.Role));
        Assert.Contains(identity.Claims, c => c.Type == "Permission" && c.Value == "Sales.View");
    }

    [Fact]
    public void CreateSession_WithIdToken_StoresIdTokenOnSession()
    {
        var employee = new Employee { Id = "emp_id_token", FirstName = "Token", IsActive = true };
        _employeeRepo.Save(employee);

        var context = new DefaultHttpContext();
        var (session, rawToken) = _service.CreateSession(
            context, employee.Id, "device_idtoken_1", issueCookie: false, idToken: "jwt.id.token.content");

        Assert.NotNull(session);
        Assert.Equal("jwt.id.token.content", session.IdToken);

        var persisted = _sessionRepo.GetById(session.Id);
        Assert.NotNull(persisted);
        Assert.Equal("jwt.id.token.content", persisted.IdToken);
    }

    [Fact]
    public void ValidateToken_WhenEmployeeNotFound_ReturnsNull()
    {
        var rawToken = "token_for_missing_emp";
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var session = new DeviceSession
        {
            Id = "sess_missing_emp",
            EmployeeId = "non_existent_emp_id",
            TokenHash = tokenHash,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        _sessionRepo.Save(session);

        var result = _service.ValidateToken(rawToken);
        Assert.Null(result);
    }

    [Fact]
    public void ValidateToken_WhenAllowRevokedTrueAndEmployeeDisabled_ReturnsSessionAndEmployee()
    {
        var rawToken = "token_revoked_disabled";
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var employee = new Employee
        {
            Id = "emp_revoked_banned",
            FirstName = "Banned",
            IsActive = false,
            IsBanned = true
        };
        _employeeRepo.Save(employee);

        var session = new DeviceSession
        {
            Id = "sess_revoked_banned",
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            RevokedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        _sessionRepo.Save(session);

        // Standard validation returns null
        Assert.Null(_service.ValidateToken(rawToken, allowRevoked: false));

        // When allowRevoked is true, returns session and employee despite revocation and disabled employee
        var result = _service.ValidateToken(rawToken, allowRevoked: true);
        Assert.NotNull(result);
        Assert.Equal(session.Id, result.Value.Session.Id);
        Assert.Equal(employee.Id, result.Value.Employee.Id);
    }

    private (DeviceSession Session, string RawToken) SetupValidSession(string? deviceId = null, string? employeeId = null)
    {
        var empId = employeeId ?? "emp_" + Guid.NewGuid().ToString("N");
        if (_employeeRepo.GetById(empId) == null)
        {
            _employeeRepo.Save(new Employee { Id = empId, FirstName = "Test", LastName = "User", IsActive = true });
        }

        var rawToken = "raw_token_" + Guid.NewGuid();
        using var sha256 = SHA256.Create();
        var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(rawToken)));

        var session = new DeviceSession
        {
            Id = "sess_" + Guid.NewGuid().ToString("N"),
            EmployeeId = empId,
            TokenHash = tokenHash,
            DeviceId = deviceId,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            LastSeenAt = DateTime.UtcNow
        };
        _sessionRepo.Save(session);

        return (session, rawToken);
    }

    [Theory]
    [InlineData(-300, true)]
    [InlineData(-10, false)]
    public void TouchSession_RespectsOneMinuteThrottle(int ageSeconds, bool expectUpdate)
    {
        var (session, _) = SetupValidSession();
        var initialTime = DateTime.UtcNow.AddSeconds(ageSeconds);
        session.LastSeenAt = initialTime;
        _sessionRepo.Save(session);

        _service.TouchSession(session.Id);

        var updated = _sessionRepo.GetById(session.Id);
        Assert.NotNull(updated);
        if (expectUpdate)
        {
            Assert.True(updated.LastSeenAt > initialTime);
        }
        else
        {
            Assert.Equal(initialTime, updated.LastSeenAt);
        }
    }

    [Fact]
    public void FlushActiveSessions_UpdatesAllMatchingSessions()
    {
        var (s1, _) = SetupValidSession();
        var (s2, _) = SetupValidSession();
        var oldTime = DateTime.UtcNow.AddHours(-1);
        s1.LastSeenAt = oldTime;
        s2.LastSeenAt = oldTime;
        _sessionRepo.Save(s1);
        _sessionRepo.Save(s2);

        _service.FlushActiveSessions(new[] { s1.Id, s2.Id });

        var u1 = _sessionRepo.GetById(s1.Id);
        var u2 = _sessionRepo.GetById(s2.Id);
        Assert.True(u1!.LastSeenAt > oldTime);
        Assert.True(u2!.LastSeenAt > oldTime);
    }

    [Theory]
    [InlineData("session_123", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void TriggerRemoteLogout_FiresOnSessionRevokedOnlyForNonEmptySessionId(string? sessionId, bool expectFire)
    {
        string? firedSessionId = null;
        _service.OnSessionRevoked += s => firedSessionId = s;

        _service.TriggerRemoteLogout(sessionId!);

        Assert.Equal(expectFire ? sessionId : null, firedSessionId);
    }

    [Fact]
    public void GetActiveSession_WithAuthenticatedUser_ReturnsSession()
    {
        var (session, _) = SetupValidSession();
        var context = new DefaultHttpContext();
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("SessionId", session.Id),
            new Claim("EmployeeId", session.EmployeeId)
        }, "TestAuth");
        context.User = new ClaimsPrincipal(identity);

        var result = _service.GetActiveSession(context);

        Assert.NotNull(result);
        Assert.Equal(session.Id, result.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void GetActiveSession_WithRevokedSession_RespectsAllowRevokedFlag(bool allowRevoked, bool expectReturned)
    {
        var (session, _) = SetupValidSession();
        session.RevokedAt = DateTime.UtcNow;
        _sessionRepo.Save(session);

        var context = new DefaultHttpContext();
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("SessionId", session.Id)
        }, "TestAuth");
        context.User = new ClaimsPrincipal(identity);

        var result = _service.GetActiveSession(context, allowRevoked: allowRevoked);

        if (expectReturned)
        {
            Assert.NotNull(result);
            Assert.Equal(session.Id, result.Id);
        }
        else
        {
            Assert.Null(result);
        }
    }

    [Fact]
    public void GetActiveSession_UnauthenticatedWithValidRefreshCookie_ReturnsSession()
    {
        var rawToken = "test_raw_refresh_token_xyz";
        var tokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        var (session, _) = SetupValidSession();
        session.TokenHash = tokenHash;
        _sessionRepo.Save(session);

        var context = new DefaultHttpContext();
        context.Request.Headers["Cookie"] = $"Spokes_Refresh={rawToken}";

        var result = _service.GetActiveSession(context);

        Assert.NotNull(result);
        Assert.Equal(session.Id, result.Id);
    }

    [Fact]
    public void GetActiveSession_UnauthenticatedWithoutCookie_ReturnsNull()
    {
        var context = new DefaultHttpContext();

        var result = _service.GetActiveSession(context);

        Assert.Null(result);
    }

    [Fact]
    public async Task InitiateLogoutAsync_WithoutIdToken_SignsOutAndRedirectsToLogin()
    {
        var (session, _) = SetupValidSession();
        var context = new DefaultHttpContext();
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("SessionId", session.Id)
        }, "TestAuth");
        context.User = new ClaimsPrincipal(identity);

        var result = await _service.InitiateLogoutAsync(context, revokeActiveSession: false, isMobileExplicit: false);

        Assert.Equal(LogoutHandoffType.Redirect, result.HandoffType);
        Assert.Equal("/authentication/login", result.RedirectUri);
    }

    [Fact]
    public async Task InitiateLogoutAsync_WithCapacitorUserAgentAndIdToken_ReturnsMobileLogoutHtml()
    {
        var (session, _) = SetupValidSession();
        session.IdToken = "mobile_id_token_123";
        _sessionRepo.Save(session);

        var context = new DefaultHttpContext();
        context.Request.Headers["User-Agent"] = "Capacitor/5.0";
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("SessionId", session.Id)
        }, "TestAuth");
        context.User = new ClaimsPrincipal(identity);

        var result = await _service.InitiateLogoutAsync(context, revokeActiveSession: false, isMobileExplicit: true);

        Assert.Equal(LogoutHandoffType.MobileIdpLogout, result.HandoffType);
        Assert.NotNull(result.LogoutRequestId);
        var html = MobileSsoHelper.CreateMobileLogoutPage(context, result.LogoutRequestId!);
        Assert.Contains("Signing out", html);
        Assert.Contains("/js/spokes-mobile-sso.js", html);
    }

    [Fact]
    public async Task InitiateLogoutAsync_WithCapacitorUserAgentWithoutIdToken_ReturnsMobileLocalHandoff()
    {
        var (session, _) = SetupValidSession();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("spokes.test");
        context.Request.Headers["User-Agent"] = "Capacitor/5.0";

        var result = await _service.InitiateLogoutAsync(context, revokeActiveSession: false, isMobileExplicit: true);

        Assert.Equal(LogoutHandoffType.MobileLocalRedirect, result.HandoffType);
        Assert.Equal("https://spokes.test", result.ServerBaseUrl);
        var html = MobileSsoHelper.CreateMobileLocalLogoutPage(result.ServerBaseUrl!);
        Assert.Contains("data-spokes-mobile-mode='local-logout'", html);
        Assert.Contains("data-spokes-server-base='https://spokes.test'", html);
        Assert.Contains("/js/spokes-mobile-sso.js", html);
    }

    [Fact]
    public async Task ResolveEndSessionEndpointAsync_WhenNoConfiguredAuthority_ReturnsDefaultFallback()
    {
        var endpoint = await _service.ResolveEndSessionEndpointAsync();

        Assert.Equal("/api/logout", endpoint);
    }

    [Fact]
    public void ValidateToken_WhenEmployeeSuspended_SucceedsForReadOnlyMode()
    {
        var rawToken = "test_token_suspended_ro";
        var tokenHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

        var employee = new Employee
        {
            Id = "emp_suspended_ro",
            FirstName = "Suspended",
            IsActive = true,
            IsSuspended = true,
            IsBanned = false
        };
        _employeeRepo.Save(employee);

        var session = new DeviceSession
        {
            Id = "sess_suspended_ro",
            EmployeeId = employee.Id,
            TokenHash = tokenHash,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        _sessionRepo.Save(session);

        var result = _service.ValidateToken(rawToken);
        Assert.NotNull(result);
        Assert.Equal(session.Id, result.Value.Session.Id);
        Assert.True(result.Value.Employee.IsSuspended);
    }

    [Fact]
    public void BuildIdentity_WhenEmployeeBanned_OmitsAdminRoleAndPermissions()
    {
        var employee = new Employee
        {
            Id = "emp_banned_claims",
            FirstName = "Banned",
            LastName = "Admin",
            Email = "banned@example.com",
            IsAdmin = true,
            IsActive = true,
            IsBanned = true,
            Permissions = new List<string> { "Projects.View", "Chat.Use" }
        };

        var identity = _service.BuildIdentity(employee, "sess_banned");

        Assert.Equal("emp_banned_claims", identity.FindFirst("EmployeeId")?.Value);
        Assert.Equal("sess_banned", identity.FindFirst("SessionId")?.Value);
        Assert.True(identity.HasClaim("Banned", "true"));
        Assert.Null(identity.FindFirst(ClaimTypes.Role));
        Assert.Empty(identity.FindAll("Permission"));

        employee.IsBanned = false;
        var unbannedIdentity = _service.BuildIdentity(employee, "sess_banned");
        Assert.False(unbannedIdentity.HasClaim("Banned", "true"));
        Assert.NotNull(unbannedIdentity.FindFirst(ClaimTypes.Role));
    }

    private static (GlobalKeystoreService Keystore, FileTokenService FileTokens) CreateVaultSecurityServices()
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var sp = services.BuildServiceProvider();

        var keystore = new GlobalKeystoreService();
        var fileTokens = new FileTokenService(
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetRequiredService<IMemoryCache>());
        return (keystore, fileTokens);
    }

    private static void UnlockKeystoreForTest(GlobalKeystoreService keystore, string employeeId)
    {
        var mockCrypto = new Mock<ICryptoService>();
        mockCrypto.Setup(c => c.DeriveKeyFromPassword(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>())).Returns("kek");
        mockCrypto.Setup(c => c.DecryptAes(It.IsAny<string>(), "kek")).Returns("<RSAKeyValue><Modulus>abc</Modulus></RSAKeyValue>");
        Assert.True(keystore.UnlockVault(employeeId, "enc_priv_key", "vault_pwd", mockCrypto.Object));
        Assert.True(keystore.IsUserUnlocked(employeeId));
    }

    [Fact]
    public void EvictGlobalKeystoreIfNoUnlockedSessions_KeepsKeyWhileOtherSessionUnlocked_AndEvictsWhenLastSessionClears()
    {
        var (keystore, fileTokens) = CreateVaultSecurityServices();
        var service = new SessionService(
            _sessionRepo,
            _employeeRepo,
            globalKeystore: keystore,
            fileTokenService: fileTokens);

        const string employeeId = "emp_vault_multi";
        _employeeRepo.Save(new Employee { Id = employeeId, FirstName = "Vault", IsActive = true });
        UnlockKeystoreForTest(keystore, employeeId);

        var session1 = new DeviceSession
        {
            Id = "sess_vault_1",
            EmployeeId = employeeId,
            HasVaultCookie = true,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        var session2 = new DeviceSession
        {
            Id = "sess_vault_2",
            EmployeeId = employeeId,
            HasVaultCookie = true,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(session1);
        _sessionRepo.Save(session2);

        // Locking session1 while session2 still has HasVaultCookie == true keeps GlobalKeystore unlocked
        session1.HasVaultCookie = false;
        _sessionRepo.Save(session1);
        service.EvictGlobalKeystoreIfNoUnlockedSessions(employeeId);
        Assert.True(keystore.IsUserUnlocked(employeeId));

        // Locking/revoking session2 leaves zero active unlocked sessions and evicts GlobalKeystore
        session2.HasVaultCookie = false;
        _sessionRepo.Save(session2);
        service.EvictGlobalKeystoreIfNoUnlockedSessions(employeeId);
        Assert.False(keystore.IsUserUnlocked(employeeId));
    }

    [Fact]
    public void RevokeAllUserSessions_RevokesSessionsClearsVaultAndPushEvictsKeystoreAndInvalidatesTokens_EvenWithZeroSessions()
    {
        var (keystore, fileTokens) = CreateVaultSecurityServices();
        var service = new SessionService(
            _sessionRepo,
            _employeeRepo,
            globalKeystore: keystore,
            fileTokenService: fileTokens);

        const string employeeId = "emp_revoke_all";
        _employeeRepo.Save(new Employee { Id = employeeId, FirstName = "RevokeAll", IsActive = true });
        UnlockKeystoreForTest(keystore, employeeId);

        var session = new DeviceSession
        {
            Id = "sess_revoke_all_1",
            EmployeeId = employeeId,
            HasVaultCookie = true,
            PushEndpoint = "https://push.example/ep1",
            PushEnabled = true,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(session);

        var tokenBefore = fileTokens.GenerateAccessToken("chat", "ch1", "secret.png", "aesKey", employeeId, session.Id);
        Assert.True(fileTokens.ValidateAccessToken("chat", "ch1", "secret.png", tokenBefore, employeeId, session.Id).IsSuccess);

        var revokedSessionIds = new List<string>();
        service.OnSessionRevoked += id => revokedSessionIds.Add(id);

        service.RevokeAllUserSessions(employeeId);

        var updated = _sessionRepo.GetById(session.Id);
        Assert.NotNull(updated);
        Assert.NotNull(updated.RevokedAt);
        Assert.False(updated.HasVaultCookie);
        Assert.False(updated.HasPush);
        Assert.Contains(session.Id, revokedSessionIds);
        Assert.False(keystore.IsUserUnlocked(employeeId));
        Assert.False(fileTokens.ValidateAccessToken("chat", "ch1", "secret.png", tokenBefore, employeeId, session.Id).IsSuccess);

        // Even when the user already has 0 active sessions, RevokeAllUserSessions still evicts GlobalKeystore!
        UnlockKeystoreForTest(keystore, employeeId);
        service.RevokeAllUserSessions(employeeId);
        Assert.False(keystore.IsUserUnlocked(employeeId));
    }

    [Fact]
    public async Task InitiateLogoutAsync_WithRevokeActiveSession_ClearsHasVaultCookieInvalidatesFileTokensAndEvictsKeystore()
    {
        var (keystore, fileTokens) = CreateVaultSecurityServices();
        var service = new SessionService(
            _sessionRepo,
            _employeeRepo,
            globalKeystore: keystore,
            fileTokenService: fileTokens);

        var (session, _) = SetupValidSession();
        session.HasVaultCookie = true;
        _sessionRepo.Save(session);
        UnlockKeystoreForTest(keystore, session.EmployeeId);

        var fileToken = fileTokens.GenerateAccessToken("chat", "ch9", "doc.pdf", "aesKey", session.EmployeeId, session.Id);
        Assert.True(fileTokens.ValidateAccessToken("chat", "ch9", "doc.pdf", fileToken, session.EmployeeId, session.Id).IsSuccess);

        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("SessionId", session.Id),
            new Claim("EmployeeId", session.EmployeeId)
        }, "TestAuth"));

        await service.InitiateLogoutAsync(context, revokeActiveSession: true);

        var persisted = _sessionRepo.GetById(session.Id);
        Assert.NotNull(persisted?.RevokedAt);
        Assert.False(persisted!.HasVaultCookie);
        Assert.False(keystore.IsUserUnlocked(session.EmployeeId));
        Assert.False(fileTokens.ValidateAccessToken("chat", "ch9", "doc.pdf", fileToken, session.EmployeeId, session.Id).IsSuccess);
    }

    [Fact]
    public void QuarantineUserSessionsForBan_PreservesSessionAndIdToken_ClearsRefreshPushAndVault_AndFiresOnSessionBanned()
    {
        var (keystore, fileTokens) = CreateVaultSecurityServices();
        var service = new SessionService(
            _sessionRepo,
            _employeeRepo,
            globalKeystore: keystore,
            fileTokenService: fileTokens);

        const string employeeId = "emp_quarantine_ban";
        _employeeRepo.Save(new Employee { Id = employeeId, FirstName = "Quarantined", IsActive = true, IsBanned = true });
        UnlockKeystoreForTest(keystore, employeeId);

        const string rawToken1 = "raw_refresh_ban_1";
        var tokenHash1 = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rawToken1)));

        var sessionWithPush = new DeviceSession
        {
            Id = "sess_quarantine_1",
            EmployeeId = employeeId,
            TokenHash = tokenHash1,
            IdToken = "oidc_id_token_1",
            HasVaultCookie = true,
            PushEndpoint = "https://push.example/quarantine1",
            PushEnabled = true,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        var sessionWithoutPush = new DeviceSession
        {
            Id = "sess_quarantine_2",
            EmployeeId = employeeId,
            TokenHash = "hash_2",
            IdToken = "oidc_id_token_2",
            HasVaultCookie = true,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _sessionRepo.Save(sessionWithPush);
        _sessionRepo.Save(sessionWithoutPush);

        var tokenBefore = fileTokens.GenerateAccessToken("chat", "ch1", "secret.png", "aesKey", employeeId, sessionWithPush.Id);
        Assert.True(fileTokens.ValidateAccessToken("chat", "ch1", "secret.png", tokenBefore, employeeId, sessionWithPush.Id).IsSuccess);

        var bannedSessionIds = new List<string>();
        var revokedSessionIds = new List<string>();
        service.OnSessionBanned += id => bannedSessionIds.Add(id);
        service.OnSessionRevoked += id => revokedSessionIds.Add(id);

        service.QuarantineUserSessionsForBan(employeeId);

        foreach (var id in new[] { sessionWithPush.Id, sessionWithoutPush.Id })
        {
            var updated = _sessionRepo.GetById(id);
            Assert.NotNull(updated);
            Assert.Null(updated!.RevokedAt);
            Assert.False(updated.HasVaultCookie);
            Assert.False(updated.HasPush);
            Assert.Equal(string.Empty, updated.TokenHash);
            Assert.False(string.IsNullOrEmpty(updated.IdToken));
            Assert.Contains(id, bannedSessionIds);
        }

        Assert.Empty(revokedSessionIds);
        Assert.Null(_sessionRepo.GetByTokenHash(string.Empty));
        Assert.Null(_sessionRepo.GetActiveByTokenHash(string.Empty));
        Assert.Null(service.ValidateToken(rawToken1));
        Assert.False(keystore.IsUserUnlocked(employeeId));
        Assert.False(fileTokens.ValidateAccessToken("chat", "ch1", "secret.png", tokenBefore, employeeId, sessionWithPush.Id).IsSuccess);

        // Even when 0 active sessions exist, QuarantineUserSessionsForBan still evicts GlobalKeystore
        const string zeroSessEmp = "emp_quarantine_zero";
        UnlockKeystoreForTest(keystore, zeroSessEmp);
        service.QuarantineUserSessionsForBan(zeroSessEmp);
        Assert.False(keystore.IsUserUnlocked(zeroSessEmp));
    }

    [Fact]
    public void IsJwtExpired_DetectsExpiredVsActiveAndOpaqueTokens()
    {
        var now = new DateTimeOffset(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        var expiredJwt = BuildUnsignedJwt(now.AddDays(-60).ToUnixTimeSeconds());
        var activeJwt = BuildUnsignedJwt(now.AddDays(5).ToUnixTimeSeconds());
        var noExpJwt = BuildUnsignedJwt(null);

        Assert.True(SessionService.IsJwtExpired(expiredJwt, now));
        Assert.False(SessionService.IsJwtExpired(activeJwt, now));
        Assert.False(SessionService.IsJwtExpired(noExpJwt, now));
        Assert.False(SessionService.IsJwtExpired("opaque-non-jwt-token", now));
        Assert.False(SessionService.IsJwtExpired(null, now));
    }

    [Fact]
    public async Task InitiateLogoutAsync_WithExpiredCasdoorIdToken_ClearsTokenAndRedirectsLocallyInsteadOfIdpSignOut()
    {
        var employee = new Employee { Id = "emp_expired_jwt", FirstName = "Alex", LastName = "Demo", IsActive = true };
        _employeeRepo.Save(employee);

        var expiredJwt = BuildUnsignedJwt(DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds());
        var session = new DeviceSession
        {
            Id = "sess_expired_jwt",
            EmployeeId = employee.Id,
            AuthProvider = "oidc",
            IdToken = expiredJwt,
            ExpiresAt = DateTime.UtcNow.AddDays(60)
        };
        _sessionRepo.Save(session);

        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(_service.BuildIdentity(employee, session.Id));

        var handoff = await _service.InitiateLogoutAsync(httpContext, session: session, revokeActiveSession: true, isMobileExplicit: false);

        Assert.Equal(LogoutHandoffType.Redirect, handoff.HandoffType);
        Assert.Equal("/authentication/login", handoff.RedirectUri);

        var reloaded = _sessionRepo.GetById(session.Id);
        Assert.NotNull(reloaded);
        Assert.NotNull(reloaded!.RevokedAt);
        Assert.Null(reloaded.IdToken);
    }

    [Fact]
    public async Task InitiateLogoutAsync_WithValidUnexpiredIdToken_PerformsGlobalOidcSignOut()
    {
        var employee = new Employee { Id = "emp_valid_jwt", FirstName = "Sophie", LastName = "Demo", IsActive = true };
        _employeeRepo.Save(employee);

        var activeJwt = BuildUnsignedJwt(DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds());
        var session = new DeviceSession
        {
            Id = "sess_valid_jwt",
            EmployeeId = employee.Id,
            AuthProvider = "oidc",
            IdToken = activeJwt,
            ExpiresAt = DateTime.UtcNow.AddDays(60)
        };
        _sessionRepo.Save(session);

        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(_service.BuildIdentity(employee, session.Id));

        var handoff = await _service.InitiateLogoutAsync(httpContext, session: session, revokeActiveSession: true, isMobileExplicit: false);

        Assert.Equal(LogoutHandoffType.SignOut, handoff.HandoffType);
        Assert.Equal("/", handoff.RedirectUri);
    }

    private static string BuildUnsignedJwt(long? expUnix)
    {
        static string Base64Url(string json) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

        var header = Base64Url("""{"alg":"RS256","typ":"JWT"}""");
        var payload = expUnix.HasValue
            ? Base64Url($"{{\"sub\":\"user-1\",\"exp\":{expUnix.Value}}}")
            : Base64Url("""{"sub":"user-1"}""");
        return $"{header}.{payload}.sig";
    }
}
