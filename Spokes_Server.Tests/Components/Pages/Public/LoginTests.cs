using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Components.Pages.Public;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Public;

public class LoginTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly SocialAuthService _socialAuthService;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly Mock<ISiloJoinService> _siloJoinMock;
    private readonly Mock<AuthenticationStateProvider> _authStateProviderMock;

    public LoginTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_LoginPage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));
        _dataProtection = DataProtectionProvider.Create("SpokesLoginPageTests");
        Services.AddSingleton(_dataProtection);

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
        Services.AddSingleton<LicenseValidationService>();
        Services.AddSingleton<SpokesRelayClient>();
        Services.AddSingleton<RelayTrialTicketService>();
        Services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory());
        Services.AddSingleton<SocialAuthChallengeService>();
        Services.AddSingleton<SocialAuthService>();
        Services.AddSingleton(sp => new SessionService(
            sp.GetRequiredService<CoreContext>(),
            sp.GetRequiredService<HrContext>(),
            logger: NullLogger<SessionService>.Instance));
        Services.AddSingleton<QrCodeService>();

        _authStateProviderMock = new Mock<AuthenticationStateProvider>();
        _authStateProviderMock
            .Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
        Services.AddSingleton(_authStateProviderMock.Object);
        Services.AddScoped(sp => new UserService(
            _authStateProviderMock.Object,
            sp.GetRequiredService<HrContext>(),
            sp.GetRequiredService<CoreContext>(),
            sp.GetRequiredService<SessionService>()));

        _siloJoinMock = new Mock<ISiloJoinService>();
        _siloJoinMock
            .Setup(s => s.ValidateInviteToken(It.IsAny<string?>()))
            .Returns(SpokesResult<(SiloInviteLink, Silo?)>.Failure("Invalid invite", "INVALID"));
        Services.AddSingleton(_siloJoinMock.Object);

        _db = Services.GetRequiredService<Database>();
        _db.Initialize();
        _socialAuthService = Services.GetRequiredService<SocialAuthService>();
    }

    [Fact]
    public void UnlockedQueryParam_WithoutValidUnlockCookie_DoesNotRenderVerifiedBannerOrSocialButtons()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        _db.CompanyProfile.Save(profile);
        Assert.True(_socialAuthService.AddServerAccessCode("Family", "ACME-2026").IsSuccess);

        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/authentication/login?returnUrl=%2F&unlocked=1");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/authentication/login";

        var cut = Render<Login>(parameters => parameters
            .AddCascadingValue(httpContext));

        var decoded = WebUtility.HtmlDecode(cut.Markup);
        Assert.DoesNotContain("Access code verified.", decoded, StringComparison.Ordinal);
        Assert.Contains("spokes-unlock-code-form", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-social-providers\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void UnlockedQueryParam_WithValidSignedUnlockCookie_RendersVerifiedBannerAndSocialButtons()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        _db.CompanyProfile.Save(profile);
        var added = _socialAuthService.AddServerAccessCode("Family", "ACME-2026");
        Assert.True(added.IsSuccess);

        var cookieCtx = new DefaultHttpContext();
        SocialUnlockCookieHelper.SetUnlockGrant(cookieCtx, _dataProtection, "server_code", serverCodeId: added.Value!.Id);
        var setCookie = cookieCtx.Response.Headers.SetCookie.ToString();
        var cookieValue = setCookie.Split('=', 2)[1].Split(';', 2)[0];

        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/authentication/login?returnUrl=%2F&unlocked=1");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/authentication/login";
        httpContext.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.UnlockCookieName}={cookieValue}";

        var cut = Render<Login>(parameters => parameters
            .AddCascadingValue(httpContext));

        var decoded = WebUtility.HtmlDecode(cut.Markup);
        Assert.Contains("Passcode verified.", decoded, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-social-providers\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalTurnstileActive_WhenSocialLoginDisabled_RendersAbovePrimarySsoButtonAndDisablesSubmit()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = false;
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = true;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        _socialAuthService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _db.CompanyProfile.Save(profile);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/authentication/login";

        var cut = Render<Login>(parameters => parameters
            .AddCascadingValue(httpContext));

        Assert.Contains("class=\"cf-turnstile\"", cut.Markup, StringComparison.Ordinal);

        var ssoForm = cut.Find("#sso-login-form");
        Assert.Equal("post", ssoForm.GetAttribute("method"));
        Assert.NotNull(ssoForm.QuerySelector("input[name='cf-turnstile-response']"));

        var ssoBtn = cut.Find("#sso-login-btn");
        Assert.True(ssoBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void LocalTurnstileToggledOff_WithSavedKeys_OmitsWidgetAndLeavesPrimaryButtonEnabled()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = false;
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = false;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        _socialAuthService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = false;
        _db.CompanyProfile.Save(profile);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/authentication/login";

        var cut = Render<Login>(parameters => parameters
            .AddCascadingValue(httpContext));

        Assert.DoesNotContain("class=\"cf-turnstile\"", cut.Markup, StringComparison.Ordinal);
        var ssoBtn = cut.Find("#sso-login-btn");
        Assert.False(ssoBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void UnlockedPage_WithValidLocalTurnstilePass_OmitsTurnstileWidgetAndEnablesSignInButtons()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        _socialAuthService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _db.CompanyProfile.Save(profile);
        var added = _socialAuthService.AddServerAccessCode("Family", "ACME-2026");
        Assert.True(added.IsSuccess);

        var cookieCtx = new DefaultHttpContext();
        SocialUnlockCookieHelper.SetUnlockGrant(cookieCtx, _dataProtection, "server_code", serverCodeId: added.Value!.Id);
        _socialAuthService.IssueLocalTurnstilePass(cookieCtx);

        string? unlockCookie = null;
        string? turnstilePassCookie = null;
        foreach (var header in cookieCtx.Response.Headers.SetCookie)
        {
            if (string.IsNullOrEmpty(header)) continue;
            var pair = header.Split(';', 2)[0];
            if (pair.StartsWith($"{SocialUnlockCookieHelper.UnlockCookieName}=", StringComparison.Ordinal))
                unlockCookie = pair;
            else if (pair.StartsWith($"{SocialUnlockCookieHelper.LocalTurnstilePassCookieName}=", StringComparison.Ordinal))
                turnstilePassCookie = pair;
        }

        Assert.NotNull(unlockCookie);
        Assert.NotNull(turnstilePassCookie);

        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/authentication/login?returnUrl=%2F&unlocked=1");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/authentication/login";
        httpContext.Request.Headers.Cookie = $"{unlockCookie}; {turnstilePassCookie}";

        var cut = Render<Login>(parameters => parameters
            .AddCascadingValue(httpContext));

        Assert.DoesNotContain("class=\"cf-turnstile\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("challenges.cloudflare.com/turnstile", cut.Markup, StringComparison.Ordinal);

        var root = cut.Find("#spokes-login-root");
        Assert.Equal("0", root.GetAttribute("data-local-turnstile"));
        Assert.Equal("1", root.GetAttribute("data-turnstile-pass"));

        var ssoBtn = cut.Find("#sso-login-btn");
        Assert.False(ssoBtn.HasAttribute("disabled"));

        var googleBtn = cut.Find("[data-provider-btn='google']");
        Assert.False(googleBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void UnlockedPage_WithoutValidLocalTurnstilePass_RendersTurnstileWidgetWhileKeepingProvidersUnlocked()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        _socialAuthService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _db.CompanyProfile.Save(profile);
        var added = _socialAuthService.AddServerAccessCode("Family", "ACME-2026");
        Assert.True(added.IsSuccess);

        var cookieCtx = new DefaultHttpContext();
        SocialUnlockCookieHelper.SetUnlockGrant(cookieCtx, _dataProtection, "server_code", serverCodeId: added.Value!.Id);
        var unlockPair = cookieCtx.Response.Headers.SetCookie.ToString().Split(';', 2)[0];

        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/authentication/login?returnUrl=%2F&unlocked=1");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/authentication/login";
        httpContext.Request.Headers.Cookie = $"{unlockPair}; {SocialUnlockCookieHelper.LocalTurnstilePassCookieName}=expired-or-unknown";

        var cut = Render<Login>(parameters => parameters
            .AddCascadingValue(httpContext));

        Assert.Contains("id=\"spokes-social-providers\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("class=\"cf-turnstile\"", cut.Markup, StringComparison.Ordinal);

        var root = cut.Find("#spokes-login-root");
        Assert.Equal("1", root.GetAttribute("data-local-turnstile"));
        Assert.Equal("0", root.GetAttribute("data-turnstile-pass"));

        var googleBtn = cut.Find("[data-provider-btn='google']");
        Assert.True(googleBtn.HasAttribute("disabled"));
    }

    [Fact]
    public void JoinRoute_UnauthenticatedDesktop_RendersUnifiedSocialButtonsWithInviteTokenAndQrToggle()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.InviteLinkRequired;
        _db.CompanyProfile.Save(profile);

        var silo = new Silo { Id = "silo-1", Name = "Acme Family", Description = "Private family hub" };
        var link = new SiloInviteLink { Id = "link-1", SiloId = silo.Id, RelayShortCode = "K7M9-P2QX", RequireApproval = true };
        _siloJoinMock
            .Setup(s => s.ValidateInviteToken("tok-valid-123"))
            .Returns(SpokesResult<(SiloInviteLink, Silo?)>.Success((link, silo)));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/join/tok-valid-123";

        var cut = Render<Login>(parameters => parameters
            .Add(p => p.Token, "tok-valid-123")
            .AddCascadingValue(httpContext));

        var decoded = WebUtility.HtmlDecode(cut.Markup);
        Assert.Contains("Invited to Acme Family", decoded, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-social-providers\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("name=\"inviteToken\" value=\"tok-valid-123\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-desktop-qr-toggle\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-mobile-install-btn\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void JoinRoute_IosMobileBrowserWithRelayCode_RendersSingleUniversalLinkCtaWithAppStoreFallback()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.InviteLinkRequired;
        _db.CompanyProfile.Save(profile);

        var link = new SiloInviteLink { Id = "link-2", RelayShortCode = "H4N2-V8RT" };
        _siloJoinMock
            .Setup(s => s.ValidateInviteToken("tok-mobile-123"))
            .Returns(SpokesResult<(SiloInviteLink, Silo?)>.Success((link, null)));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/join/tok-mobile-123";
        httpContext.Request.Headers.UserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Safari/604.1";

        var cut = Render<Login>(parameters => parameters
            .Add(p => p.Token, "tok-mobile-123")
            .AddCascadingValue(httpContext));

        var continueBtn = cut.Find("#spokes-mobile-continue-btn");
        Assert.Equal("Continue in Spokes App", continueBtn.TextContent.Trim());
        Assert.Equal("https://join.spokes.sh/H4N2-V8RT?fallback=appstore", continueBtn.GetAttribute("href"));
        Assert.Equal("H4N2-V8RT", continueBtn.GetAttribute("data-copy-on-tap"));
        Assert.Equal("noopener noreferrer", continueBtn.GetAttribute("rel"));

        Assert.Contains("id=\"spokes-mobile-handoff-section\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-mobile-install-btn\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-mobile-open-app-btn\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-join-code-row\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("H4N2-V8RT", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-mobile-web-signin-toggle\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-mobile-back-to-app-btn\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-web-signin-section\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("id=\"spokes-social-providers\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void JoinRoute_IosMobileBrowserWithoutRelayCode_KeepsTwoButtonFallback()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.InviteLinkRequired;
        _db.CompanyProfile.Save(profile);

        var link = new SiloInviteLink { Id = "link-ios-direct", RelayShortCode = null };
        _siloJoinMock
            .Setup(s => s.ValidateInviteToken("tok-ios-direct-123"))
            .Returns(SpokesResult<(SiloInviteLink, Silo?)>.Success((link, null)));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/join/tok-ios-direct-123";
        httpContext.Request.Headers.UserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Safari/604.1";

        var cut = Render<Login>(parameters => parameters
            .Add(p => p.Token, "tok-ios-direct-123")
            .AddCascadingValue(httpContext));

        Assert.DoesNotContain("id=\"spokes-mobile-continue-btn\"", cut.Markup, StringComparison.Ordinal);
        var installBtn = cut.Find("#spokes-mobile-install-btn");
        Assert.Contains("apps.apple.com", installBtn.GetAttribute("href") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("/join/tok-ios-direct-123", installBtn.GetAttribute("data-copy-on-tap") ?? string.Empty, StringComparison.Ordinal);

        var openBtn = cut.Find("#spokes-mobile-open-app-btn");
        Assert.StartsWith("spokes://join?server=", openBtn.GetAttribute("href") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("token=tok-ios-direct-123", openBtn.GetAttribute("href") ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Y74W-1PF2", "intent://join?code=Y74W-1PF2#Intent;scheme=spokes;package=com.pcbee.spokes;S.browser_fallback_url=")]
    [InlineData(null, "intent://join?server=")]
    public void JoinRoute_AndroidMobileBrowser_RendersSingleIntentCtaWithPlayStoreFallback(string? relayShortCode, string expectedPrefix)
    {
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.InviteLinkRequired;
        _db.CompanyProfile.Save(profile);

        var link = new SiloInviteLink { Id = "link-android", RelayShortCode = relayShortCode, RequireApproval = true };
        _siloJoinMock
            .Setup(s => s.ValidateInviteToken("tok-android-123"))
            .Returns(SpokesResult<(SiloInviteLink, Silo?)>.Success((link, null)));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/join/tok-android-123";
        httpContext.Request.Headers.UserAgent = "Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 Chrome/131.0.0.0 Mobile Safari/537.36";

        var cut = Render<Login>(parameters => parameters
            .Add(p => p.Token, "tok-android-123")
            .AddCascadingValue(httpContext));

        var continueBtn = cut.Find("#spokes-mobile-continue-btn");
        var href = continueBtn.GetAttribute("href") ?? string.Empty;
        Assert.StartsWith(expectedPrefix, href, StringComparison.Ordinal);
        Assert.Contains(";package=com.pcbee.spokes;S.browser_fallback_url=", href, StringComparison.Ordinal);
        Assert.EndsWith(";end", href, StringComparison.Ordinal);
        Assert.Null(continueBtn.GetAttribute("data-copy-on-tap"));
        Assert.DoesNotContain("id=\"spokes-mobile-install-btn\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-mobile-open-app-btn\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void JoinRoute_InvalidToken_RendersInactiveStateWithoutSignInOrQr()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/join/expired-token";

        var cut = Render<Login>(parameters => parameters
            .Add(p => p.Token, "expired-token")
            .AddCascadingValue(httpContext));

        var decoded = WebUtility.HtmlDecode(cut.Markup);
        Assert.Contains("This invite link is no longer active", decoded, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-social-providers\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"spokes-desktop-qr-toggle\"", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void JoinRoute_AuthenticatedMember_RendersSiloJoinConfirmationForm()
    {
        var member = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            Email = "alex@acme.test",
            IsActive = true
        };
        _db.Employees.Save(member);

        var silo = new Silo { Id = "silo-family", Name = "Acme Family", Description = "Family circle" };
        var link = new SiloInviteLink { Id = "link-auth", SiloId = silo.Id, RequireApproval = false };
        _siloJoinMock
            .Setup(s => s.ValidateInviteToken("tok-auth-123"))
            .Returns(SpokesResult<(SiloInviteLink, Silo?)>.Success((link, silo)));

        var sessionSvc = Services.GetRequiredService<SessionService>();
        var httpContext = new DefaultHttpContext();
        var (session, _) = sessionSvc.CreateSession(httpContext, member.Id, deviceId: null, issueCookie: false);
        httpContext.User = new ClaimsPrincipal(sessionSvc.BuildIdentity(member, session.Id));
        httpContext.Request.Path = "/join/tok-auth-123";

        var cut = Render<Login>(parameters => parameters
            .Add(p => p.Token, "tok-auth-123")
            .AddCascadingValue(httpContext));

        var decoded = WebUtility.HtmlDecode(cut.Markup);
        Assert.Contains("Acme Family", decoded, StringComparison.Ordinal);
        Assert.Contains("Signed in as Alex Tremblay", decoded, StringComparison.Ordinal);
        Assert.Contains("Join Silo", decoded, StringComparison.Ordinal);
        var form = cut.Find("#spokes-invite-request-form");
        Assert.Equal("/join/tok-auth-123/request", form.GetAttribute("action"));
        Assert.DoesNotContain("id=\"spokes-desktop-qr-toggle\"", cut.Markup, StringComparison.Ordinal);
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

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler());

        private sealed class StubHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"providers":[{"id":"google","displayName":"Google"}]}""", Encoding.UTF8, "application/json")
                });
        }
    }
}
