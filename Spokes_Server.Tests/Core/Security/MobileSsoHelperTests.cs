using Microsoft.AspNetCore.Http;
using Spokes_Server.Core.Security;
using Xunit;

namespace Spokes_Server.Tests.Core.Security;

public class MobileSsoHelperTests
{
    [Fact]
    public void CreateJsRedirectPage_ValidUrl_GeneratesHtmlWithExpectedScript()
    {
        // Arrange
        const string targetUrl = "https://spokes.company.com/dashboard";

        // Act
        var html = MobileSsoHelper.CreateJsRedirectPage(targetUrl);

        // Assert
        Assert.Contains($"window.location.replace('{targetUrl}');", html);
        Assert.DoesNotContain("mobile_auto_login_attempts", html);
    }

    [Fact]
    public void CreateJsRedirectPage_EscapesSpecialCharacters_Safely()
    {
        // Arrange
        const string targetUrl = "https://spokes.company.com/path?foo=1&bar='baz'\"qux\"";

        // Act
        var html = MobileSsoHelper.CreateJsRedirectPage(targetUrl);

        // Assert
        Assert.Contains($"window.location.replace('{targetUrl}');", html);
        Assert.DoesNotContain("mobile_auto_login_attempts", html);
    }

    [Fact]
    public void CreateMobileLogoutPage_ValidContextAndReqId_UsesSchemeAndHostFromContext()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("spokes.company.com");
        var reqId = "req-456-test";

        // Act
        var html = MobileSsoHelper.CreateMobileLogoutPage(context, reqId);

        // Assert
        Assert.NotNull(html);
        Assert.Contains("data-spokes-mobile-mode='idp-logout'", html);
        Assert.Contains("data-spokes-logout-post-url='https://spokes.company.com/sso/mobile-logout-post?reqId=req-456-test'", html);
        Assert.Contains("data-spokes-post-logout-login-url='https://spokes.company.com/sso/login/auto?client=mobile'", html);
        Assert.Contains("/js/spokes-mobile-sso.js", html);
    }

    [Fact]
    public void CreateMobileLogoutPage_CustomPortAndHttpScheme_ConstructsExpectedUrls()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 5000);
        var reqId = "req-local-789";

        // Act
        var html = MobileSsoHelper.CreateMobileLogoutPage(context, reqId);

        // Assert
        Assert.NotNull(html);
        Assert.Contains("data-spokes-logout-post-url='http://localhost:5000/sso/mobile-logout-post?reqId=req-local-789'", html);
        Assert.Contains("data-spokes-post-logout-login-url='http://localhost:5000/sso/login/auto?client=mobile'", html);
    }

    [Fact]
    public void ExternalizedMobileSsoScript_IncludesPreferencesCookiesAndExplicitLogoutCleanup()
    {
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "Spokes_Server", "wwwroot", "js", "spokes-mobile-sso.js"));
        Assert.True(File.Exists(scriptPath), $"Expected script at {scriptPath}");
        var script = File.ReadAllText(scriptPath);

        Assert.Contains("'spokes_refresh::' + origin", script);
        Assert.Contains("'chat_vault_key::' + origin", script);
        Assert.Contains("'spokes_refresh_' + window.location.hostname", script);
        Assert.Contains("'chat_vault_key_' + window.location.hostname", script);
        Assert.Contains("window.Capacitor.Plugins.Preferences.remove", script);
        Assert.Contains("'Spokes_Refresh'", script);
        Assert.Contains("'Spokes_Session_v3'", script);
        Assert.Contains("window.Capacitor.Plugins.CapacitorCookies.deleteCookie", script);
        Assert.Contains("localStorage.setItem('spokes_explicit_logout', 'true');", script);
    }
}
