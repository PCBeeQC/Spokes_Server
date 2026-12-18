using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;
using System;
using Microsoft.Extensions.DependencyInjection;

namespace Spokes_Server.Tests.Integration;

public class SpokesTestWebApplicationFactory : WebApplicationFactory<Program>
{
    public string TempDbPath { get; }

    public SpokesTestWebApplicationFactory()
    {
        TempDbPath = Path.Combine(Path.GetTempPath(), "Spokes_Integration_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempDbPath);

        // Initialize minimal config to bypass setup middleware
        var settingsDir = Path.Combine(TempDbPath, "Settings");
        Directory.CreateDirectory(settingsDir);
        File.WriteAllText(Path.Combine(settingsDir, "system_config.json"), "{\"IsSetupComplete\": true}");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("DataPath", TempDbPath);
        builder.UseSetting("SPOKES_MASTER_PASSWORD", "TestMasterPassword123!");
        builder.ConfigureAppConfiguration((context, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "DataPath", TempDbPath },
                { "SPOKES_MASTER_PASSWORD", "TestMasterPassword123!" }
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        catch (ObjectDisposedException)
        {
            // Ignore if underlying host components were already disposed concurrently
        }

        if (Directory.Exists(TempDbPath))
        {
            try
            {
                Directory.Delete(TempDbPath, true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Cleanup error: {ex.Message}");
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if underlying host components were already disposed concurrently
        }

        if (Directory.Exists(TempDbPath))
        {
            try
            {
                Directory.Delete(TempDbPath, true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Cleanup error: {ex.Message}");
            }
        }
    }
}

[Collection("IntegrationTests")]
public class BasicRoutingTests : IClassFixture<SpokesTestWebApplicationFactory>
{
    private readonly SpokesTestWebApplicationFactory _factory;

    public BasicRoutingTests(SpokesTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task AnonymousEndpoint_ReturnsSuccess()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var robotsResponse = await client.GetAsync("/robots.txt");
        var unauthenticatedOfflineBeacon = await client.PostAsync("/spokesapi/presence/offline?subscriptionId=test-sub-123", null);

        // Assert: /robots.txt is public, while unsigned /spokesapi/presence/offline rejects unauthenticated spoofing with 403
        Assert.Equal(HttpStatusCode.OK, robotsResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unauthenticatedOfflineBeacon.StatusCode);
    }

    [Fact]
    public async Task ProtectedEndpoint_WithoutAuth_RedirectsOrReturnsUnauthorized()
    {
        // Arrange
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // Act
        var response = await client.GetAsync("/spokesapi/push/status");

        // Assert: API routes under /spokesapi must return 401 Unauthorized, never 302 Redirect
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/spokesapi/chat/picker/gifs?q=cats")]
    [InlineData("GET", "/spokesapi/chat/picker/recents")]
    [InlineData("POST", "/spokesapi/chat/picker/recents/emoji")]
    [InlineData("POST", "/spokesapi/chat/picker/recents/gif")]
    public async Task ChatPickerApi_WithoutLogin_ReturnsUnauthorized(string method, string url)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = new StringContent("{\"emoji\":\"😀\",\"url\":\"https://media.example.test/a.gif\"}", System.Text.Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);

        // The emoji/GIF picker API (GIF search included) is for logged-in members only.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CurrentSession_StrictWithoutAuth_ReturnsNotFound()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/spokesapi/auth/current-session?strict=1");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AuthRefresh_WithInvalidToken_ReturnsUnauthorized()
    {
        var client = _factory.CreateClient();
        var content = new StringContent("{\"refreshToken\":\"invalid_token\",\"deviceId\":\"dev1\"}", System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/spokesapi/auth/refresh", content);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"refreshToken\":\"some_valid_or_dummy_token\"}")]
    public async Task AuthRefresh_WithMissingRequiredFields_ReturnsBadRequest(string jsonBody)
    {
        var client = _factory.CreateClient();
        var content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/spokesapi/auth/refresh", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SsoLoginAuto_WhenLoopCookiePresentOnMobile_RedirectsToMobileLoginWithNoAuto()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/sso/login/auto?returnUrl=%2Fdashboard");
        request.Headers.Add("Cookie", "Spokes_SSO_Attempt=1");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Capacitor");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/mobile-login?no_auto=1", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task SsoLoginAuto_WhenLoopCookiePresentOnWeb_RedirectsToSessionExpiredWithCookieLoopReason()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/sso/login/auto?returnUrl=%2Fdashboard");
        request.Headers.Add("Cookie", "Spokes_SSO_Attempt=1");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/session-expired?reason=cookie_loop&returnUrl=%2Fdashboard", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task RootPage_WhenUnauthenticated_DoesNotDeleteSsoAttemptLoopBreakerCookie()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", "Spokes_SSO_Attempt=1");

        var response = await client.SendAsync(request);
        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect,
            $"Expected OK or Redirect for GET /, got {response.StatusCode}");

        var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join("\n", values)
            : string.Empty;
        Assert.DoesNotContain("Spokes_SSO_Attempt=", setCookies, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/session-expired", "Session Expired")]
    [InlineData("/session-expired?reason=http_required", "HTTPS Connection Required")]
    [InlineData("/session-expired?reason=ws_auth_missing", "Real-Time Session Rejected")]
    [InlineData("/session-expired?reason=cookie_loop", "Sign-In Redirect Loop Detected")]
    [InlineData("/session-expired?reason=sso_error", "Sign-In Failed")]
    public async Task SessionExpired_WhenUnauthenticated_ReturnsStaticSsrDiagnosticHtml(string url, string expectedHeading)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.Contains("text/html", response.Content.Headers.ContentType.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("spokes-recovery-root", body);
        Assert.Contains("\"isStaticLoginRoute\":true", body);
        Assert.Contains(expectedHeading, body);
        Assert.Contains("blazor.web.js", body);
    }

    [Theory]
    [InlineData("/sounds/spokesnotif1.wav")]
    [InlineData("/sounds/channel_join.wav")]
    [InlineData("/sounds/channel_leave.wav")]
    public async Task StaticAssets_WhenUnauthenticated_DoesNotChallengeToLogin(string assetPath)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync(assetPath);

        // Assets must never be challenged with a 302 redirect to /sso/login
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            Assert.DoesNotContain("/sso/login", response.Headers.Location?.OriginalString ?? "");
        }
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/login/oauth/authorize?client_id=test&redirect_uri=https%3A%2F%2Flocalhost%2Fsignin-oidc")]
    [InlineData("/assets/index.js")]
    [InlineData("/assets/index.css")]
    [InlineData("/groups")]
    [InlineData("/sessions")]
    public async Task CasdoorV4Routes_WhenUnauthenticated_DoesNotTriggerSpokesAuthChallenge(string path)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync(path);

        // Casdoor reverse proxy route must never be challenged by Spokes cookie auth
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            Assert.DoesNotContain("/sso/login/auto", response.Headers.Location?.OriginalString ?? "");
        }
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ProtectedController_WhenUnauthenticated_RequiresAuthentication()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync("/spokesapi/backups/test.zip");

        // Protected controllers must continue to reject unauthenticated requests
        Assert.True(
            response.StatusCode == HttpStatusCode.Unauthorized ||
            (response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location?.OriginalString.Contains("/sso/login") == true),
            $"Expected 401 or redirect to login, but got {response.StatusCode}");
    }

    [Fact]
    public async Task AuthRefresh_WithValidTokenAndDevice_ReturnsOkAndSetsCookie()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        
        var rawToken = "refresh_valid_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));
        
        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_refresh_" + Guid.NewGuid(),
            FirstName = "Mobile",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_refresh_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_mobile_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient();
        var content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { refreshToken = rawToken, deviceId = "dev_mobile_1" }),
            System.Text.Encoding.UTF8,
            "application/json");

        var response = await client.PostAsync("/spokesapi/auth/refresh", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("7776000", body);
        Assert.True(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task MobileBootstrap_WithValidToken_SignsInAndSanitizesReturnUrl()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var rawToken = "bootstrap_valid_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_boot_" + Guid.NewGuid(),
            FirstName = "Boot",
            LastName = "Tester",
            IsActive = true
        };
        db.Employees.Save(employee);

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_boot_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_boot_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_boot_1"),
            new KeyValuePair<string, string>("returnUrl", "https://evil.com/phish")
        });

        var response = await client.PostAsync("/sso/login/mobile-bootstrap", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("window.location.replace('/')", html);
        Assert.True(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task ForceLogout_WhenRevoked_DoesNotReturn401FromRevocationMiddleware()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_rev_" + Guid.NewGuid(),
            FirstName = "Revoked",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_rev_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_rev_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_rev_1",
            IdToken = "test_id_token",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        // 1. Bootstrap session to obtain authentic Spokes_Session_v3 cookie
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_rev_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var cookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(cookie);

        // 2. Revoke the session in database
        session.RevokedAt = DateTime.UtcNow.AddMinutes(-1);
        db.DeviceSessions.Save(session);

        // 3. Request force-logout carrying BOTH the revoked session cookie and refresh cookie
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/force-logout?client=mobile");
        request.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}; Spokes_Refresh={rawToken}; Spokes_Device=dev_rev_1");

        var response = await client.SendAsync(request);
        // Must NOT be 401 Unauthorized from the post-auth revocation middleware
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("/js/spokes-mobile-sso.js", html);
    }

    [Fact]
    public async Task CurrentSession_StrictWithAuthenticatedSession_ReturnsOkAndSessionId()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_curr_" + Guid.NewGuid(),
            FirstName = "Current",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_curr_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_curr_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_curr_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_curr_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var cookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(cookie);

        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/current-session?strict=1");
        request.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"active\":true", json);
        Assert.Contains(session.Id, json);
    }

    [Fact]
    public async Task DeviceTokenAuth_WithValidBearerAndDeviceId_ReturnsOk()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_bearer_" + Guid.NewGuid(),
            FirstName = "Bearer",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_bearer_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_bearer_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_bearer_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        request.Headers.Add("Authorization", $"Bearer {rawToken}");
        request.Headers.Add("X-Device-Id", "dev_bearer_1");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task RevocationMiddleware_WithRevokedCookieSession_RejectsApiWith401()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_midrev_" + Guid.NewGuid(),
            FirstName = "MidRev",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_midrev_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_midrev_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_midrev_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        // 1. Bootstrap session to get cookie
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_midrev_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var cookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(cookie);

        // 2. Mark session revoked in database
        session.RevokedAt = DateTime.UtcNow;
        db.DeviceSessions.Save(session);

        // 3. Request API endpoint with the session cookie -> Post-auth revocation middleware must reject with 401
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        request.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MobileAuthExchange_WithMissingDeviceId_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                code = "dummy_code",
                codeVerifier = "dummy_verifier",
                redirectUri = "spokes://login",
                deviceId = ""
            }),
            System.Text.Encoding.UTF8,
            "application/json");

        var response = await client.PostAsync("/spokesapi/auth/mobile/exchange", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("DeviceId is required", body);
    }

    [Fact]
    public async Task CurrentSession_StrictWithOnlyRefreshCookie_ReturnsNotFound_WhileNonStrictReturnsOk()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_refreshonly_" + Guid.NewGuid(),
            FirstName = "Refresh",
            LastName = "Only",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_refreshonly_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_refreshonly_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_refr_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient();

        // 1. Strict probe with ONLY refresh token/device cookie must return 404 (bypassing refresh token fallback)
        var strictRequest = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/current-session?strict=1");
        strictRequest.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}; Spokes_Device=dev_refr_1");
        var strictResponse = await client.SendAsync(strictRequest);
        Assert.Equal(HttpStatusCode.NotFound, strictResponse.StatusCode);

        // 2. Non-strict probe with refresh token/device cookie must return 200 OK
        var normalRequest = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/current-session");
        normalRequest.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}; Spokes_Device=dev_refr_1");
        var normalResponse = await client.SendAsync(normalRequest);
        Assert.Equal(HttpStatusCode.OK, normalResponse.StatusCode);
        var normalJson = await normalResponse.Content.ReadAsStringAsync();
        Assert.Contains("\"active\":true", normalJson);
        Assert.Contains(session.Id, normalJson);
    }

    [Fact]
    public async Task ForceLogout_WithCapacitorUserAgent_ReturnsMobileLogoutHtml()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_capua_" + Guid.NewGuid(),
            FirstName = "Cap",
            LastName = "UA",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_capua_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_capua_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_capua_1",
            IdToken = "test_id_token",
            RevokedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/force-logout");
        request.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}; Spokes_Device=dev_capua_1");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (Linux; Android 14) Capacitor/1.0");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("/js/spokes-mobile-sso.js", html);
    }

    [Fact]
    public async Task OnValidatePrincipal_WhenEmployeeDeactivated_RejectsExistingCookieSession()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_deact_" + Guid.NewGuid(),
            FirstName = "Deact",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_deact_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_deact_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_deact_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        // 1. Bootstrap session to get cookie
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_deact_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var cookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(cookie);

        // 2. Confirm authenticated access works initially
        var initialReq = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        initialReq.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");
        var initialRes = await client.SendAsync(initialReq);
        Assert.Equal(HttpStatusCode.OK, initialRes.StatusCode);

        // 3. Deactivate employee in database
        employee.IsActive = false;
        db.Employees.Save(employee);

        // 4. Next request with the same cookie must be rejected by OnValidatePrincipal
        var rejectedReq = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        rejectedReq.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");
        var rejectedRes = await client.SendAsync(rejectedReq);
        Assert.Equal(HttpStatusCode.Unauthorized, rejectedRes.StatusCode);
    }

    [Fact]
    public async Task ForceLogout_WithActiveSession_RedirectsToHomeAsCsrfGuard()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_csrf_" + Guid.NewGuid(),
            FirstName = "Csrf",
            LastName = "Guard",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_csrf_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_csrf_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_csrf_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_csrf_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var cookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(cookie);

        // Access force-logout with an ACTIVE (unrevoked) session -> must bounce to "/" as CSRF guard
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/force-logout");
        request.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);

        // Assert session was NOT revoked
        var currentSession = db.DeviceSessions.GetById(session.Id);
        Assert.NotNull(currentSession);
        Assert.Null(currentSession.RevokedAt);
    }

    [Fact]
    public async Task MobileBootstrap_WithHashFragmentInReturnUrl_PreservesHashFragment()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_hash_" + Guid.NewGuid(),
            FirstName = "Hash",
            LastName = "Fragment",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_hash_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_hash_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_hash_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_hash_1"),
            new KeyValuePair<string, string>("returnUrl", "/projects#tasks")
        });

        var response = await client.PostAsync("/sso/login/mobile-bootstrap", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("window.location.replace('/projects#tasks')", html);
    }

    [Fact]
    public async Task MobileBootstrap_WithSecFetchSiteCrossSite_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/sso/login/mobile-bootstrap");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        request.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", "some_token"),
            new KeyValuePair<string, string>("deviceId", "some_device"),
            new KeyValuePair<string, string>("returnUrl", "/projects")
        });

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task OnValidatePrincipal_WithSystemRendererEmployeeId_RejectsPrincipalValidation()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        // Temporarily save an employee to allow bootstrap to issue an authentic cookie
        var tempEmp = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "system-renderer",
            FirstName = "System",
            LastName = "Renderer",
            IsActive = true
        };
        db.Employees.Save(tempEmp);

        var rawToken = "tok_sysrend_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_sysrend_" + Guid.NewGuid(),
            EmployeeId = "system-renderer",
            TokenHash = hash,
            DeviceId = "dev_sysrend_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_sysrend_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var cookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(cookie);

        // Delete the employee from db so virtual system-renderer has no employee in db.Employees
        db.Employees.Delete("system-renderer");

        // 1. A regular user session cookie claiming EmployeeId = "system-renderer" WITHOUT Spokes_InternalRenderer="true"
        // must be rejected with 401 Unauthorized (preventing ID-collision privilege spoofing).
        var forgedRequest = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/dummy-system-renderer-check");
        forgedRequest.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");
        var forgedResponse = await client.SendAsync(forgedRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, forgedResponse.StatusCode);

        // 2. Even a session carrying Spokes_InternalRenderer="true" with EmployeeId = "system-renderer"
        // must now be rejected with 401 Unauthorized (global virtual system-renderer removed under #55).
        var ticketStore = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Authentication.Cookies.ITicketStore>();
        var rendererIdentity = new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("EmployeeId", "system-renderer"),
            new System.Security.Claims.Claim("SessionId", session.Id),
            new System.Security.Claims.Claim("Spokes_InternalRenderer", "true")
        }, Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

        var rendererTicket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
            new System.Security.Claims.ClaimsPrincipal(rendererIdentity),
            new Microsoft.AspNetCore.Authentication.AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) },
            Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

        await ticketStore.RenewAsync("session-" + session.Id, rendererTicket);

        var legacyRendererRequest = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/dummy-system-renderer-check");
        legacyRendererRequest.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");
        var legacyRendererResponse = await client.SendAsync(legacyRendererRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, legacyRendererResponse.StatusCode);

        // 3. A delegated Headless Renderer session bound to a real active employee with DocumentExport scope
        // passes OnValidatePrincipal for GET (404 on dummy route), but is rejected on mutating POST (401).
        var delegatedEmp = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_rend_" + Guid.NewGuid(),
            FirstName = "Delegated",
            LastName = "Initiator",
            IsActive = true
        };
        db.Employees.Save(delegatedEmp);

        var delegatedRawToken = "tok_delrend_" + Guid.NewGuid();
        var delegatedHash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(delegatedRawToken)));
        var delegatedSession = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_delrend_" + Guid.NewGuid(),
            EmployeeId = delegatedEmp.Id,
            TokenHash = delegatedHash,
            DeviceId = "dev_delrend_1",
            DeviceName = Spokes_Server.Core.Security.SpokesInternalAuthConstants.HeadlessRendererName,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        };
        db.DeviceSessions.Save(delegatedSession);

        var delegatedClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var delegatedBootstrapRes = await delegatedClient.PostAsync("/sso/login/mobile-bootstrap", new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", delegatedRawToken),
            new KeyValuePair<string, string>("deviceId", "dev_delrend_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        }));
        var delegatedCookie = ExtractCookieValue(delegatedBootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(delegatedCookie);

        var delegatedIdentity = new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("EmployeeId", delegatedEmp.Id),
            new System.Security.Claims.Claim("SessionId", delegatedSession.Id),
            new System.Security.Claims.Claim("Spokes_InternalRenderer", "true"),
            new System.Security.Claims.Claim("RenderScope", Spokes_Server.Core.Security.SpokesInternalAuthConstants.DocumentExportScope)
        }, Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

        var delegatedTicket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
            new System.Security.Claims.ClaimsPrincipal(delegatedIdentity),
            new Microsoft.AspNetCore.Authentication.AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) },
            Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

        await ticketStore.RenewAsync("session-" + delegatedSession.Id, delegatedTicket);

        var validGetRequest = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/dummy-delegated-renderer-check");
        validGetRequest.Headers.Add("Cookie", $"Spokes_Session_v3={delegatedCookie}");
        var validGetResponse = await delegatedClient.SendAsync(validGetRequest);
        Assert.Equal(HttpStatusCode.NotFound, validGetResponse.StatusCode);

        var blockedPostRequest = new HttpRequestMessage(HttpMethod.Post, "/spokesapi/dummy-delegated-renderer-check");
        blockedPostRequest.Headers.Add("Cookie", $"Spokes_Session_v3={delegatedCookie}");
        var blockedPostResponse = await delegatedClient.SendAsync(blockedPostRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, blockedPostResponse.StatusCode);
    }

    [Fact]
    public async Task RevocationMiddleware_WithRevokedCookieSessionOnHtmlPage_RedirectsToSignOut()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var ticketStore = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Authentication.Cookies.ITicketStore>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_revhtml_" + Guid.NewGuid(),
            FirstName = "Rev",
            LastName = "Html",
            IsActive = true
        };
        db.Employees.Save(employee);

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_revhtml_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = "dummy_hash",
            RevokedAt = DateTime.UtcNow.AddMinutes(-5),
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var identity = new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("EmployeeId", employee.Id),
            new System.Security.Claims.Claim("SessionId", session.Id)
        }, Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

        var principal = new System.Security.Claims.ClaimsPrincipal(identity);
        var ticket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
            principal,
            new Microsoft.AspNetCore.Authentication.AuthenticationProperties { AllowRefresh = true },
            Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

        var sessionKey = await ticketStore.StoreAsync(ticket);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", $"Spokes_Session_v3={sessionKey}");

        var response = await client.SendAsync(request);
        // Should initiate OIDC SignOut redirect or fallback to /sso/login, never return 401 or OK
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/sso/login", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task DesktopSilentRenewal_WithValidRefreshCookieOnPageNavigation_IssuesSessionCookie()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_deskren_" + Guid.NewGuid(),
            FirstName = "Desktop",
            LastName = "Renewal",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_deskren_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_deskren_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = null, // Desktop sessions have null DeviceId
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}");

        var response = await client.SendAsync(request);
        // DeviceTokenAuthHandler authenticates and calls SignInAndExtendAsync which issues Spokes_Session_v3
        var sessionCookie = ExtractCookieValue(response, "Spokes_Session_v3");
        Assert.False(string.IsNullOrEmpty(sessionCookie), "Expected Spokes_Session_v3 cookie to be issued on desktop silent renewal");
    }

    [Fact]
    public async Task DeviceTokenAuth_ChallengeOnDesktopPage_PreservesReturnUrl()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/albums/alb-101");
        request.Headers.Add("Cookie", "Spokes_Refresh=invalid_expired_token");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.Contains("/sso/login/auto?returnUrl=", location);
        Assert.Contains("%2Falbums%2Falb-101", location);
    }

    [Fact]
    public async Task DeviceTokenAuth_WithBearerAndMissingDeviceId_ReturnsUnauthorized()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_mobmissdev_" + Guid.NewGuid(),
            FirstName = "Mob",
            LastName = "MissDev",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_mobmissdev_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_mobmissdev_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_mob_bound_1", // Session is bound to mobile device
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        request.Headers.Add("Authorization", $"Bearer {rawToken}");
        // Deliberately omit X-Device-Id and Spokes_Device cookie

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ForceLogout_OnDesktop_WhenRevoked_DeletesCookiesAndRedirectsToLogin()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_deskfl_" + Guid.NewGuid(),
            FirstName = "Desk",
            LastName = "FL",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_deskfl_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_deskfl_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            RevokedAt = DateTime.UtcNow.AddMinutes(-5),
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/auth/force-logout");
        request.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}; chat_vault_key=sample_vault_key");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0"); // Desktop browser

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/authentication/login", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task MobileSplashInterceptor_WhenCapacitorWithoutSessionCookie_ReturnsBootstrapHtml()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Capacitor");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("/sso/login/mobile-bootstrap", html);
        Assert.Contains("/js/spokes-mobile-bootstrap.js", html);
    }

    [Fact]
    public async Task MobileAuthConfig_ReturnsDiscoveryConfiguration()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/spokesapi/auth/mobile/config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("authorizationEndpoint", json);
        Assert.Contains("clientId", json);
        Assert.Contains("scope", json);
    }

    [Fact]
    public async Task SsoLoginAuto_WithValidRefreshCookie_SilentlyRenewsAndRedirectsToTarget()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_ssoauto_" + Guid.NewGuid(),
            FirstName = "Auto",
            LastName = "User",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_ssoauto_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_ssoauto_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = null, // Desktop session
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/sso/login/auto?returnUrl=%2Fdashboard");
        request.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/dashboard", response.Headers.Location?.OriginalString);
        var sessionCookie = ExtractCookieValue(response, "Spokes_Session_v3");
        Assert.False(string.IsNullOrEmpty(sessionCookie), "Expected Spokes_Session_v3 cookie to be issued by /sso/login/auto");
    }

    [Fact]
    public async Task MobileSplashInterceptor_WhenCapacitorWithSessionCookie_PassesThroughToBlazorApp()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_splpass_" + Guid.NewGuid(),
            FirstName = "Splash",
            LastName = "Pass",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_splpass_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_splpass_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_splpass_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_splpass_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", bootstrapContent);
        var sessionCookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(sessionCookie);

        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Capacitor");
        request.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");

        var response = await client.SendAsync(request);
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("/sso/login/mobile-bootstrap", html);

        // The client boot/resume logic trusts this server-rendered state instead of probing the session.
        var match = System.Text.RegularExpressions.Regex.Match(html, @"window\.__spokesSession = \{ authenticated: true, expiresAt: (\d+), userScope: ""([0-9a-f]{16})"" \|\| null, hasVaultKey: (true|false) \}");
        Assert.True(match.Success, "Expected authenticated __spokesSession in the rendered page");
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(match.Groups[1].Value));
        Assert.True(expiresAt > DateTimeOffset.UtcNow, "Expected the session expiry to be in the future");
    }

    [Fact]
    public async Task MobileLoginPage_WhenUnauthenticated_RendersUnauthenticatedSessionState()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/mobile-login");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Capacitor");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("window.__spokesSession = { authenticated: false, expiresAt: 0, userScope: \"\" || null, hasVaultKey: false }", html);
    }

    [Fact]
    public async Task MobileSplashInterceptor_WhenCapacitorWithUnauthenticatedSessionCookie_RendersBootstrapHtmlAndPreservesSessionCookie()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Capacitor");
        request.Headers.Add("Cookie", "Spokes_Session_v3=some_sliding_session_cookie");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("/sso/login/mobile-bootstrap", html);
        Assert.Contains("/js/spokes-mobile-bootstrap.js", html);

        var cookies = response.Headers.TryGetValues("Set-Cookie", out var cList)
            ? cList.ToList()
            : new List<string>();
        // Verify Spokes_Session_v3 is NOT deleted to protect sliding session cookies
        Assert.DoesNotContain(cookies, c => c.StartsWith("Spokes_Session_v3=;"));
    }

    [Fact]
    public async Task SsoLoginAuto_WithInvalidRefreshCookie_DeletesRefreshCookieAndProceedsToFallback()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/sso/login/auto?returnUrl=%2Fdashboard");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Capacitor");
        request.Headers.Add("Cookie", "Spokes_Refresh=invalid_expired_token");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/mobile-login", response.Headers.Location?.OriginalString);
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        Assert.Contains(cookies, c => c.StartsWith("Spokes_Refresh=;"));
    }

    [Fact]
    public async Task MobileAuthExchange_WithUnconfiguredAuthority_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                deviceId = "dev_test_unconf_1",
                code = "auth_code_123",
                codeVerifier = "code_verifier_123",
                redirectUri = "https://app.spokes.com/auth"
            }),
            System.Text.Encoding.UTF8,
            "application/json");

        var response = await client.PostAsync("/spokesapi/auth/mobile/exchange", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Authority not configured", body);
    }

    [Fact]
    public async Task AnonymousDesktopRequest_ToRoot_ChallengesAndRedirects()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task SsoLoginAuto_WithValidRefreshCookieAndMatchingDeviceId_SilentlyRenews()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_ssomatch_" + Guid.NewGuid(),
            FirstName = "Match",
            LastName = "Device",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_ssomatch_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_ssomatch_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_sso_match_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/sso/login/auto?returnUrl=%2Fdashboard");
        request.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}; Spokes_Device=dev_sso_match_1");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/dashboard", response.Headers.Location?.OriginalString);
        var sessionCookie = ExtractCookieValue(response, "Spokes_Session_v3");
        Assert.NotEmpty(sessionCookie);
    }

    [Fact]
    public async Task MobileBootstrap_WithLegacyDevSession_MigratesToIosDeviceIdAndSignsIn()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_mig_boot_" + Guid.NewGuid(),
            FirstName = "Migrate",
            LastName = "Bootstrap",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_mig_boot_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_mig_boot_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_legacy_session_id",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var nativeIosId = "ios_keychain_uuid_9999";
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", nativeIosId),
            new KeyValuePair<string, string>("returnUrl", "/projects")
        });

        var response = await client.PostAsync("/sso/login/mobile-bootstrap", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Verify session cookie was issued
        var sessionCookie = ExtractCookieValue(response, "Spokes_Session_v3");
        Assert.NotEmpty(sessionCookie);

        // Verify database record was migrated to native iOS ID
        var updatedSession = db.DeviceSessions.GetById(session.Id);
        Assert.NotNull(updatedSession);
        Assert.Equal(nativeIosId, updatedSession.DeviceId);
    }

    [Theory]
    [InlineData("ios_keychain_uuid_8888")]
    [InlineData("android_secure_uuid_5678")]
    public async Task AuthRefresh_WithLegacyDevSession_MigratesToModernDeviceId(string targetDeviceId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_refresh_mig_" + Guid.NewGuid(),
            FirstName = "Refresh",
            LastName = "Migrate",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_refresh_mig_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_refresh_mig_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_legacy_refresh_id",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var requestJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            refreshToken = rawToken,
            deviceId = targetDeviceId
        });
        var content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/spokesapi/auth/refresh", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEmpty(ExtractCookieValue(response, "Spokes_Session_v3"));

        var updatedSession = db.DeviceSessions.GetById(session.Id);
        Assert.NotNull(updatedSession);
        Assert.Equal(targetDeviceId, updatedSession.DeviceId);
    }

    [Fact]
    public async Task AuthRefresh_WithMismatchedDeviceId_ReturnsUnauthorized()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_refresh_mismatch_" + Guid.NewGuid(),
            FirstName = "Refresh",
            LastName = "Mismatch",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_refresh_mismatch_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_refresh_mismatch_" + Guid.NewGuid(),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "ios_original_bound_id",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Post with a mismatched device ID
        var requestJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            refreshToken = rawToken,
            deviceId = "ios_attacker_bound_id"
        });
        var content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/spokesapi/auth/refresh", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        // Database record must NOT have changed
        var persistedSession = db.DeviceSessions.GetById(session.Id);
        Assert.NotNull(persistedSession);
        Assert.Equal("ios_original_bound_id", persistedSession.DeviceId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid_nonexistent_token_string")]
    public async Task MobileBootstrap_WithMissingOrInvalidToken_RedirectsToMobileLogin(string token)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", token),
            new KeyValuePair<string, string>("deviceId", "ios_hw_1234"),
            new KeyValuePair<string, string>("returnUrl", "/projects")
        });
        var response = await client.PostAsync("/sso/login/mobile-bootstrap", content);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/mobile-login?returnUrl=%2Fprojects", response.Headers.Location?.OriginalString);
        Assert.Empty(ExtractCookieValue(response, "Spokes_Session_v3"));
    }

    [Fact]
    public async Task MobileBootstrap_WithMismatchedModernDeviceId_RejectsAndRedirectsToLogin()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var emp = new Spokes_Server.Core.Models.HR.Employee { Id = "emp_boot_rej_" + Guid.NewGuid(), FirstName = "Rej", IsActive = true };
        db.Employees.Save(emp);
        var rawToken = "tok_boot_rej_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));
        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_boot_rej_" + Guid.NewGuid(),
            EmployeeId = emp.Id,
            TokenHash = hash,
            DeviceId = "bound_phone_uuid_123",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "attacker_device_uuid_999"),
            new KeyValuePair<string, string>("returnUrl", "/dashboard")
        });
        var response = await client.PostAsync("/sso/login/mobile-bootstrap", content);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/mobile-login", response.Headers.Location?.OriginalString);
        Assert.Empty(ExtractCookieValue(response, "Spokes_Session_v3"));
        Assert.Equal("bound_phone_uuid_123", db.DeviceSessions.GetById(session.Id)?.DeviceId);
    }

    [Fact]
    public async Task DesktopNavigation_WithUnboundSession_RemainsUnboundWithoutDeviceCookie()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var emp = new Spokes_Server.Core.Models.HR.Employee { Id = "emp_unbound_nav_" + Guid.NewGuid(), FirstName = "Desk", IsActive = true };
        db.Employees.Save(emp);

        var rawToken = "tok_unbound_nav_" + Guid.NewGuid();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));
        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_unbound_nav_" + Guid.NewGuid(),
            EmployeeId = emp.Id,
            TokenHash = hash,
            DeviceId = null,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/sso/login/auto?returnUrl=%2F");
        request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0");
        request.Headers.Add("Cookie", $"Spokes_Refresh={rawToken}");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var cList) ? cList.ToList() : new List<string>();
        Assert.DoesNotContain(cookies, c => c.StartsWith("Spokes_Device="));
        Assert.Null(db.DeviceSessions.GetById(session.Id)?.DeviceId);
    }

    [Fact]
    public async Task Media_LogoAndIcon_ArePubliclyAccessibleWithoutAuthentication()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var profile = db.CompanyProfile.Get();
        profile.LogoBase64 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
        profile.IconBase64 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
        db.CompanyProfile.Save(profile);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var logoResponse = await client.GetAsync("/spokesapi/Media/Logo");
        var iconResponse = await client.GetAsync("/spokesapi/Media/Icon");

        Assert.Equal(HttpStatusCode.OK, logoResponse.StatusCode);
        Assert.Equal("image/png", logoResponse.Content.Headers.ContentType?.MediaType);
        var logoBytes = await logoResponse.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(logoBytes);

        Assert.Equal(HttpStatusCode.OK, iconResponse.StatusCode);
        Assert.Equal("image/png", iconResponse.Content.Headers.ContentType?.MediaType);
        var iconBytes = await iconResponse.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(iconBytes);
    }

    [Fact]
    public async Task Media_Avatar_WithoutSessionOrToken_ReturnsUnauthorized()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/spokesapi/Media/Avatar/some-random-user-id");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Media_Avatar_WithValidPushToken_ReturnsSuccess()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var dataProtection = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();

        var empId = "emp_avatar_push_" + Guid.NewGuid().ToString("N");
        db.Employees.Save(new Spokes_Server.Core.Models.HR.Employee
        {
            Id = empId,
            FirstName = "Avatar",
            LastName = "Tester",
            ProfileColor = "#4CAF50",
            IsActive = true
        });

        var protector = dataProtection.CreateProtector("AvatarPushToken");
        var expiry = DateTime.UtcNow.AddMinutes(30).Ticks;
        var token = protector.Protect($"{empId}|{expiry}");

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync($"/spokesapi/Media/Avatar/{empId}?t={Uri.EscapeDataString(token)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        var avatarBytes = await response.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(avatarBytes);
    }

    [Fact]
    public async Task Manifest_IsPubliclyAccessibleWithoutAuthentication_AndReturnsServerIdentity()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var profile = db.CompanyProfile.Get();
        profile.CompanyName = "Regression Server Corp";
        db.CompanyProfile.Save(profile);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/spokesapi/Manifest");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/manifest+json", response.Content.Headers.ContentType?.MediaType);
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("Regression Server Corp", json);
        Assert.Contains("spokes_version", json);
    }

    [Fact]
    public async Task BannedEmployee_AfterSetUserBanState_RedirectsRootToStaticSsrBannedScreen_BlocksApis_AndExcludesMobileBootstrap()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var userService = scope.ServiceProvider.GetRequiredService<Spokes_Server.Core.Services.Identity.UserService>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_ban_e2e_" + Guid.NewGuid().ToString("N"),
            FirstName = "Banned",
            LastName = "Member",
            Email = "banned.e2e@spokes.test",
            IsActive = true,
            Permissions = [Spokes_Server.Core.Constants.AppPermissions.Chat.Use]
        };
        db.Employees.Save(employee);

        var rawToken = "tok_ban_e2e_" + Guid.NewGuid().ToString("N");
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rawToken)));
        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_ban_e2e_" + Guid.NewGuid().ToString("N"),
            EmployeeId = employee.Id,
            TokenHash = hash,
            IdToken = "preserved.oidc.id_token",
            DeviceId = "dev_ban_e2e_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // 1. Bootstrap authentic Spokes_Session_v3 cookie prior to ban
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_ban_e2e_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        }));
        var sessionCookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(sessionCookie);

        // 2. Ban employee via UserService (same path called by MemberProfileDialog & Moderation)
        userService.SetUserBanState(employee.Id, isBanned: true);

        var quarantinedSession = db.DeviceSessions.GetById(session.Id);
        Assert.NotNull(quarantinedSession);
        Assert.Null(quarantinedSession!.RevokedAt);
        Assert.Equal(string.Empty, quarantinedSession.TokenHash);
        Assert.Equal("preserved.oidc.id_token", quarantinedSession.IdToken);

        // 3. Navigating to "/" redirects directly to "/banned" (NOT /sso/login or Casdoor logout loop)
        var rootReq = new HttpRequestMessage(HttpMethod.Get, "/");
        rootReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}; Spokes_Refresh={rawToken}");
        var rootRes = await client.SendAsync(rootReq);
        Assert.Equal(HttpStatusCode.Redirect, rootRes.StatusCode);
        Assert.Equal("/banned", rootRes.Headers.Location?.OriginalString);

        // 4. Following "/banned" renders 200 OK Static SSR Banned Account screen with Sign Out form (no /_blazor prewarm)
        var bannedReq = new HttpRequestMessage(HttpMethod.Get, "/banned");
        bannedReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");
        var bannedRes = await client.SendAsync(bannedReq);
        Assert.Equal(HttpStatusCode.OK, bannedRes.StatusCode);
        var bannedHtml = await bannedRes.Content.ReadAsStringAsync();
        Assert.Contains("Account Banned", bannedHtml);
        Assert.Contains("action=\"/logout\"", bannedHtml);
        Assert.DoesNotContain("prewarmBlazorSocket", bannedHtml);

        // 5. Protected API and silent refresh endpoints reject the banned session with 401 Unauthorized
        var apiReq = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        apiReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");
        var apiRes = await client.SendAsync(apiReq);
        Assert.Equal(HttpStatusCode.Unauthorized, apiRes.StatusCode);

        var refreshContent = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { refreshToken = rawToken, deviceId = "dev_ban_e2e_1" }),
            System.Text.Encoding.UTF8,
            "application/json");
        var refreshRes = await client.PostAsync("/spokesapi/auth/refresh", refreshContent);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshRes.StatusCode);

        // 6. Capacitor mobile requests to /banned never get hijacked by the unauthenticated mobile-bootstrap splash interceptor
        var mobileBannedReq = new HttpRequestMessage(HttpMethod.Get, "/banned?client=mobile");
        mobileBannedReq.Headers.Add("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) Capacitor");
        var mobileBannedRes = await client.SendAsync(mobileBannedReq);
        if (mobileBannedRes.StatusCode == HttpStatusCode.OK)
        {
            var mobileBody = await mobileBannedRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain("/sso/login/mobile-bootstrap", mobileBody);
        }
    }

    [Fact]
    public async Task ApiRequest_WithStaleBearerHeaderAndValidSessionCookie_FallsBackToCookieAuth()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();

        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_bearer_fallback_" + Guid.NewGuid().ToString("N"),
            FirstName = "Bearer",
            LastName = "Fallback",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_bearer_fallback_" + Guid.NewGuid().ToString("N");
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = Convert.ToBase64String(sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawToken)));

        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_bearer_fallback_" + Guid.NewGuid().ToString("N"),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "android_fallback_device_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Bootstrap authentic Spokes_Session_v3 cookie
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "android_fallback_device_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        }));
        var sessionCookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(sessionCookie);

        // Send API request with a stale/superseded Bearer token AND the valid Spokes_Session_v3 cookie
        var apiReq = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/push/status");
        apiReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "stale_superseded_refresh_token");
        apiReq.Headers.Add("X-Device-Id", "android_fallback_device_1");
        apiReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");

        var apiRes = await client.SendAsync(apiReq);
        Assert.Equal(HttpStatusCode.OK, apiRes.StatusCode);
    }

    [Theory]
    [InlineData("/authentication/login", "/sso/login/auto?returnUrl=%2F")]
    [InlineData("/authentication/login?returnUrl=%2Fplanning%2Fcalendar", "/sso/login/auto?returnUrl=%2Fplanning%2Fcalendar")]
    [InlineData("/authentication/login?returnUrl=https%3A%2F%2Fevil.example%2Fphish", "/sso/login/auto?returnUrl=%2F")]
    public async Task AuthenticationLogin_WithoutSsoAttemptCookie_RedirectsToSsoLoginAutoWithSanitizedReturnUrl(string requestUrl, string expectedLocation)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync(requestUrl);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.PathAndQuery);
    }

    [Fact]
    public async Task AuthenticationLogin_WithSsoAttemptCookie_RendersStaticSsrManualLoginWithoutBlazorCircuitPrewarm()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var profile = db.CompanyProfile.Get();
            profile.CompanyName = "Spokes Test Org";
            db.CompanyProfile.Save(profile);
        }

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var request = new HttpRequestMessage(HttpMethod.Get, "/authentication/login?returnUrl=%2Fplanning%2Fcalendar");
        request.Headers.Add("Cookie", "Spokes_SSO_Attempt=1");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Spokes Test Org", html);
        Assert.Contains("Connect with SSO", html);
        Assert.Contains("action=\"/sso/login\"", html);
        Assert.Contains("name=\"returnUrl\" value=\"/planning/calendar\"", html);
        Assert.Contains("\"isStaticLoginRoute\":true", html);
        Assert.DoesNotContain("prewarmBlazorSocket", html);
    }

    [Fact]
    public async Task AuthenticationLogin_WhenAlreadyAuthenticated_RedirectsToSafeReturnUrlEvenWithSsoAttemptCookie()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
        var employee = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp_auth_login_redir_" + Guid.NewGuid().ToString("N"),
            FirstName = "Already",
            LastName = "SignedIn",
            IsActive = true
        };
        db.Employees.Save(employee);

        var rawToken = "tok_auth_login_redir_" + Guid.NewGuid().ToString("N");
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rawToken)));
        var session = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "sess_auth_login_redir_" + Guid.NewGuid().ToString("N"),
            EmployeeId = employee.Id,
            TokenHash = hash,
            DeviceId = "dev_auth_login_redir_1",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        db.DeviceSessions.Save(session);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bootstrapRes = await client.PostAsync("/sso/login/mobile-bootstrap", new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("refreshToken", rawToken),
            new KeyValuePair<string, string>("deviceId", "dev_auth_login_redir_1"),
            new KeyValuePair<string, string>("returnUrl", "/")
        }));
        var sessionCookie = ExtractCookieValue(bootstrapRes, "Spokes_Session_v3");
        Assert.NotEmpty(sessionCookie);

        var loginReq = new HttpRequestMessage(HttpMethod.Get, "/authentication/login?returnUrl=%2Fplanning%2Fcalendar");
        loginReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}; Spokes_SSO_Attempt=1");

        var loginRes = await client.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.Redirect, loginRes.StatusCode);
        Assert.Equal("/planning/calendar", loginRes.Headers.Location?.PathAndQuery);
    }

    [Fact]
    public async Task AccessPending_WithPendingApprovalPrincipalWithoutEmployeeId_Renders200WithoutRedirectLoopAndBlocksProtectedRoutes()
    {
        string sessionCookie;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var ticketStore = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Authentication.Cookies.ITicketStore>();
            var cookieOpts = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
                .Get(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

            var sub = "google:pending_sub_" + Guid.NewGuid().ToString("N");
            var session = new Spokes_Server.Core.Models.Core.DeviceSession
            {
                Id = "sess_pending_" + Guid.NewGuid().ToString("N"),
                EmployeeId = sub,
                AuthProvider = "google",
                ExpiresAt = DateTime.UtcNow.AddHours(12)
            };
            db.DeviceSessions.Save(session);

            var identity = new System.Security.Claims.ClaimsIdentity(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);
            identity.AddClaim(new System.Security.Claims.Claim("sub", sub));
            identity.AddClaim(new System.Security.Claims.Claim("name", "Alex Pending"));
            identity.AddClaim(new System.Security.Claims.Claim("email", "alex@example.test"));
            identity.AddClaim(new System.Security.Claims.Claim("AuthProvider", "google"));
            identity.AddClaim(new System.Security.Claims.Claim("PendingApproval", "true"));
            identity.AddClaim(new System.Security.Claims.Claim("SessionId", session.Id));

            var ticket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
                new System.Security.Claims.ClaimsPrincipal(identity),
                new Microsoft.AspNetCore.Authentication.AuthenticationProperties
                {
                    IsPersistent = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(12)
                },
                Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

            var storeKey = await ticketStore.StoreAsync(ticket);
            var keyIdentity = new System.Security.Claims.ClaimsIdentity(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);
            keyIdentity.AddClaim(new System.Security.Claims.Claim("Microsoft.AspNetCore.Authentication.Cookies-SessionId", storeKey));
            var cookieTicket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
                new System.Security.Claims.ClaimsPrincipal(keyIdentity),
                ticket.Properties,
                Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);
            sessionCookie = cookieOpts.TicketDataFormat.Protect(cookieTicket);
        }

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // 1. /access-pending MUST render 200 OK (no redirect loop to /access-denied)
        var pendingReq = new HttpRequestMessage(HttpMethod.Get, "/access-pending");
        pendingReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");
        var pendingRes = await client.SendAsync(pendingReq);
        Assert.Equal(HttpStatusCode.OK, pendingRes.StatusCode);

        var html = await pendingRes.Content.ReadAsStringAsync();
        Assert.Contains("Alex Pending", html);
        Assert.Contains("alex@example.test", html);
        Assert.Contains("Google", html);
        Assert.Contains("href=\"/access-pending\"", html);
        Assert.Contains("action=\"/logout\"", html);

        // 2. Protected app routes (/) MUST redirect back to /access-pending (zero server access)
        var homeReq = new HttpRequestMessage(HttpMethod.Get, "/");
        homeReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");
        var homeRes = await client.SendAsync(homeReq);
        Assert.Equal(HttpStatusCode.Redirect, homeRes.StatusCode);
        Assert.Equal("/access-pending", homeRes.Headers.Location?.OriginalString);

        // 3. Mobile /access-pending?client=mobile preserves ?client=mobile on Check Status link
        var mobilePendingReq = new HttpRequestMessage(HttpMethod.Get, "/access-pending?client=mobile");
        mobilePendingReq.Headers.Add("Cookie", $"Spokes_Session_v3={sessionCookie}");
        var mobilePendingRes = await client.SendAsync(mobilePendingReq);
        Assert.Equal(HttpStatusCode.OK, mobilePendingRes.StatusCode);
        var mobileHtml = await mobilePendingRes.Content.ReadAsStringAsync();
        Assert.Contains("href=\"/access-pending?client=mobile\"", mobileHtml);
    }

    [Fact]
    public async Task PendingStatus_ThroughFullAuthMiddleware_HandlesPendingApprovedAndBannedWithout401Loop()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        var origin = client.BaseAddress!.GetLeftPart(UriPartial.Authority);

        async Task<(string Cookie, string Sub, string OpenIdAccountId)> CreatePendingSessionCookieAsync(string deviceId)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var ticketStore = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Authentication.Cookies.ITicketStore>();
            var cookieOpts = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
                .Get(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

            var sub = "relay:apple:pending_sub_" + Guid.NewGuid().ToString("N");
            var oidcAccount = new Spokes_Server.Core.Models.Core.OpenIdAccount
            {
                Id = "oidc_" + Guid.NewGuid().ToString("N"),
                Sub = sub,
                Provider = "apple",
                Name = "Sophie Pending",
                Email = "sophie.pending@example.test"
            };
            db.OpenIdAccounts.Save(oidcAccount);

            var session = new Spokes_Server.Core.Models.Core.DeviceSession
            {
                Id = "sess_pending_status_" + Guid.NewGuid().ToString("N"),
                EmployeeId = sub,
                DeviceId = deviceId,
                AuthProvider = "apple",
                ExpiresAt = DateTime.UtcNow.AddHours(12)
            };
            db.DeviceSessions.Save(session);

            var identity = new System.Security.Claims.ClaimsIdentity(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);
            identity.AddClaim(new System.Security.Claims.Claim("sub", sub));
            identity.AddClaim(new System.Security.Claims.Claim("name", oidcAccount.Name));
            identity.AddClaim(new System.Security.Claims.Claim("email", oidcAccount.Email));
            identity.AddClaim(new System.Security.Claims.Claim("AuthProvider", "apple"));
            identity.AddClaim(new System.Security.Claims.Claim("PendingApproval", "true"));
            identity.AddClaim(new System.Security.Claims.Claim("SessionId", session.Id));

            var ticket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
                new System.Security.Claims.ClaimsPrincipal(identity),
                new Microsoft.AspNetCore.Authentication.AuthenticationProperties
                {
                    IsPersistent = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(12)
                },
                Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

            var storeKey = await ticketStore.StoreAsync(ticket);
            var keyIdentity = new System.Security.Claims.ClaimsIdentity(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);
            keyIdentity.AddClaim(new System.Security.Claims.Claim("Microsoft.AspNetCore.Authentication.Cookies-SessionId", storeKey));
            var cookieTicket = new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
                new System.Security.Claims.ClaimsPrincipal(keyIdentity),
                ticket.Properties,
                Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

            return (cookieOpts.TicketDataFormat.Protect(cookieTicket), sub, oidcAccount.Id);
        }

        HttpRequestMessage BuildPendingStatusPost(string cookie, bool isMobile, string deviceId)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/spokesapi/auth/pending-status")
            {
                Content = new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(new { isMobile, deviceId }),
                    System.Text.Encoding.UTF8,
                    "application/json")
            };
            req.Headers.Add("Cookie", $"Spokes_Session_v3={cookie}");
            req.Headers.Add("Origin", origin);
            return req;
        }

        const string iosDeviceId = "ios_device_pending_01";
        var (pendingCookie, _, pendingOidcId) = await CreatePendingSessionCookieAsync(iosDeviceId);

        // 1. While pending, POST /spokesapi/auth/pending-status MUST return 200 {"status":"pending"} (never 401 or 302)
        var pendingStatusRes = await client.SendAsync(BuildPendingStatusPost(pendingCookie, isMobile: true, iosDeviceId));
        Assert.Equal(HttpStatusCode.OK, pendingStatusRes.StatusCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(await pendingStatusRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal("pending", doc.RootElement.GetProperty("status").GetString());
        }

        // 2. Other /spokesapi/* routes MUST still be rejected with 401 for pending principals
        var blockedApiReq = new HttpRequestMessage(HttpMethod.Get, "/spokesapi/projects");
        blockedApiReq.Headers.Add("Cookie", $"Spokes_Session_v3={pendingCookie}");
        var blockedApiRes = await client.SendAsync(blockedApiReq);
        Assert.Equal(HttpStatusCode.Unauthorized, blockedApiRes.StatusCode);

        // 3. After approval (OpenIdAccount linked to an active Employee), POST /spokesapi/auth/pending-status returns approved + mobile refresh token
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var approvedEmp = new Spokes_Server.Core.Models.HR.Employee
            {
                Id = "emp_approved_" + Guid.NewGuid().ToString("N"),
                FirstName = "Sophie",
                LastName = "Approved",
                Email = "sophie.pending@example.test",
                IsActive = true
            };
            db.Employees.Save(approvedEmp);
            var account = db.OpenIdAccounts.GetById(pendingOidcId)!;
            account.LinkedEmployeeId = approvedEmp.Id;
            db.OpenIdAccounts.Save(account);
        }

        var approvedRes = await client.SendAsync(BuildPendingStatusPost(pendingCookie, isMobile: true, iosDeviceId));
        Assert.Equal(HttpStatusCode.OK, approvedRes.StatusCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(await approvedRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal("approved", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("/chat?client=mobile", doc.RootElement.GetProperty("redirectUrl").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("refreshToken").GetString()));
        }

        // 4. If a pending account transitions to a banned Employee, POST /spokesapi/auth/pending-status returns 200 {"status":"banned"}
        const string bannedDeviceId = "ios_device_banned_02";
        var (bannedPendingCookie, _, bannedOidcId) = await CreatePendingSessionCookieAsync(bannedDeviceId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var bannedEmp = new Spokes_Server.Core.Models.HR.Employee
            {
                Id = "emp_banned_" + Guid.NewGuid().ToString("N"),
                FirstName = "Alex",
                LastName = "Banned",
                Email = "alex.banned@example.test",
                IsActive = true,
                IsBanned = true
            };
            db.Employees.Save(bannedEmp);
            var account = db.OpenIdAccounts.GetById(bannedOidcId)!;
            account.LinkedEmployeeId = bannedEmp.Id;
            db.OpenIdAccounts.Save(account);
        }

        var bannedRes = await client.SendAsync(BuildPendingStatusPost(bannedPendingCookie, isMobile: true, bannedDeviceId));
        Assert.Equal(HttpStatusCode.OK, bannedRes.StatusCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(await bannedRes.Content.ReadAsStringAsync()))
        {
            Assert.Equal("banned", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("/banned", doc.RootElement.GetProperty("redirectUrl").GetString());
        }
    }

    [Fact]
    public async Task JoinRoute_IosSafariUserAgent_PreservesAuthStylesheetAlongsideSmartAppBanner()
    {
        var rawToken = "ios-head-regression-" + Guid.NewGuid().ToString("N");
        var linkId = "link-ios-head-" + Guid.NewGuid().ToString("N");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            db.SiloInviteLinks.Save(new Spokes_Server.Core.Models.Core.SiloInviteLink
            {
                Id = linkId,
                TokenHash = Spokes_Server.Core.Services.Silos.SiloJoinService.ComputeTokenHash(rawToken),
                RelayShortCode = "TEST-1234",
                IsRevoked = false,
                CreatedAtUtc = DateTime.UtcNow
            });
        }

        try
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            using var req = new HttpRequestMessage(HttpMethod.Get, $"/join/{rawToken}");
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1");

            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            var html = await res.Content.ReadAsStringAsync();
            var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            Assert.True(headEnd > 0, "Expected full HTML <head> document.");
            var head = html[..headEnd];

            Assert.Contains("name=\"apple-itunes-app\"", head, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("spokes-auth-pages", head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("media=\"print\" onload=\"this.media='all'\"", ExtractStylesheetTag(head, "spokes-auth-pages"), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            db.SiloInviteLinks.Delete(linkId);
        }
    }

    [Fact]
    public async Task LoginRoute_LocalTurnstileEnabled_PreservesAuthStylesheetAlongsideTurnstileScript()
    {
        bool? prevEnabled;
        string? prevSiteKey;
        string? prevEncryptedSecretKey;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var profile = db.CompanyProfile.Get();
            prevEnabled = profile.Auth.SocialAuth.LocalTurnstileEnabled;
            prevSiteKey = profile.Auth.SocialAuth.LocalTurnstileSiteKey;
            prevEncryptedSecretKey = profile.Auth.SocialAuth.EncryptedLocalTurnstileSecretKey;

            profile.Auth.SocialAuth.LocalTurnstileEnabled = true;
            profile.Auth.SocialAuth.LocalTurnstileSiteKey = "0x4AAAAAAA_synthetic_site_key";
            profile.Auth.SocialAuth.EncryptedLocalTurnstileSecretKey = "synthetic_encrypted_secret_key";
            db.CompanyProfile.Save(profile);
        }

        try
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var res = await client.GetAsync("/authentication/login");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            var html = await res.Content.ReadAsStringAsync();
            var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            Assert.True(headEnd > 0, "Expected full HTML <head> document.");
            var head = html[..headEnd];

            Assert.Contains("challenges.cloudflare.com/turnstile/v0/api.js", head, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("spokes-auth-pages", head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("media=\"print\" onload=\"this.media='all'\"", ExtractStylesheetTag(head, "spokes-auth-pages"), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Spokes_Server.Aggregate.Database>();
            var profile = db.CompanyProfile.Get();
            profile.Auth.SocialAuth.LocalTurnstileEnabled = prevEnabled;
            profile.Auth.SocialAuth.LocalTurnstileSiteKey = prevSiteKey;
            profile.Auth.SocialAuth.EncryptedLocalTurnstileSecretKey = prevEncryptedSecretKey;
            db.CompanyProfile.Save(profile);
        }
    }

    private static string ExtractStylesheetTag(string headHtml, string hrefFragment)
    {
        var idx = headHtml.IndexOf(hrefFragment, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return string.Empty;
        var start = headHtml.LastIndexOf('<', idx);
        var end = headHtml.IndexOf('>', idx);
        return start >= 0 && end > start ? headHtml[start..(end + 1)] : string.Empty;
    }

    private static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (var c in cookies)
            {
                if (c.StartsWith(cookieName + "="))
                {
                    var val = c.Substring((cookieName + "=").Length);
                    var semi = val.IndexOf(';');
                    return semi >= 0 ? val.Substring(0, semi) : val;
                }
            }
        }
        return string.Empty;
    }
}
