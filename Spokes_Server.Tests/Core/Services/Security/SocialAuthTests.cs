using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Security;

public sealed class SocialAuthTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;
    private readonly IConfiguration _config;
    private readonly CoreContext _coreContext;
    private readonly HrContext _hrContext;
    private readonly EncryptionService _encryption;
    private readonly SiloService _siloService;
    private readonly SiloJoinService _siloJoinService;
    private readonly SessionService _sessionService;
    private readonly UserService _userService;
    private readonly Employee _admin;
    private readonly Employee _existingMember;

    public SocialAuthTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_SocialAuthTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "SyntheticTestMasterPass!2026",
                ["Spokes:PushRelayUrl"] = "https://relay.acme.test/api/relay-push",
                ["Spokes:PushRelayKey"] = "synthetic-relay-key"
            })
            .Build();

        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _encryption = new EncryptionService(_config);

        var companyProfileRepo = new CompanyProfileRepository(_disk, _config);
        var openIdRepo = new OpenIdAccountRepository(_disk, _config);
        var serverConfigRepo = new ServerConfigRepository(_disk, _config);
        var systemConfigRepo = new SystemConfigRepository(_disk, _config);
        var deviceSessionRepo = new DeviceSessionRepository(_disk, _config);
        var demoConfigRepo = new DemoConfigRepository(_disk, _config);
        var shareLinkRepo = new ExternalShareLinkRepository(_disk, _config);
        var shareGuestRepo = new ExternalGuestSessionRepository(_disk, _config);
        var siloRepo = new SiloRepository(_disk, _config);
        var inviteLinkRepo = new SiloInviteLinkRepository(_disk, _config);
        var joinRequestRepo = new SiloJoinRequestRepository(_disk, _config);

        var employeeRepo = new EmployeeRepository(_disk, _config);
        var teamRepo = new TeamRepository(_disk, _config);
        var calendarRepo = new CalendarEventRepository(_disk, _config);

        companyProfileRepo.Save(new CompanyProfile
        {
            CompanyName = "Acme Family",
            Edition = "Family",
            Auth = new AuthConfig
            {
                AutoCreateEmployeeOnFirstLogin = true,
                SocialAuth = new SocialAuthConfig
                {
                    Enabled = true,
                    EnabledProviders = [SocialAuthProviders.Google, SocialAuthProviders.Facebook, SocialAuthProviders.Apple],
                    GateMode = SocialAuthGateMode.CodeRequired,
                    AllowReturningMembersBypassGate = true
                }
            }
        });

        systemConfigRepo.Save(new SystemConfig
        {
            IsSetupComplete = true,
            ServerPublicUrl = "https://family.acme.test"
        });

        _admin = new Employee { Id = "emp-admin", FirstName = "Admin", LastName = "Owner", Email = "admin@acme.test", IsActive = true, IsAdmin = true };
        _existingMember = new Employee { Id = "emp-alex", FirstName = "Alex", LastName = "Tremblay", Email = "alex@acme.test", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        employeeRepo.Save(_admin);
        employeeRepo.Save(_existingMember);

        _coreContext = new CoreContext(
            companyProfileRepo,
            openIdRepo,
            serverConfigRepo,
            systemConfigRepo,
            deviceSessionRepo,
            demoConfigRepo,
            shareLinkRepo,
            shareGuestRepo,
            siloRepo,
            inviteLinkRepo,
            joinRequestRepo);

        _hrContext = new HrContext(employeeRepo, teamRepo, calendarRepo);

        var channels = new ChatChannelRepository(_disk, _config);
        var categories = new ChatCategoryRepository(_disk, _config);
        var commContext = new CommunicationContext(
            channels,
            categories,
            new ChatMessageRepository(_disk, _config, companyProfileRepo),
            new ChatReadStateRepository(_disk, _config, companyProfileRepo),
            new ReportedMessageRepository(_disk, _config),
            new AlbumRepository(_disk, _config),
            companyProfileRepo,
            new PhysicalVoiceRoomRepository(_disk, _config),
            new ChatPollRepository(_disk, _config),
            new ArrivalCheckInRepository(_disk, _config),
            new MeetingRoomRepository(_disk, _config));

        var privacy = new UserPrivacyService(companyProfileRepo, employeeRepo, teamRepo, null, siloRepo);
        _siloService = new SiloService(_coreContext, _hrContext, commContext, new SiloStateService(), new ChatStateService(), privacy);
        _siloService.EnsureDefaultSiloAndMigrate();
        _siloJoinService = new SiloJoinService(_coreContext, _hrContext, _siloService, encryptionService: _encryption);
        _sessionService = new SessionService(_coreContext, _hrContext, logger: NullLogger<SessionService>.Instance);

        var authStateProvider = new Mock<AuthenticationStateProvider>();
        authStateProvider.Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
        _userService = new UserService(authStateProvider.Object, _hrContext, _coreContext, _sessionService);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task AuthConfigAndInviteCodes_PersistAcrossDiskReload()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK), cache);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.LandingPage.PrimaryButtonLabel = "Family Portal Login";
        profile.Auth.LandingPage.PrimaryButtonMode = PrimaryLoginButtonMode.DemotedLink;
        profile.Auth.LandingPage.WelcomeSubtitle = "Welcome home!";
        profile.Auth.LandingPage.FooterText = "Welcome to the Acme Hub!";
        _coreContext.CompanyProfile.Save(profile);

        var addCodeRes = socialService.AddServerAccessCode("Parents", "SMITH-2026");
        Assert.True(addCodeRes.IsSuccess);

        var inviteRes = _siloJoinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null,
            Label: "Holiday Guests",
            AccessCode: "GUEST-99"), _admin.Id);
        Assert.True(inviteRes.IsSuccess);

        await _disk.FlushAllAsync();

        // Reload fresh repositories from disk
        var reloadedProfileRepo = new CompanyProfileRepository(_disk, _config);
        var reloadedProfile = reloadedProfileRepo.Get();
        Assert.Equal("Family Portal Login", reloadedProfile.Auth.LandingPage.PrimaryButtonLabel);
        Assert.Equal(PrimaryLoginButtonMode.DemotedLink, reloadedProfile.Auth.LandingPage.PrimaryButtonMode);
        Assert.Equal("Welcome to the Acme Hub!", reloadedProfile.Auth.LandingPage.FooterText);
        Assert.True(reloadedProfile.Auth.LandingPage.AutoRedirectWhenSocialDisabled);
        var savedCode = Assert.Single(reloadedProfile.Auth.SocialAuth.GetEffectiveServerAccessCodes());
        Assert.Equal("Parents", savedCode.Label);
        Assert.Equal("SMITH-2026", socialService.TryDecryptServerAccessCode(savedCode));

        // Access codes match case-insensitively and ignore hyphens/spaces
        var serverCodeCheck = _siloJoinService.ValidateAccessCode("smith 2026");
        Assert.True(serverCodeCheck.IsSuccess);
        Assert.True(serverCodeCheck.Value!.IsServerWideCode);

        var inviteCodeCheck = _siloJoinService.ValidateAccessCode("guest99");
        Assert.True(inviteCodeCheck.IsSuccess);
        Assert.False(inviteCodeCheck.Value!.IsServerWideCode);
        Assert.Equal(inviteRes.Value!.Link.Id, inviteCodeCheck.Value.InviteLink!.Id);

        Assert.False(_siloJoinService.ValidateAccessCode("WRONG-CODE").IsSuccess);
    }

    [Theory]
    [InlineData("{\"PrimaryButtonMode\": 0}", PrimaryLoginButtonMode.PrimaryIdp)]
    [InlineData("{\"PrimaryButtonMode\": 1, \"CustomPrimaryUrl\": \"https://legacy.acme.test/login\"}", PrimaryLoginButtonMode.PrimaryIdp)]
    [InlineData("{\"PrimaryButtonMode\": \"CustomUrl\", \"CustomPrimaryUrl\": \"https://legacy.acme.test/login\"}", PrimaryLoginButtonMode.PrimaryIdp)]
    [InlineData("{\"PrimaryButtonMode\": 2}", PrimaryLoginButtonMode.DemotedLink)]
    [InlineData("{\"PrimaryButtonMode\": \"DemotedLink\"}", PrimaryLoginButtonMode.DemotedLink)]
    [InlineData("{\"PrimaryButtonMode\": 3}", PrimaryLoginButtonMode.Hidden)]
    [InlineData("{\"PrimaryButtonMode\": \"Hidden\"}", PrimaryLoginButtonMode.Hidden)]
    [InlineData("{\"PrimaryButtonMode\": 99}", PrimaryLoginButtonMode.PrimaryIdp)]
    public void LandingPageConfig_PrimaryButtonMode_DeserializesLegacyCustomUrlSafely(
        string json,
        PrimaryLoginButtonMode expectedMode)
    {
        var parsed = System.Text.Json.JsonSerializer.Deserialize<LandingPageConfig>(json);
        Assert.NotNull(parsed);
        Assert.Equal(expectedMode, parsed!.PrimaryButtonMode);

        // Round-trip preserves canonical mode value
        var reserialized = System.Text.Json.JsonSerializer.Serialize(parsed);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<LandingPageConfig>(reserialized);
        Assert.NotNull(roundTripped);
        Assert.Equal(expectedMode, roundTripped!.PrimaryButtonMode);
    }

    [Fact]
    public async Task SocialAuthCallback_UnlinkedReturningMemberOnGatedServer_RejectedWithZeroDbWrites()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                provider = "facebook",
                providerSub = "fb-stranger-777",
                name = "Random Bot",
                email = "bot@stranger.test",
                emailVerified = true
            }), Encoding.UTF8, "application/json")
        }, cache);

        var controller = CreateController(socialService, challenges, dataProtection, out var httpContext);

        // Simulate returning-member start on gated server (gateSatisfied = false)
        var challenge = challenges.CreateChallenge(
            provider: "facebook",
            returnUrl: "/",
            deviceId: null,
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: false,
            isReturningMemberFlow: true);

        httpContext.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={challenge.BrowserCorrelationToken}";

        var result = await controller.RelayCallbackAsync("rx1.opaque.code", challenge.State, null, CancellationToken.None);
        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Contains("auth_error=account_not_found", redirect.Url, StringComparison.Ordinal);

        // Critical anti-spam invariant: ZERO OpenIdAccounts and ZERO SiloJoinRequests created!
        Assert.Empty(_coreContext.OpenIdAccounts.GetAll());
        Assert.Empty(_coreContext.SiloJoinRequests.GetAll());
    }

    [Fact]
    public async Task SocialAuthCallback_GatedNewUser_EntersPendingModerationAndLinksToExistingEmployee()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                provider = "facebook",
                providerSub = "fb-sister-42",
                name = "Sophie Tremblay",
                email = "sophie@acme.test",
                emailVerified = true
            }), Encoding.UTF8, "application/json")
        }, cache);

        var controller = CreateController(socialService, challenges, dataProtection, out var httpContext);

        // Gate satisfied (e.g. via Server Access Code)
        var challenge = challenges.CreateChallenge(
            provider: "facebook",
            returnUrl: "/chat",
            deviceId: null,
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false);
        httpContext.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={challenge.BrowserCorrelationToken}";

        var result = await controller.RelayCallbackAsync("rx1.valid.code", challenge.State, null, CancellationToken.None);
        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/access-pending", redirect.Url);

        // OpenIdAccount created unlinked with namespaced subject & Provider="facebook"
        var canonicalSub = SocialAuthService.BuildCanonicalSubject("facebook", "fb-sister-42");
        var account = _coreContext.OpenIdAccounts.GetBySub(canonicalSub);
        Assert.NotNull(account);
        Assert.Equal("facebook", account!.Provider);
        Assert.False(account.IsLinked);

        // Server-wide moderation request visible to admin even when single-silo filter is active!
        var defaultSilo = _coreContext.Silos.GetDefaultSilo()!;
        var requests = _siloJoinService.GetRequestsForManager(_admin, siloIdFilter: defaultSilo.Id, pendingOnly: true, includeServerWide: true);
        var req = Assert.Single(requests);
        Assert.Null(req.SiloId);
        Assert.Equal("facebook", req.IdentityProvider);

        // Admin approves and links this Facebook identity to existing employee _existingMember
        var approveRes = await _siloJoinService.ApproveRequestAsync(req.Id, _admin.Id, linkToExistingEmployeeId: _existingMember.Id);
        Assert.True(approveRes.IsSuccess);
        Assert.Equal(_existingMember.Id, _coreContext.OpenIdAccounts.GetBySub(canonicalSub)!.LinkedEmployeeId);
        Assert.Equal(SiloJoinResolutionKind.LinkedExistingEmployee, approveRes.Value!.ResolutionKind);
    }

    [Fact]
    public async Task SessionService_RelayedSocialSessionLogout_SkipsOidcEndSessionAndRedirectsToLandingPage()
    {
        var ctx = new DefaultHttpContext();
        var (session, _) = _sessionService.CreateSession(ctx, _existingMember.Id, deviceId: null, issueCookie: false, idToken: null, authProvider: "google");
        Assert.Equal("google", session.AuthProvider);

        var handoff = await _sessionService.InitiateLogoutAsync(ctx, session: session, revokeActiveSession: true, isMobileExplicit: false);
        Assert.Equal(LogoutHandoffType.Redirect, handoff.HandoffType);
        Assert.Equal("/authentication/login", handoff.RedirectUri);
        Assert.NotNull(_coreContext.DeviceSessions.GetById(session.Id)!.RevokedAt);
    }

    [Fact]
    public void SocialAuthChallengeService_EnforcesSingleUseCorrelationAndMobileTicketBinding()
    {
        var svc = new SocialAuthChallengeService();
        var ch = svc.CreateChallenge("google", "/", "dev-1", isMobile: false, null, null, gateSatisfied: true, isReturningMemberFlow: false);

        // Wrong correlation cookie fails (and consumes the state to prevent brute-force)
        Assert.False(svc.TryConsumeChallenge(ch.State, "wrong-cookie", out _));
        Assert.False(svc.TryConsumeChallenge(ch.State, ch.BrowserCorrelationToken, out _));

        // Mobile ticket validates deviceId + state + single-use
        var ticket = svc.CreateMobileTicket("ios-dev-1", "mstate-9", "apple", isPendingApproval: false, employeeId: _existingMember.Id);
        Assert.False(svc.TryConsumeMobileTicket(ticket.Code, "wrong-device", "mstate-9", out _));

        var ticket2 = svc.CreateMobileTicket("ios-dev-1", "mstate-9", "apple", isPendingApproval: false, employeeId: _existingMember.Id);
        Assert.True(svc.TryConsumeMobileTicket(ticket2.Code, "ios-dev-1", "mstate-9", out var consumed));
        Assert.Equal(_existingMember.Id, consumed!.EmployeeId);
        Assert.False(svc.TryConsumeMobileTicket(ticket2.Code, "ios-dev-1", "mstate-9", out _));
    }

    [Fact]
    public async Task SelfLinkAndUnlink_PersistsToDisk_AndEnforcesOwnershipPrimaryIdpAndAntiLockoutGuards()
    {
        // Seed primary OIDC account for _existingMember
        var oidcAcct = new OpenIdAccount
        {
            Sub = "casdoor-sub-alex",
            Provider = "oidc",
            Name = "Alex Tremblay",
            Email = "alex@acme.test",
            LinkedEmployeeId = _existingMember.Id
        };
        _coreContext.OpenIdAccounts.Save(oidcAcct);

        // 1. Self-link Google account
        var linkGoogle = _userService.LinkSocialAccountToEmployee(_existingMember.Id, "google", "g-1001", "Alex Tremblay", "alex.google@acme.test");
        Assert.True(linkGoogle.IsSuccess);
        Assert.Equal("google", linkGoogle.Value!.Provider);
        Assert.Equal(_existingMember.Id, linkGoogle.Value.LinkedEmployeeId);

        // 2. Collision: another user cannot steal Alex's Google account
        var stealAttempt = _userService.LinkSocialAccountToEmployee(_admin.Id, "google", "g-1001", "Admin", "admin@acme.test");
        Assert.False(stealAttempt.IsSuccess);
        Assert.Equal("ALREADY_LINKED_OTHER_USER", stealAttempt.Code);

        // 3. Primary OIDC account cannot be self-unlinked even with 2 linked accounts
        var unlinkOidc = _userService.UnlinkSocialAccountFromEmployee(_existingMember.Id, oidcAcct.Id);
        Assert.False(unlinkOidc.IsSuccess);
        Assert.Equal("CANNOT_UNLINK_PRIMARY_IDP", unlinkOidc.Code);

        // 4. Unlinking the social account succeeds when >= 2 accounts exist
        var unlinkGoogle = _userService.UnlinkSocialAccountFromEmployee(_existingMember.Id, linkGoogle.Value.Id);
        Assert.True(unlinkGoogle.IsSuccess);

        // 5. Anti-lockout: user with only 1 social account cannot unlink their last remaining sign-in method
        var soloLink = _userService.LinkSocialAccountToEmployee(_admin.Id, "facebook", "fb-admin-only", "Admin Owner", "admin@acme.test");
        Assert.True(soloLink.IsSuccess);
        var unlinkLast = _userService.UnlinkSocialAccountFromEmployee(_admin.Id, soloLink.Value!.Id);
        Assert.False(unlinkLast.IsSuccess);
        Assert.Equal("CANNOT_UNLINK_LAST_ACCOUNT", unlinkLast.Code);

        // 6. Verify disk persistence across repository reload
        await _disk.FlushAllAsync();
        var reloaded = new OpenIdAccountRepository(_disk, _config);
        Assert.Single(reloaded.GetByEmployeeId(_existingMember.Id)); // Only primary OIDC remains
        var adminAccounts = reloaded.GetByEmployeeId(_admin.Id);
        Assert.Single(adminAccounts);
        Assert.Equal("facebook", adminAccounts[0].Provider);
    }

    [Fact]
    public async Task SelfLinkCallback_RejectsSessionMismatchCsrf_AndCleansUpStalePendingRequestsOnValidLink()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                provider = "discord",
                providerSub = "disc-555",
                name = "Alex Discord",
                email = "alex.discord@acme.test",
                emailVerified = true
            }), Encoding.UTF8, "application/json")
        }, cache);

        // Enable Discord in SocialAuth config for this self-link flow
        var profileForDiscord = _coreContext.CompanyProfile.Get();
        profileForDiscord.Auth.SocialAuth.EnabledProviders.Add(SocialAuthProviders.Discord);
        _coreContext.CompanyProfile.Save(profileForDiscord);

        // Seed an unlinked Discord account + stale pending moderation request (as if user accidentally tried logging in earlier)
        var staleAcct = new OpenIdAccount
        {
            Sub = SocialAuthService.BuildCanonicalSubject("discord", "disc-555"),
            Provider = "discord",
            Name = "Alex Discord",
            Email = "alex.discord@acme.test",
            LinkedEmployeeId = string.Empty
        };
        _coreContext.OpenIdAccounts.Save(staleAcct);
        var pendingReq = await _siloJoinService.SubmitForOpenIdAccountAsync(null, staleAcct, "discord");
        Assert.True(pendingReq.IsSuccess);
        Assert.Equal(1, _siloJoinService.GetPendingRequestCountForUser(_admin, includeServerWide: true));

        // 1. CSRF / session-mismatch check: challenge initiated by _existingMember + sess-1, callback arrives under _admin + sess-2
        var controller = CreateController(socialService, challenges, dataProtection, out var httpContext);
        var (adminSession, _) = _sessionService.CreateSession(httpContext, _admin.Id, issueCookie: false);
        httpContext.User = new ClaimsPrincipal(_sessionService.BuildIdentity(_admin, adminSession.Id));

        var badChallenge = challenges.CreateChallenge(
            provider: "discord",
            returnUrl: "/chat",
            deviceId: null,
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false,
            linkTargetEmployeeId: _existingMember.Id,
            initiatingSessionId: "sess-original-alex");
        httpContext.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={badChallenge.BrowserCorrelationToken}";

        var mismatchRes = await controller.RelayCallbackAsync("rx1.code", badChallenge.State, null, CancellationToken.None);
        var mismatchRedirect = Assert.IsType<RedirectResult>(mismatchRes);
        Assert.Contains("social_link=error", mismatchRedirect.Url, StringComparison.Ordinal);
        Assert.Contains("reason=session_mismatch", mismatchRedirect.Url, StringComparison.Ordinal);
        Assert.False(_coreContext.OpenIdAccounts.GetById(staleAcct.Id)!.IsLinked);

        // 2. Valid authenticated self-link succeeds AND dismisses the stale pending Moderation request
        var (alexSession, _) = _sessionService.CreateSession(httpContext, _existingMember.Id, issueCookie: false);
        httpContext.User = new ClaimsPrincipal(_sessionService.BuildIdentity(_existingMember, alexSession.Id));

        var goodChallenge = challenges.CreateChallenge(
            provider: "discord",
            returnUrl: "/chat",
            deviceId: null,
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false,
            linkTargetEmployeeId: _existingMember.Id,
            initiatingSessionId: alexSession.Id);
        httpContext.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={goodChallenge.BrowserCorrelationToken}";

        var okRes = await controller.RelayCallbackAsync("rx1.code", goodChallenge.State, null, CancellationToken.None);
        var okRedirect = Assert.IsType<RedirectResult>(okRes);
        Assert.Contains("social_link=success", okRedirect.Url, StringComparison.Ordinal);
        Assert.Contains("provider=discord", okRedirect.Url, StringComparison.Ordinal);
        Assert.Equal(_existingMember.Id, _coreContext.OpenIdAccounts.GetById(staleAcct.Id)!.LinkedEmployeeId);
        Assert.Equal(0, _siloJoinService.GetPendingRequestCountForUser(_admin, includeServerWide: true));
    }

    [Fact]
    public async Task SocialAuthHardening_RejectsTicketPurposeConfusion_ProviderMismatch_AndDefersMobileProvisioning()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                provider = "google",
                providerSub = "g-mob-888",
                name = "Mobile Newbie",
                email = "mobile.newbie@acme.test",
                emailVerified = true
            }), Encoding.UTF8, "application/json")
        }, cache);

        var controller = CreateController(socialService, challenges, dataProtection, out _);

        // 1. Mobile callback defers OpenIdAccount creation until bound POST /spokesapi/auth/mobile/relay-exchange
        var mobChallenge = challenges.CreateChallenge(
            provider: "google",
            returnUrl: "/chat",
            deviceId: "mob-dev-99",
            isMobile: true,
            mobileState: "mstate-99",
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false);

        var cbRes = await controller.RelayCallbackAsync("rx1.mob.code", mobChallenge.State, null, CancellationToken.None);
        var cbRedirect = Assert.IsType<RedirectResult>(cbRes);
        Assert.StartsWith("spokes://auth-callback?", cbRedirect.Url, StringComparison.Ordinal);
        Assert.Empty(_coreContext.OpenIdAccounts.GetAll()); // Zero DB writes on unauthenticated GET callback!

        var parsedQuery = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(cbRedirect.Url).Query);
        var ticketCode = parsedQuery["code"].ToString();

        // Bound POST exchange now provisions the unlinked account and submits pending approval
        var exchRes = await controller.MobileRelayExchangeAsync(new SocialAuthController.MobileRelayExchangeRequest
        {
            Code = ticketCode,
            DeviceId = "mob-dev-99",
            State = "mstate-99"
        }, CancellationToken.None);
        Assert.IsType<OkObjectResult>(exchRes);
        Assert.NotNull(_coreContext.OpenIdAccounts.GetBySub(SocialAuthService.BuildCanonicalSubject("google", "g-mob-888")));

        // 2. SelfLink ticket cannot be redeemed on MobileRelayExchangeAsync (purpose confusion blocked)
        var selfLinkTicket = challenges.CreateMobileTicket(
            deviceId: "mob-dev-99",
            mobileState: "mstate-link",
            provider: "google",
            isPendingApproval: false,
            sub: SocialAuthService.BuildCanonicalSubject("google", "g-link-1"),
            providerSub: "g-link-1",
            linkTargetEmployeeId: _existingMember.Id,
            initiatingSessionId: "sess-1",
            purpose: SocialAuthTicketPurpose.SelfLink);

        var confusedRes = await controller.MobileRelayExchangeAsync(new SocialAuthController.MobileRelayExchangeRequest
        {
            Code = selfLinkTicket.Code,
            DeviceId = "mob-dev-99",
            State = "mstate-link"
        }, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(confusedRes);

        // 3. Provider mismatch on callback (challenge=apple, relay returned google) is rejected
        var mismatchChallenge = challenges.CreateChallenge(
            provider: "apple",
            returnUrl: "/",
            deviceId: null,
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false);
        controller.HttpContext.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={mismatchChallenge.BrowserCorrelationToken}";
        var mismatchRes = await controller.RelayCallbackAsync("rx1.mismatch", mismatchChallenge.State, null, CancellationToken.None);
        var mismatchRedirect = Assert.IsType<RedirectResult>(mismatchRes);
        Assert.Contains("auth_error=provider_mismatch", mismatchRedirect.Url, StringComparison.Ordinal);

        // 4. StartRelayAuthAsync fails closed when ServerPublicUrl is unset
        var sysCfg = _coreContext.SystemConfigs.Get();
        sysCfg.ServerPublicUrl = string.Empty;
        _coreContext.SystemConfigs.Save(sysCfg);
        controller.HttpContext.Request.Headers["Origin"] = "https://family.acme.test";
        var unconfiguredRes = await controller.StartRelayAuthAsync("google", "/", "mob-dev-99", "1", "mobile", "ms-1", null, CancellationToken.None);
        var statusObj = Assert.IsType<ObjectResult>(unconfiguredRes);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, statusObj.StatusCode);
    }

    [Fact]
    public async Task GetActiveSocialProvidersAsync_IntersectsLocalEnabledWithLiveRelayCapabilities_AndFailsClosed()
    {
        // Local profile has Google, Facebook, Apple enabled.
        // Case 1: Relay returns 0 configured providers -> active list is empty & landing page does not trigger from social alone.
        using (var cacheEmpty = new MemoryCache(new MemoryCacheOptions()))
        {
            var svcEmpty = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"providers":[],"turnstileAvailable":false}""", Encoding.UTF8, "application/json")
            }, cacheEmpty);

            var active = await svcEmpty.GetActiveSocialProvidersAsync();
            Assert.Empty(active);
            Assert.False(await svcEmpty.ShouldShowLandingPageAsync());
        }

        // Case 2: Relay is unreachable (503) -> fail closed with empty list.
        using (var cacheDown = new MemoryCache(new MemoryCacheOptions()))
        {
            var svcDown = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), cacheDown);
            var active = await svcDown.GetActiveSocialProvidersAsync();
            Assert.Empty(active);
            Assert.False(await svcDown.ShouldShowLandingPageAsync());
        }

        // Case 3: Relay configures Google and Discord, local enables Google/Facebook/Apple -> only Google is active.
        using (var cachePartial = new MemoryCache(new MemoryCacheOptions()))
        {
            var svcPartial = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"providers":[{"id":"google","displayName":"Google"},{"id":"discord","displayName":"Discord"}],"turnstileAvailable":true}""",
                    Encoding.UTF8,
                    "application/json")
            }, cachePartial);

            var active = await svcPartial.GetActiveSocialProvidersAsync();
            Assert.Equal([SocialAuthProviders.Google], active);
            Assert.True(await svcPartial.ShouldShowLandingPageAsync());
        }

        // Case 4: Custom labels/subtitle/footer/mode do NOT override AutoRedirectWhenSocialDisabled when 0 social providers are active.
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.LandingPage.PrimaryButtonLabel = "Login with Acme SSO";
        profile.Auth.LandingPage.WelcomeSubtitle = "Welcome!";
        profile.Auth.LandingPage.FooterText = "Custom Family Notice";
        profile.Auth.LandingPage.PrimaryButtonMode = PrimaryLoginButtonMode.DemotedLink;
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = true;
        _coreContext.CompanyProfile.Save(profile);
        using (var cacheCustom = new MemoryCache(new MemoryCacheOptions()))
        {
            var svcCustom = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"providers":[],"turnstileAvailable":false}""", Encoding.UTF8, "application/json")
            }, cacheCustom);

            Assert.Empty(await svcCustom.GetActiveSocialProvidersAsync());
            Assert.False(await svcCustom.ShouldShowLandingPageAsync());
        }

        // Case 5: Disabling AutoRedirectWhenSocialDisabled forces landing page even with 0 social providers.
        profile = _coreContext.CompanyProfile.Get();
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = false;
        _coreContext.CompanyProfile.Save(profile);
        using (var cacheNoAuto = new MemoryCache(new MemoryCacheOptions()))
        {
            var svcNoAuto = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"providers":[],"turnstileAvailable":false}""", Encoding.UTF8, "application/json")
            }, cacheNoAuto);

            Assert.Empty(await svcNoAuto.GetActiveSocialProvidersAsync());
            Assert.True(await svcNoAuto.ShouldShowLandingPageAsync());
        }
    }

    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(false, 0, true)]
    [InlineData(true, 1, true)]
    [InlineData(false, 2, true)]
    public void LandingPageConfig_ShouldShowLandingPage_IgnoresTextCustomizationWhenAutoRedirectEnabled(
        bool autoRedirectWhenSocialDisabled,
        int activeSocialProviders,
        bool expectedShowLandingPage)
    {
        var landing = new LandingPageConfig
        {
            PrimaryButtonLabel = "Login with Acme SSO",
            WelcomeSubtitle = "Bienvenue!",
            FooterText = "Acme Footer",
            PrimaryButtonMode = PrimaryLoginButtonMode.DemotedLink,
            AutoRedirectWhenSocialDisabled = autoRedirectWhenSocialDisabled
        };

        Assert.Equal(expectedShowLandingPage, landing.ShouldShowLandingPage(activeSocialProviders));
    }

    [Fact]
    public async Task SsoController_LoginAuto_AutoRedirectsCustomizedLandingPageWhenSocialDisabledAndToggleOn()
    {
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = false;
        profile.Auth.LandingPage.PrimaryButtonLabel = "Login with Acme SSO";
        profile.Auth.LandingPage.WelcomeSubtitle = "Bienvenue!";
        profile.Auth.LandingPage.FooterText = "Acme Footer";
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = true;
        _coreContext.CompanyProfile.Save(profile);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"providers":[]}""", Encoding.UTF8, "application/json")
        }, cache);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("family.acme.test");

        var ssoController = new SsoController(
            _coreContext,
            _hrContext,
            _sessionService,
            _config,
            cache,
            NullLogger<SsoController>.Instance,
            socialService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        // AutoRedirectWhenSocialDisabled = true -> challenges OIDC directly instead of showing /authentication/login
        var autoResult = await ssoController.LoginAuto("/", null, null);
        var challenge = Assert.IsType<ChallengeResult>(autoResult);
        Assert.Contains(OpenIdConnectDefaults.AuthenticationScheme, challenge.AuthenticationSchemes);

        // AutoRedirectWhenSocialDisabled = false -> redirects to /authentication/login
        profile = _coreContext.CompanyProfile.Get();
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = false;
        _coreContext.CompanyProfile.Save(profile);

        var httpContext2 = new DefaultHttpContext();
        httpContext2.Request.Scheme = "https";
        httpContext2.Request.Host = new HostString("family.acme.test");
        ssoController.ControllerContext = new ControllerContext { HttpContext = httpContext2 };

        var landingResult = await ssoController.LoginAuto("/", null, null);
        var redirect = Assert.IsType<RedirectResult>(landingResult);
        Assert.Equal("/authentication/login?returnUrl=%2F", redirect.Url);
    }

    [Fact]
    public async Task LocalTurnstileEnabled_BackwardCompatibleLegacyConfig_AndNonDestructiveToggle()
    {
        // Legacy JSON with saved keys and NO LocalTurnstileEnabled property -> stays enabled on upgrade
        const string legacyJson = """{"LocalTurnstileSiteKey":"0x4TEST_SITE","EncryptedLocalTurnstileSecretKey":"enc-secret"}""";
        var legacy = JsonSerializer.Deserialize<SocialAuthConfig>(legacyJson);
        Assert.NotNull(legacy);
        Assert.True(legacy!.HasLocalTurnstileConfigured);
        Assert.True(legacy.IsLocalTurnstileEnabled);
        Assert.True(legacy.IsLocalTurnstileActive);

        // Fresh default config (no keys, null toggle) -> disabled
        var fresh = new SocialAuthConfig();
        Assert.False(fresh.IsLocalTurnstileEnabled);
        Assert.False(fresh.IsLocalTurnstileActive);

        // Toggle ON without keys -> toggle stays ON in UI, runtime enforcement stays inactive until keys exist
        fresh.IsLocalTurnstileEnabled = true;
        Assert.True(fresh.IsLocalTurnstileEnabled);
        Assert.False(fresh.IsLocalTurnstileActive);

        // Save keys, toggle OFF, persist to disk -> credentials preserved, runtime enforcement skipped
        using var cache = new MemoryCache(new MemoryCacheOptions());
        int verifyCalls = 0;
        var socialService = CreateSocialAuthService(_ =>
        {
            verifyCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":false}""", Encoding.UTF8, "application/json")
            };
        }, cache);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = false;
        _coreContext.CompanyProfile.Save(profile);
        await _disk.FlushAllAsync();

        var reloaded = new CompanyProfileRepository(_disk, _config).Get().Auth.SocialAuth;
        Assert.Equal("1x00000000000000000000AA", reloaded.LocalTurnstileSiteKey);
        Assert.True(reloaded.HasLocalTurnstileConfigured);
        Assert.False(reloaded.IsLocalTurnstileEnabled);
        Assert.False(reloaded.IsLocalTurnstileActive);

        // Toggled OFF -> verification returns true without contacting Cloudflare
        Assert.True(await socialService.VerifyLocalTurnstileIfConfiguredAsync(null, "127.0.0.1"));
        Assert.Equal(0, verifyCalls);

        // Re-enable -> immediately active without re-entering credentials, and enforces Turnstile
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);
        Assert.True(profile.Auth.SocialAuth.IsLocalTurnstileActive);
        Assert.False(await socialService.VerifyLocalTurnstileIfConfiguredAsync("bad-token", "127.0.0.1"));
        Assert.Equal(1, verifyCalls);

        // Explicit Clear removes both keys and disables toggle
        socialService.ClearLocalTurnstileCredentials(profile.Auth.SocialAuth);
        Assert.False(profile.Auth.SocialAuth.HasLocalTurnstileConfigured);
        Assert.False(profile.Auth.SocialAuth.IsLocalTurnstileEnabled);
        Assert.False(profile.Auth.SocialAuth.IsLocalTurnstileActive);
    }

    [Fact]
    public async Task LocalTurnstileActive_GatesPrimarySsoEndpointsAndLandingPageEvenWhenSocialDisabled()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var socialService = CreateSocialAuthService(req =>
        {
            if (req.RequestUri?.AbsoluteUri == SocialAuthService.TurnstileVerifyUrl)
            {
                var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                bool ok = body.Contains("response=valid-turnstile-token", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ok ? """{"success":true}""" : """{"success":false}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"providers":[]}""") };
        }, cache);

        // Disable Social Login, enable AutoRedirectWhenSocialDisabled, and enable Local Turnstile
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = false;
        profile.Auth.LandingPage.AutoRedirectWhenSocialDisabled = true;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);

        var ssoController = new SsoController(
            _coreContext,
            _hrContext,
            _sessionService,
            _config,
            cache,
            NullLogger<SsoController>.Instance,
            socialService);

        DefaultHttpContext BuildHttpContext(string? origin = "https://family.acme.test")
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("family.acme.test");
            if (origin != null) ctx.Request.Headers.Origin = origin;
            return ctx;
        }

        // 1. /sso/login/auto routes unauthenticated visitors to /authentication/login (even with Social OFF)
        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildHttpContext() };
        var autoRes = Assert.IsType<RedirectResult>(await ssoController.LoginAuto("/chat", null, null));
        Assert.Equal("/authentication/login?returnUrl=%2Fchat", autoRes.Url);

        // 2. Direct GET /sso/login cannot bypass Turnstile -> redirects to /authentication/login
        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildHttpContext() };
        var getRes = Assert.IsType<RedirectResult>(await ssoController.Login("/chat", null));
        Assert.Equal("/authentication/login?returnUrl=%2Fchat", getRes.Url);

        // 3. POST /sso/login with cross-origin header -> rejected with csrf_rejected
        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildHttpContext("https://evil.test") };
        var csrfRes = Assert.IsType<RedirectResult>(await ssoController.LoginPost("/chat", null, "valid-turnstile-token", CancellationToken.None));
        Assert.Contains("auth_error=csrf_rejected", csrfRes.Url);

        // 4. POST /sso/login with missing/invalid token -> rejected with turnstile_failed
        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildHttpContext() };
        var badTokenRes = Assert.IsType<RedirectResult>(await ssoController.LoginPost("/chat", null, "invalid-token", CancellationToken.None));
        Assert.Contains("auth_error=turnstile_failed", badTokenRes.Url);

        // 5. POST /sso/login with valid Turnstile token -> proceeds to OIDC Challenge
        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildHttpContext() };
        var okPostRes = await ssoController.LoginPost("/chat", "dev-1", "valid-turnstile-token", CancellationToken.None);
        var challenge = Assert.IsType<ChallengeResult>(okPostRes);
        Assert.Contains(OpenIdConnectDefaults.AuthenticationScheme, challenge.AuthenticationSchemes);

        // 6. Toggling Local Turnstile OFF allows direct GET /sso/login again without erasing keys
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = false;
        _coreContext.CompanyProfile.Save(profile);
        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildHttpContext() };
        var unlockedGetRes = await ssoController.Login("/chat", null);
        Assert.IsType<ChallengeResult>(unlockedGetRes);
        Assert.True(profile.Auth.SocialAuth.HasLocalTurnstileConfigured);
    }

    [Fact]
    public async Task LocalTurnstileActive_GatesMobileAuthChallengeEndpoint()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var socialService = CreateSocialAuthService(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            bool ok = body.Contains("response=valid-mobile-turnstile", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok ? """{"success":true}""" : """{"success":false}""", Encoding.UTF8, "application/json")
            };
        }, cache);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);

        var mobileChallengeSvc = new MobileOAuthChallengeService();
        var mobileController = new MobileAuthController(
            _coreContext,
            new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)),
            _sessionService,
            _userService,
            challengeService: mobileChallengeSvc,
            socialAuthService: socialService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // Missing token -> rejected with 400 TURNSTILE_FAILED
        var rejected = await mobileController.CreateChallenge(new MobileAuthController.MobileChallengeRequest
        {
            DeviceId = "dev-mobile-1",
            TurnstileToken = ""
        });
        var badReq = Assert.IsType<BadRequestObjectResult>(rejected);
        Assert.Contains("TURNSTILE_FAILED", JsonSerializer.Serialize(badReq.Value));

        // Valid token -> succeeds and returns state + nonce
        var accepted = await mobileController.CreateChallenge(new MobileAuthController.MobileChallengeRequest
        {
            DeviceId = "dev-mobile-1",
            TurnstileToken = "valid-mobile-turnstile"
        });
        var okRes = Assert.IsType<OkObjectResult>(accepted);
        var payload = Assert.IsType<MobileAuthController.MobileChallengeResponse>(okRes.Value);
        Assert.False(string.IsNullOrWhiteSpace(payload.State));
        Assert.False(string.IsNullOrWhiteSpace(payload.Nonce));
    }

    [Fact]
    public async Task AccessCodeUnlock_WithLocalTurnstile_IssuesSingleUsePassForSocialRelayStart_AndRejectsReplay()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        int turnstileVerifyCalls = 0;

        var socialService = CreateSocialAuthService(req =>
        {
            if (req.RequestUri?.AbsoluteUri == SocialAuthService.TurnstileVerifyUrl)
            {
                turnstileVerifyCalls++;
                var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                bool ok = body.Contains("response=valid-initial-token", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ok ? """{"success":true}""" : """{"success":false}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"authorizeUrl":"https://relay.acme.test/oauth/google"}""", Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);
        Assert.True(socialService.AddServerAccessCode("Family", "ACME-2026").IsSuccess);

        // 1. Unlock with valid access code + Turnstile token -> verifies Turnstile ONCE and issues Spokes_Turnstile_Pass
        var controller = CreateController(socialService, challenges, dataProtection, out var unlockCtx);
        unlockCtx.Request.Headers.Origin = "https://family.acme.test";

        var unlockRes = Assert.IsType<RedirectResult>(await controller.UnlockWithCodeAsync("ACME-2026", "/chat", "valid-initial-token", CancellationToken.None));
        Assert.Contains("unlocked=1", unlockRes.Url, StringComparison.Ordinal);
        Assert.Equal(1, turnstileVerifyCalls);

        var unlockCookie = ExtractCookiePair(unlockCtx, SocialUnlockCookieHelper.UnlockCookieName);
        var passCookie = ExtractCookiePair(unlockCtx, SocialUnlockCookieHelper.LocalTurnstilePassCookieName);
        Assert.NotNull(unlockCookie);
        Assert.NotNull(passCookie);
        Assert.Contains("httponly", unlockCtx.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);

        // 2. Start relayed social auth using the Turnstile pass cookie and NO Turnstile token -> zero second Cloudflare verification!
        var startController = CreateController(socialService, challenges, dataProtection, out var startCtx);
        startCtx.Request.Headers.Origin = "https://family.acme.test";
        startCtx.Request.Headers.Cookie = $"{unlockCookie}; {passCookie}";

        var startRes = Assert.IsType<RedirectResult>(await startController.StartRelayAuthAsync(
            "google", "/chat", null, null, null, null, turnstileToken: "", CancellationToken.None));
        Assert.Equal("https://relay.acme.test/oauth/google", startRes.Url);
        Assert.Equal(1, turnstileVerifyCalls);
        Assert.Contains($"{SocialUnlockCookieHelper.LocalTurnstilePassCookieName}=;", startCtx.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);

        // 3. Replaying the exact same Turnstile pass cookie on a second start attempt MUST fail closed
        var replayController = CreateController(socialService, challenges, dataProtection, out var replayCtx);
        replayCtx.Request.Headers.Origin = "https://family.acme.test";
        replayCtx.Request.Headers.Cookie = $"{unlockCookie}; {passCookie}";

        var replayRes = Assert.IsType<RedirectResult>(await replayController.StartRelayAuthAsync(
            "google", "/chat", null, null, null, null, turnstileToken: "", CancellationToken.None));
        Assert.Contains("auth_error=turnstile_failed", replayRes.Url, StringComparison.Ordinal);
        Assert.Equal(1, turnstileVerifyCalls);
    }

    [Fact]
    public async Task AccessCodeUnlock_WithInvalidCode_DoesNotIssueLocalTurnstilePass()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        int turnstileVerifyCalls = 0;

        var socialService = CreateSocialAuthService(req =>
        {
            turnstileVerifyCalls++;
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            bool ok = body.Contains("response=valid-token", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok ? """{"success":true}""" : """{"success":false}""", Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);
        Assert.True(socialService.AddServerAccessCode("Family", "ACME-2026").IsSuccess);

        var controller = CreateController(socialService, challenges, dataProtection, out var badCtx);
        badCtx.Request.Headers.Origin = "https://family.acme.test";

        var badRes = Assert.IsType<RedirectResult>(await controller.UnlockWithCodeAsync("WRONG-999", "/chat", "valid-token", CancellationToken.None));
        Assert.Contains("auth_error=invalid_code", badRes.Url, StringComparison.Ordinal);
        Assert.Equal(1, turnstileVerifyCalls);
        Assert.Null(ExtractCookiePair(badCtx, SocialUnlockCookieHelper.LocalTurnstilePassCookieName));
        Assert.Null(ExtractCookiePair(badCtx, SocialUnlockCookieHelper.UnlockCookieName));

        // Retrying without a fresh Turnstile token is rejected
        var retryController = CreateController(socialService, challenges, dataProtection, out var retryCtx);
        retryCtx.Request.Headers.Origin = "https://family.acme.test";
        var retryRes = Assert.IsType<RedirectResult>(await retryController.UnlockWithCodeAsync("ACME-2026", "/chat", "", CancellationToken.None));
        Assert.Contains("auth_error=turnstile_failed", retryRes.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalTurnstilePass_ExpiresAfterTtl_InvalidatesOnSiteKeyRotation_AndStaleCookieDoesNotBlockFreshToken()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var fakeTime = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var challenges = new SocialAuthChallengeService(fakeTime);
        int verifyCalls = 0;

        var socialService = CreateSocialAuthService(req =>
        {
            verifyCalls++;
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            bool ok = body.Contains("response=fresh-valid-token", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok ? """{"success":true}""" : """{"success":false}""", Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "site-key-v1";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "secret-v1");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);

        // 1. Issued pass is valid initially
        var issueCtx = new DefaultHttpContext();
        socialService.IssueLocalTurnstilePass(issueCtx);
        var passPair = ExtractCookiePair(issueCtx, SocialUnlockCookieHelper.LocalTurnstilePassCookieName);
        Assert.NotNull(passPair);

        var checkCtx = new DefaultHttpContext();
        checkCtx.Request.Headers.Cookie = passPair;
        Assert.True(socialService.HasValidLocalTurnstilePass(checkCtx));

        // 2. Rotating the site key invalidates the pass immediately
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "site-key-v2";
        _coreContext.CompanyProfile.Save(profile);
        Assert.False(socialService.HasValidLocalTurnstilePass(checkCtx));
        Assert.False(await socialService.VerifyLocalTurnstileOrConsumePassAsync(checkCtx, "", "127.0.0.1"));

        // 3. Issue a new pass under v2 and advance clock past 10-minute TTL
        var issueCtx2 = new DefaultHttpContext();
        socialService.IssueLocalTurnstilePass(issueCtx2);
        var passPair2 = ExtractCookiePair(issueCtx2, SocialUnlockCookieHelper.LocalTurnstilePassCookieName);
        Assert.NotNull(passPair2);

        var checkCtx2 = new DefaultHttpContext();
        checkCtx2.Request.Headers.Cookie = passPair2;
        Assert.True(socialService.HasValidLocalTurnstilePass(checkCtx2));

        fakeTime.Advance(TimeSpan.FromMinutes(11));
        Assert.False(socialService.HasValidLocalTurnstilePass(checkCtx2));

        // 4. Expired pass cookie alongside a fresh valid Turnstile token still succeeds and clears the stale cookie
        var fallbackCtx = new DefaultHttpContext();
        fallbackCtx.Request.Headers.Cookie = passPair2;
        Assert.True(await socialService.VerifyLocalTurnstileOrConsumePassAsync(fallbackCtx, "fresh-valid-token", "127.0.0.1"));
        Assert.Equal(1, verifyCalls);
        Assert.Contains($"{SocialUnlockCookieHelper.LocalTurnstilePassCookieName}=;", fallbackCtx.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalTurnstilePass_AcceptedSingleUseByPrimarySsoAndMobileChallenge()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        int verifyCalls = 0;

        var socialService = CreateSocialAuthService(_ =>
        {
            verifyCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":false}""", Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = true;
        _coreContext.CompanyProfile.Save(profile);

        // 1. Primary SSO POST accepts pass once with zero Cloudflare calls, then rejects replay
        var ssoIssueCtx = new DefaultHttpContext();
        socialService.IssueLocalTurnstilePass(ssoIssueCtx);
        var ssoPassPair = ExtractCookiePair(ssoIssueCtx, SocialUnlockCookieHelper.LocalTurnstilePassCookieName)!;

        var ssoController = new SsoController(
            _coreContext,
            _hrContext,
            _sessionService,
            _config,
            cache,
            NullLogger<SsoController>.Instance,
            socialService);

        DefaultHttpContext BuildSsoCtx()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("family.acme.test");
            ctx.Request.Headers.Origin = "https://family.acme.test";
            ctx.Request.Headers.Cookie = ssoPassPair;
            return ctx;
        }

        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildSsoCtx() };
        var ssoChallenge = Assert.IsType<ChallengeResult>(await ssoController.LoginPost("/chat", "dev-1", "", CancellationToken.None));
        Assert.Contains(OpenIdConnectDefaults.AuthenticationScheme, ssoChallenge.AuthenticationSchemes);
        Assert.Equal(0, verifyCalls);

        ssoController.ControllerContext = new ControllerContext { HttpContext = BuildSsoCtx() };
        var ssoReplay = Assert.IsType<RedirectResult>(await ssoController.LoginPost("/chat", "dev-1", "", CancellationToken.None));
        Assert.Contains("auth_error=turnstile_failed", ssoReplay.Url, StringComparison.Ordinal);

        // 2. Mobile challenge endpoint accepts pass once with zero Cloudflare calls, then rejects replay
        var mobIssueCtx = new DefaultHttpContext();
        socialService.IssueLocalTurnstilePass(mobIssueCtx);
        var mobPassPair = ExtractCookiePair(mobIssueCtx, SocialUnlockCookieHelper.LocalTurnstilePassCookieName)!;

        var mobileController = new MobileAuthController(
            _coreContext,
            new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)),
            _sessionService,
            _userService,
            challengeService: new MobileOAuthChallengeService(),
            socialAuthService: socialService);

        var mobCtx1 = new DefaultHttpContext();
        mobCtx1.Request.Headers.Cookie = mobPassPair;
        mobileController.ControllerContext = new ControllerContext { HttpContext = mobCtx1 };

        var mobOk = Assert.IsType<OkObjectResult>(await mobileController.CreateChallenge(new MobileAuthController.MobileChallengeRequest
        {
            DeviceId = "dev-mobile-pass",
            TurnstileToken = ""
        }));
        var mobPayload = Assert.IsType<MobileAuthController.MobileChallengeResponse>(mobOk.Value);
        Assert.False(string.IsNullOrWhiteSpace(mobPayload.State));
        Assert.Equal(0, verifyCalls);

        var mobCtx2 = new DefaultHttpContext();
        mobCtx2.Request.Headers.Cookie = mobPassPair;
        mobileController.ControllerContext = new ControllerContext { HttpContext = mobCtx2 };

        var mobReplay = Assert.IsType<BadRequestObjectResult>(await mobileController.CreateChallenge(new MobileAuthController.MobileChallengeRequest
        {
            DeviceId = "dev-mobile-pass",
            TurnstileToken = ""
        }));
        Assert.Contains("TURNSTILE_FAILED", JsonSerializer.Serialize(mobReplay.Value));
    }

    private static string? ExtractCookiePair(HttpContext ctx, string cookieName)
    {
        foreach (var header in ctx.Response.Headers.SetCookie)
        {
            if (string.IsNullOrEmpty(header)) continue;
            var pair = header.Split(';', 2)[0];
            if (pair.StartsWith($"{cookieName}=", StringComparison.Ordinal))
            {
                return pair;
            }
        }
        return null;
    }

    private sealed class TestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public async Task MobileRelaySelfLink_PersistsToDiskAndRaisesOpenIdAccountEvents()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");

        // Seed existing primary OIDC account so we can link Google and later unlink it
        var primaryAccount = new OpenIdAccount
        {
            Id = "oidc-primary-alex",
            Sub = "oidc|alex-primary",
            Provider = "oidc",
            Name = "Alex Tremblay",
            Email = "alex@acme.test",
            LinkedEmployeeId = _existingMember.Id,
            LastLoginAt = DateTime.UtcNow
        };
        _coreContext.OpenIdAccounts.Save(primaryAccount);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.AllowUserSelfLinking = true;
        _coreContext.CompanyProfile.Save(profile);

        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                provider = "google",
                providerSub = "google-alex-9001",
                name = "Alex Tremblay",
                email = "alex.social@example.test",
                emailVerified = true
            }), Encoding.UTF8, "application/json")
        }, cache, challenges);

        var controller = CreateController(socialService, challenges, dataProtection, out var httpContext);
        var (session, _) = _sessionService.CreateSession(httpContext, _existingMember.Id, "dev-android-1", issueCookie: false);
        var principal = new ClaimsPrincipal(_sessionService.BuildIdentity(_existingMember, session.Id));
        httpContext.User = principal;
        httpContext.Request.Headers.Origin = "https://family.acme.test";

        var savedAccountIds = new List<string>();
        var deletedAccountIds = new List<string>();
        _coreContext.OpenIdAccounts.OnSaved += acct => savedAccountIds.Add(acct.Id);
        _coreContext.OpenIdAccounts.OnDeleted += acct => deletedAccountIds.Add(acct.Id);

        // 1. Create mobile self-link challenge bound to the active employee & session
        var challenge = challenges.CreateChallenge(
            provider: "google",
            returnUrl: "/chat?client=mobile",
            deviceId: "dev-android-1",
            isMobile: true,
            mobileState: "mob-state-1",
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false,
            linkTargetEmployeeId: _existingMember.Id,
            initiatingSessionId: session.Id);

        // 2. Relay callback redirects to spokes://auth-callback?code=...&state=mob-state-1&mode=relay_link
        var callbackRes = Assert.IsType<RedirectResult>(await controller.RelayCallbackAsync(
            "relay-code-123", challenge.State, null, CancellationToken.None));
        Assert.StartsWith("spokes://auth-callback?", callbackRes.Url, StringComparison.Ordinal);
        var callbackUri = new Uri(callbackRes.Url);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(callbackUri.Query);
        Assert.Equal("relay_link", query["mode"].ToString());
        Assert.Equal("mob-state-1", query["state"].ToString());
        var linkCode = query["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(linkCode));

        // 3. Complete mobile link via HTTP POST /spokesapi/auth/mobile/relay-link
        var completeRes = Assert.IsType<OkObjectResult>(controller.MobileRelayLinkComplete(new SocialAuthController.MobileRelayExchangeRequest
        {
            Code = linkCode,
            DeviceId = "dev-android-1",
            State = "mob-state-1"
        }));
        var linkedAccounts = _coreContext.OpenIdAccounts.GetByEmployeeId(_existingMember.Id);
        var googleAccount = Assert.Single(linkedAccounts, a => string.Equals(a.Provider, "google", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("alex.social@example.test", googleAccount.Email);
        Assert.Contains(googleAccount.Id, savedAccountIds);

        // 4. Verify persistence across fresh repository reload from disk
        await _disk.FlushAllAsync();
        var reloadedAccounts = new OpenIdAccountRepository(_disk, _config).GetByEmployeeId(_existingMember.Id);
        Assert.Contains(reloadedAccounts, a => a.Id == googleAccount.Id && a.Email == "alex.social@example.test");

        // 5. Unlink triggers OnDeleted event
        var unlinkRes = _userService.UnlinkSocialAccountFromEmployee(_existingMember.Id, googleAccount.Id);
        Assert.True(unlinkRes.IsSuccess);
        Assert.Contains(googleAccount.Id, deletedAccountIds);
    }

    [Fact]
    public async Task CapacitorInitJs_StartSocialRelayLink_DeliversAcrossDisconnectZombieCancelErrorAndDispose()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var scriptPath = Path.Combine(serverRoot, "wwwroot", "js", "capacitor-init.js");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_social_link_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var scriptDest = Path.Combine(tempDir, "capacitor-init.js");
            File.Copy(scriptPath, scriptDest);

            const string runnerScript = """
                import assert from 'node:assert/strict';
                import fs from 'node:fs';
                import vm from 'node:vm';

                const winListeners = new Map();
                const windowMock = {
                    location: {
                        origin: 'https://family.acme.test',
                        href: 'https://family.acme.test/chat?client=mobile',
                        pathname: '/chat',
                        search: '?client=mobile',
                        replace() {}
                    },
                    Capacitor: {
                        isNativePlatform: () => true,
                        Plugins: {
                            SsoAuth: {
                                login: async () => { throw new Error('unconfigured'); }
                            }
                        }
                    },
                    pushNotifications: {
                        getDeviceId: async () => 'dev-android-test'
                    },
                    _blazorDisconnected: false,
                    _isServerRestarting: false,
                    _reloadInProgress: false,
                    __spokesBlazorSocket: { readyState: 1 },
                    spokesResume: {
                        verifyCalls: [],
                        probeCalls: [],
                        verifyCircuitAlive(promise, force, reason) {
                            this.verifyCalls.push({ force, reason });
                        },
                        probeCircuitLiveness(reason) {
                            this.probeCalls.push(reason);
                        }
                    },
                    addEventListener(type, fn) {
                        if (!winListeners.has(type)) winListeners.set(type, []);
                        winListeners.get(type).push(fn);
                    },
                    removeEventListener(type, fn) {
                        const list = winListeners.get(type);
                        if (!list) return;
                        const idx = list.indexOf(fn);
                        if (idx >= 0) list.splice(idx, 1);
                    },
                    dispatchEvent(evt) {
                        const list = (winListeners.get(evt.type) || []).slice();
                        for (const fn of list) fn(evt);
                    }
                };

                globalThis.window = windowMock;
                Object.defineProperty(globalThis, 'navigator', {
                    value: { userAgent: 'Mozilla/5.0 Android Capacitor' },
                    configurable: true
                });
                globalThis.document = {
                    readyState: 'complete',
                    cookie: '',
                    addEventListener() {}
                };
                globalThis.localStorage = { getItem: () => null, setItem() {} };
                globalThis.sessionStorage = { getItem: () => null, setItem() {} };
                globalThis.CustomEvent = class CustomEvent {
                    constructor(type, init) {
                        this.type = type;
                        this.detail = init?.detail;
                    }
                };

                const src = fs.readFileSync('./capacitor-init.js', 'utf8');
                vm.runInThisContext(src, { filename: 'capacitor-init.js' });

                const flushMicrotasks = async () => {
                    for (let i = 0; i < 8; i++) {
                        await new Promise(r => setTimeout(r, 5));
                    }
                };

                let fetchHandler = async () => ({ ok: false, json: async () => ({}) });
                globalThis.fetch = (url, opts) => fetchHandler(url, opts);

                // 1. Disconnected socket during AuthTab: startSocialRelayLink returns immediately,
                //    HTTP /relay-link succeeds while Blazor is disconnected, then spokes:blazor-connected flushes once.
                let resolveSsoLogin;
                windowMock.Capacitor.Plugins.SsoAuth.login = ({ expectedState }) =>
                    new Promise((resolve) => { resolveSsoLogin = () => resolve({ url: `spokes://auth-callback?code=c1&state=${expectedState}&mode=relay_link` }); });

                fetchHandler = async (url, opts) => {
                    if (String(url).startsWith('/sso/relay/link/start/')) {
                        const params = new URLSearchParams(opts.body);
                        return { ok: true, json: async () => ({ authorizeUrl: 'https://relay.acme.test/go', state: params.get('mobileState') }) };
                    }
                    if (url === '/spokesapi/auth/mobile/relay-link') {
                        return { ok: true, json: async () => ({ linked: true, provider: 'google', email: 'alex@example.test' }) };
                    }
                    throw new Error('Unexpected fetch: ' + url);
                };

                const delivered1 = [];
                const dotNetRef1 = {
                    invokeMethodAsync: async (method, payload) => {
                        delivered1.push({ method, payload });
                    }
                };

                const start1 = windowMock.startSocialRelayLink('google', { attemptId: 'att-1', returnUrl: '/chat?client=mobile' }, dotNetRef1);
                assert.equal(start1.started, true, 'Must return immediately without blocking on SsoAuth.login');
                assert.equal(start1.mode, 'mobile');
                await flushMicrotasks();

                // Simulate Android backgrounding dropping the Blazor WebSocket before AuthTab returns
                windowMock._blazorDisconnected = true;
                windowMock.__spokesBlazorSocket = { readyState: 3 };
                resolveSsoLogin();
                await flushMicrotasks();

                assert.equal(delivered1.length, 0, 'Must defer delivery while Blazor circuit is disconnected');

                // Simulate Blazor.reconnect() restoring the circuit
                windowMock._blazorDisconnected = false;
                windowMock.__spokesBlazorSocket = { readyState: 1 };
                windowMock.dispatchEvent(new CustomEvent('spokes:blazor-connected'));
                await flushMicrotasks();

                assert.equal(delivered1.length, 1, 'Must flush pending completion on spokes:blazor-connected');
                assert.equal(delivered1[0].method, 'OnMobileSocialLinkCompleted');
                assert.equal(delivered1[0].payload.attemptId, 'att-1');
                assert.equal(delivered1[0].payload.ok, true);
                assert.equal(delivered1[0].payload.provider, 'google');

                // Subsequent reconnects must NOT re-deliver an already acknowledged result
                windowMock.dispatchEvent(new CustomEvent('spokes:blazor-connected'));
                await flushMicrotasks();
                assert.equal(delivered1.length, 1);

                // 2. Half-open zombie socket: first invokeMethodAsync rejects (and reconnect fires during flush),
                //    verifyCircuitAlive is called, and result is automatically re-delivered on reconnect.
                windowMock.Capacitor.Plugins.SsoAuth.login = async ({ expectedState }) =>
                    ({ url: `spokes://auth-callback?code=c2&state=${expectedState}&mode=relay_link` });

                let zombieAttempts = 0;
                const delivered2 = [];
                const dotNetRef2 = {
                    invokeMethodAsync: async (method, payload) => {
                        zombieAttempts++;
                        if (zombieAttempts === 1) {
                            // Simulate reconnect completing right as the stale socket invoke rejects
                            windowMock.dispatchEvent(new CustomEvent('spokes:blazor-connected'));
                            throw new Error('Connection closed with an error.');
                        }
                        delivered2.push({ method, payload });
                    }
                };

                windowMock.spokesResume.verifyCalls.length = 0;
                const start2 = windowMock.startSocialRelayLink('google', { attemptId: 'att-2' }, dotNetRef2);
                assert.equal(start2.started, true);
                assert.equal(start2.mode, 'mobile');
                await flushMicrotasks();

                assert.ok(windowMock.spokesResume.verifyCalls.some(c => c.reason === 'social-link-delivery'), 'Must verify circuit liveness on delivery');
                assert.equal(zombieAttempts, 2, 'Must retry automatically when reconnect occurs during failed zombie flush');
                assert.equal(delivered2.length, 1);
                assert.equal(delivered2[0].payload.attemptId, 'att-2');
                assert.equal(delivered2[0].payload.ok, true);

                // 3. User cancellation delivers provider_cancelled cleanly
                windowMock.Capacitor.Plugins.SsoAuth.login = async () => { throw new Error('User cancelled login'); };
                const delivered3 = [];
                const dotNetRef3 = { invokeMethodAsync: async (m, p) => delivered3.push(p) };
                windowMock.startSocialRelayLink('apple', { attemptId: 'att-3' }, dotNetRef3);
                await flushMicrotasks();
                assert.equal(delivered3.length, 1);
                assert.equal(delivered3[0].attemptId, 'att-3');
                assert.equal(delivered3[0].ok, false);
                assert.equal(delivered3[0].error, 'provider_cancelled');

                // 4. Server HTTP error maps code + message cleanly
                windowMock.Capacitor.Plugins.SsoAuth.login = async ({ expectedState }) =>
                    ({ url: `spokes://auth-callback?code=c4&state=${expectedState}&mode=relay_link` });
                fetchHandler = async (url, opts) => {
                    if (String(url).startsWith('/sso/relay/link/start/')) {
                        const params = new URLSearchParams(opts.body);
                        return { ok: true, json: async () => ({ authorizeUrl: 'https://relay.acme.test/go', state: params.get('mobileState') }) };
                    }
                    return { ok: false, json: async () => ({ code: 'ALREADY_LINKED_OTHER_USER', message: 'Linked elsewhere' }) };
                };
                const delivered4 = [];
                const dotNetRef4 = { invokeMethodAsync: async (m, p) => delivered4.push(p) };
                windowMock.startSocialRelayLink('google', { attemptId: 'att-4' }, dotNetRef4);
                await flushMicrotasks();
                assert.equal(delivered4.length, 1);
                assert.equal(delivered4[0].ok, false);
                assert.equal(delivered4[0].error, 'already_linked_other_user');
                assert.equal(delivered4[0].message, 'Linked elsewhere');

                // 5. Disposed DotNetObjectReference stops retrying cleanly
                let disposedAttempts = 0;
                const disposedRef = {
                    invokeMethodAsync: async () => {
                        disposedAttempts++;
                        throw new Error('There is no tracked object with id 42.');
                    }
                };
                windowMock.startSocialRelayLink('google', { attemptId: 'att-5' }, disposedRef);
                await flushMicrotasks();
                assert.equal(disposedAttempts, 1);
                windowMock.dispatchEvent(new CustomEvent('spokes:blazor-connected'));
                await flushMicrotasks();
                assert.equal(disposedAttempts, 1, 'Disposed dialog ref must not be retried on reconnect');

                // 6. clearSocialRelayLinkListener suppresses delivery after dialog closes while AuthTab is open
                let resolvePendingAfterClose;
                windowMock.Capacitor.Plugins.SsoAuth.login = ({ expectedState }) =>
                    new Promise((resolve) => { resolvePendingAfterClose = () => resolve({ url: `spokes://auth-callback?code=c6&state=${expectedState}&mode=relay_link` }); });
                const delivered6 = [];
                const dotNetRef6 = { invokeMethodAsync: async (m, p) => delivered6.push(p) };
                windowMock.startSocialRelayLink('google', { attemptId: 'att-6' }, dotNetRef6);
                await flushMicrotasks();
                windowMock.clearSocialRelayLinkListener(dotNetRef6);
                resolvePendingAfterClose();
                await flushMicrotasks();
                assert.equal(delivered6.length, 0, 'Cleared listener must not receive stale completion');

                // 7. Missing SsoAuth plugin fails fast synchronously
                windowMock.Capacitor.Plugins.SsoAuth = null;
                const failStart = windowMock.startSocialRelayLink('google', { attemptId: 'att-7' }, dotNetRef1);
                assert.equal(failStart.started, false);
                assert.equal(failStart.error, 'unavailable');

                // 8. Desktop RFC 8252 loopback linking resolves via SpokesDesktopNative fallback (even before SpokesBridge copy)
                windowMock.isCapacitorNative = () => false;
                let desktopStartBody = '';
                let desktopLinkEndpoint = '';
                let desktopOpenedUrl = '';
                windowMock.SpokesBridge = {};
                windowMock.SpokesDesktopNative = {
                    getDeviceId: async () => 'desk_native_link_1',
                    externalAuth: {
                        beginSession: async (state) => ({ sessionId: 'sess-desk-1', callbackPort: 49321, state }),
                        launchAndAwait: async (sessionId, authorizeUrl) => {
                            desktopOpenedUrl = authorizeUrl;
                            return { ok: true, code: 'desk-link-code-1', state: desktopExpectedState, mode: 'relay_link' };
                        },
                        cancelSession: async () => {}
                    }
                };
                let desktopExpectedState = '';
                fetchHandler = async (url, opts) => {
                    if (String(url) === '/sso/relay/link/start/discord') {
                        desktopStartBody = String(opts.body);
                        const params = new URLSearchParams(desktopStartBody);
                        desktopExpectedState = params.get('mobileState');
                        return { ok: true, json: async () => ({ authorizeUrl: 'https://push.spokes.sh/api/relay-auth/gate?token=rg1.desklink', state: desktopExpectedState }) };
                    }
                    if (url === '/spokesapi/auth/native/relay-link') {
                        desktopLinkEndpoint = url;
                        return { ok: true, json: async () => ({ linked: true, provider: 'discord', email: 'alex.discord@example.test' }) };
                    }
                    throw new Error('Unexpected desktop fetch: ' + url);
                };

                const delivered8 = [];
                const dotNetRef8 = { invokeMethodAsync: async (m, p) => delivered8.push({ m, p }) };
                const start8 = windowMock.startSocialRelayLink('discord', { attemptId: 'att-8', returnUrl: '/chat', allowWebFormFallback: true }, dotNetRef8);
                assert.deepEqual(start8, { started: true, mode: 'desktop' });
                await flushMicrotasks();

                const startParams8 = new URLSearchParams(desktopStartBody);
                assert.equal(startParams8.get('mode'), 'desktop');
                assert.equal(startParams8.get('callbackPort'), '49321');
                assert.equal(startParams8.get('deviceId'), 'desk_native_link_1');
                assert.equal(desktopOpenedUrl, 'https://push.spokes.sh/api/relay-auth/gate?token=rg1.desklink');
                assert.equal(desktopLinkEndpoint, '/spokesapi/auth/native/relay-link');
                assert.equal(delivered8.length, 1);
                assert.equal(delivered8[0].p.ok, true);
                assert.equal(delivered8[0].p.provider, 'discord');

                // 9. Explicit cancelSocialRelayLink cancels the pending Desktop loopback session cleanly
                let cancelCalledWith = null;
                let resolvePendingDesktop;
                windowMock.SpokesDesktopNative.externalAuth = {
                    beginSession: async () => ({ sessionId: 'sess-desk-cancel', callbackPort: 49322 }),
                    launchAndAwait: async () => new Promise((resolve) => { resolvePendingDesktop = resolve; }),
                    cancelSession: async (sid) => {
                        cancelCalledWith = sid;
                        if (resolvePendingDesktop) resolvePendingDesktop({ ok: false, error: 'provider_cancelled' });
                    }
                };
                const delivered9 = [];
                const dotNetRef9 = { invokeMethodAsync: async (m, p) => delivered9.push(p) };
                const start9 = windowMock.startSocialRelayLink('discord', { attemptId: 'att-9', returnUrl: '/chat', allowWebFormFallback: true }, dotNetRef9);
                assert.deepEqual(start9, { started: true, mode: 'desktop' });
                await flushMicrotasks();
                windowMock.cancelSocialRelayLink();
                await flushMicrotasks();
                assert.equal(cancelCalledWith, 'sess-desk-cancel');
                assert.equal(delivered9.length, 1);
                assert.equal(delivered9[0].ok, false);
                assert.equal(delivered9[0].error, 'provider_cancelled');

                // 10. Standard Web fallback dynamically submits POST /sso/relay/link/start/{provider} when no native bridge exists
                windowMock.SpokesBridge = {};
                windowMock.SpokesDesktopNative = null;
                let submittedForm = null;
                globalThis.document.body = {
                    appendChild: (el) => { el._appended = true; }
                };
                globalThis.document.createElement = (tag) => {
                    const el = { tagName: tag.toUpperCase(), style: {}, children: [], appendChild(c) { this.children.push(c); }, submit() { submittedForm = this; } };
                    return el;
                };
                const start10 = windowMock.startSocialRelayLink('google', { attemptId: 'att-10', returnUrl: '/chat', allowWebFormFallback: true }, dotNetRef9);
                assert.deepEqual(start10, { started: true, mode: 'web_form' });
                assert.ok(submittedForm, 'Web fallback must submit a POST form');
                assert.equal(submittedForm.method, 'POST');
                assert.equal(submittedForm.action, '/sso/relay/link/start/google');
                assert.equal(submittedForm.children[0].name, 'returnUrl');
                assert.equal(submittedForm.children[0].value, '/chat');

                console.log('CAPACITOR_SOCIAL_LINK_JS_OK');
                """;

            var runnerPath = Path.Combine(tempDir, "runner.mjs");
            await File.WriteAllTextAsync(runnerPath, runnerScript, Encoding.UTF8);

            var psi = new System.Diagnostics.ProcessStartInfo("node", runnerPath)
            {
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.True(proc.ExitCode == 0, $"Node runner failed ({proc.ExitCode}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
            Assert.Contains("CAPACITOR_SOCIAL_LINK_JS_OK", stdout);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private SocialAuthService CreateSocialAuthService(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        IMemoryCache cache,
        SocialAuthChallengeService? challengeService = null)
    {
        var httpFactory = new StubHttpClientFactory(handler);
        var trialService = new RelayTrialTicketService(_coreContext.ServerConfigs);
        var relayClient = new SpokesRelayClient(httpFactory, configuration: _config, trialTicketService: trialService);
        var licService = new LicenseValidationService(NullLogger<LicenseValidationService>.Instance, configuration: _config);
        return new SocialAuthService(_coreContext, relayClient, licService, _encryption, challengeService ?? new SocialAuthChallengeService(), httpFactory, cache, NullLogger<SocialAuthService>.Instance);
    }

    [Fact]
    public async Task PendingStatusAsync_MobilePendingApproval_UpgradesAndMintsValid90DayRefreshTokenAfterApproval()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK), cache, challenges);

        // 1. Create a pending social account & join request (new social users NEVER auto-create an Employee)
        var provision = _userService.ProvisionOrSyncOidcUser(
            "relay:apple:mom-sub-001",
            "Sophie Martin",
            "sophie@example.test",
            allowAutoCreate: false,
            provider: "apple");
        Assert.Null(provision.Employee);

        var submitRes = await _siloJoinService.SubmitForOpenIdAccountAsync(null, provision.Account, "apple");
        Assert.True(submitRes.IsSuccess);
        var joinReq = submitRes.Value!;

        var controller = CreateController(socialService, challenges, dataProtection, out var httpContext);
        var (pendingSession, _) = _sessionService.CreateSession(httpContext, provision.Account.Sub, "ios_mom_device_1", issueCookie: false, idToken: null, authProvider: "apple");

        var pendingIdentity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
        pendingIdentity.AddClaim(new Claim("sub", provision.Account.Sub));
        pendingIdentity.AddClaim(new Claim("name", provision.Account.Name));
        pendingIdentity.AddClaim(new Claim("email", provision.Account.Email));
        pendingIdentity.AddClaim(new Claim("AuthProvider", "apple"));
        pendingIdentity.AddClaim(new Claim("PendingApproval", "true"));
        pendingIdentity.AddClaim(new Claim("SessionId", pendingSession.Id));

        httpContext.User = new ClaimsPrincipal(pendingIdentity);
        httpContext.Request.Headers.Origin = "https://family.acme.test";

        // 2. Before approval -> returns status = "pending" and no refreshToken
        var beforeRes = Assert.IsType<OkObjectResult>(await controller.PendingStatusAsync(new SocialAuthController.PendingStatusRequest
        {
            IsMobile = true,
            DeviceId = "ios_mom_device_1"
        }));
        var beforeJson = JsonSerializer.Serialize(beforeRes.Value);
        Assert.Contains("\"status\":\"pending\"", beforeJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", beforeJson, StringComparison.OrdinalIgnoreCase);

        // 3. Cross-origin request is rejected with 403
        httpContext.Request.Headers.Origin = "https://evil.example.test";
        var csrfRes = Assert.IsType<ObjectResult>(await controller.PendingStatusAsync(new SocialAuthController.PendingStatusRequest
        {
            IsMobile = true,
            DeviceId = "ios_mom_device_1"
        }));
        Assert.Equal(403, csrfRes.StatusCode);
        httpContext.Request.Headers.Origin = "https://family.acme.test";

        // 4. Admin approves join request
        var approveRes = await _siloJoinService.ApproveRequestAsync(joinReq.Id, _admin.Id);
        Assert.True(approveRes.IsSuccess);

        // 5. Device mismatch is rejected with 403
        var mismatchRes = Assert.IsType<ObjectResult>(await controller.PendingStatusAsync(new SocialAuthController.PendingStatusRequest
        {
            IsMobile = true,
            DeviceId = "android_attacker_999"
        }));
        Assert.Equal(403, mismatchRes.StatusCode);

        // 6. Matching mobile device claims upgraded session + receives valid 90-day refresh token
        var afterRes = Assert.IsType<OkObjectResult>(await controller.PendingStatusAsync(new SocialAuthController.PendingStatusRequest
        {
            IsMobile = true,
            DeviceId = "ios_mom_device_1"
        }));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(afterRes.Value));
        Assert.Equal("approved", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("/chat?client=mobile", doc.RootElement.GetProperty("redirectUrl").GetString());
        var refreshToken = doc.RootElement.GetProperty("refreshToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(refreshToken));

        // 7. Minted refresh token validates against SessionService and survives disk reload
        var validated = _sessionService.ValidateToken(refreshToken!, "ios_mom_device_1");
        Assert.NotNull(validated);
        Assert.True(validated!.Value.Session.IsCapacitor);
        Assert.Equal(DeviceType.Mobile, validated.Value.Session.DeviceType);
        Assert.Equal("apple", validated.Value.Session.AuthProvider);

        await _disk.FlushAllAsync();
        var reloadedSessions = new DeviceSessionRepository(_disk, _config).GetAll();
        Assert.Contains(reloadedSessions, s => s.Id == validated.Value.Session.Id && s.IsCapacitor);
    }

    private SocialAuthController CreateController(
        SocialAuthService socialService,
        SocialAuthChallengeService challenges,
        IDataProtectionProvider dataProtection,
        out DefaultHttpContext httpContext)
    {
        var authServiceMock = new Mock<IAuthenticationService>();
        authServiceMock
            .Setup(a => a.SignInAsync(It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()))
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton(authServiceMock.Object);

        httpContext = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("family.acme.test");

        return new SocialAuthController(
            _coreContext,
            _hrContext,
            socialService,
            challenges,
            _siloJoinService,
            _userService,
            _sessionService,
            dataProtection,
            NullLogger<SocialAuthController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    [Fact]
    public async Task MultipleServerAccessCodes_AddValidateDelete_ImmediatelyPersistsAndRevokesOnlyDeletedCodeGrant()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"authorizeUrl":"https://relay.acme.test/oauth/google"}""", Encoding.UTF8, "application/json")
        }, cache, challenges);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        _coreContext.CompanyProfile.Save(profile);

        var first = socialService.AddServerAccessCode("Parents", "ALPHA-2026");
        var second = socialService.AddServerAccessCode("Cousins", "BETA-2026");
        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);

        // Duplicate code against existing server code or active invite code is rejected
        Assert.False(socialService.AddServerAccessCode("Dup", "alpha2026").IsSuccess);
        var invite = _siloJoinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null, Label: "Weekend", AccessCode: "GAMMA-99"), _admin.Id);
        Assert.True(invite.IsSuccess);
        Assert.False(socialService.AddServerAccessCode("DupInvite", "gamma-99").IsSuccess);

        // Both codes unlock independently and embed their ServerCodeId
        var c1 = CreateController(socialService, challenges, dataProtection, out var unlockCtx1);
        unlockCtx1.Request.Headers.Origin = "https://family.acme.test";
        var u1 = Assert.IsType<RedirectResult>(await c1.UnlockWithCodeAsync("ALPHA-2026", "/chat", null, CancellationToken.None));
        Assert.Contains("unlocked=1", u1.Url, StringComparison.Ordinal);
        var cookie1 = ExtractCookiePair(unlockCtx1, SocialUnlockCookieHelper.UnlockCookieName);

        var c2 = CreateController(socialService, challenges, dataProtection, out var unlockCtx2);
        unlockCtx2.Request.Headers.Origin = "https://family.acme.test";
        var u2 = Assert.IsType<RedirectResult>(await c2.UnlockWithCodeAsync("BETA-2026", "/chat", null, CancellationToken.None));
        Assert.Contains("unlocked=1", u2.Url, StringComparison.Ordinal);
        var cookie2 = ExtractCookiePair(unlockCtx2, SocialUnlockCookieHelper.UnlockCookieName);

        // Delete first code -> immediately persisted & invalidates cookie1 while cookie2 stays valid
        Assert.True(socialService.DeleteServerAccessCode(first.Value!.Id).IsSuccess);
        await _disk.FlushAllAsync();

        var reloaded = new CompanyProfileRepository(_disk, _config).Get();
        var remaining = Assert.Single(reloaded.Auth.SocialAuth.GetEffectiveServerAccessCodes());
        Assert.Equal(second.Value!.Id, remaining.Id);
        Assert.False(_siloJoinService.ValidateAccessCode("ALPHA-2026").IsSuccess);
        Assert.True(_siloJoinService.ValidateAccessCode("BETA-2026").IsSuccess);

        var start1 = CreateController(socialService, challenges, dataProtection, out var startCtx1);
        startCtx1.Request.Headers.Origin = "https://family.acme.test";
        startCtx1.Request.Headers.Cookie = cookie1!;
        var res1 = Assert.IsType<RedirectResult>(await start1.StartRelayAuthAsync("google", "/chat", null, null, null, null, null, CancellationToken.None));
        Assert.Contains("auth_error=invite_required", res1.Url, StringComparison.Ordinal);

        var start2 = CreateController(socialService, challenges, dataProtection, out var startCtx2);
        startCtx2.Request.Headers.Origin = "https://family.acme.test";
        startCtx2.Request.Headers.Cookie = cookie2!;
        var res2 = Assert.IsType<RedirectResult>(await start2.StartRelayAuthAsync("google", "/chat", null, null, null, null, null, CancellationToken.None));
        Assert.Equal("https://relay.acme.test/oauth/google", res2.Url);
    }

    [Fact]
    public async Task LegacySingleServerAccessCode_ValidatesAndMigratesAutomaticallyOnAdd()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK), cache);

        // Simulate legacy server-v* company_profile.json with only single ServerAccessCodeHash/EncryptedServerAccessCode
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.ServerAccessCodes = [];
        profile.Auth.SocialAuth.ServerAccessCodeHash = SiloJoinService.ComputeAccessCodeHash("LEGACY-2025");
        profile.Auth.SocialAuth.EncryptedServerAccessCode = _encryption.Encrypt("LEGACY-2025");
        _coreContext.CompanyProfile.Save(profile);

        Assert.True(_siloJoinService.ValidateAccessCode("legacy-2025").IsSuccess);
        Assert.Single(socialService.GetServerAccessCodes());

        // Adding a new code migrates the legacy code into ServerAccessCodes and clears legacy fields
        var added = socialService.AddServerAccessCode("New Group", "NEW-2026");
        Assert.True(added.IsSuccess);

        await _disk.FlushAllAsync();
        var reloaded = new CompanyProfileRepository(_disk, _config).Get().Auth.SocialAuth;
        Assert.Equal(string.Empty, reloaded.ServerAccessCodeHash);
        Assert.Equal(string.Empty, reloaded.EncryptedServerAccessCode);
        Assert.Equal(2, reloaded.ServerAccessCodes.Count);
        Assert.True(_siloJoinService.ValidateAccessCode("LEGACY-2025").IsSuccess);
        Assert.True(_siloJoinService.ValidateAccessCode("NEW-2026").IsSuccess);
    }

    [Fact]
    public async Task StartRelayAuth_WithFormInviteToken_SatisfiesInviteGateWithoutPriorCookie()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"authorizeUrl":"https://relay.acme.test/oauth/google"}""", Encoding.UTF8, "application/json")
        }, cache, challenges);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.InviteLinkRequired;
        _coreContext.CompanyProfile.Save(profile);

        var createdInvite = _siloJoinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null, Label: "Unified Login Test"), _admin.Id);
        Assert.True(createdInvite.IsSuccess);

        // No Spokes_Pending_Silo_Invite cookie set — inviteToken submitted directly via form field
        var controller = CreateController(socialService, challenges, dataProtection, out var ctx);
        ctx.Request.Headers.Origin = "https://family.acme.test";

        var result = Assert.IsType<RedirectResult>(await controller.StartRelayAuthAsync(
            "google", $"/join/{createdInvite.Value!.RawToken}", null, null, null, null, null,
            CancellationToken.None, inviteToken: createdInvite.Value.RawToken));
        Assert.Equal("https://relay.acme.test/oauth/google", result.Url);

        // Invalid token must fail closed
        var badController = CreateController(socialService, challenges, dataProtection, out var badCtx);
        badCtx.Request.Headers.Origin = "https://family.acme.test";
        var badResult = Assert.IsType<RedirectResult>(await badController.StartRelayAuthAsync(
            "google", "/join/bad-token", null, null, null, null, null,
            CancellationToken.None, inviteToken: "nonexistent-token"));
        Assert.Contains("auth_error=invite_required", badResult.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResponseHeadersMiddleware_JoinRouteUsesSameOriginReferrerPolicy_WhileExternalShareKeepsNoReferrer()
    {
        var joinCtx = await InvokeResponseHeadersMiddlewareAsync("/join/sample-invite-token");
        Assert.Equal("same-origin", joinCtx.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("noindex, nofollow, noarchive", joinCtx.Response.Headers["X-Robots-Tag"].ToString());

        var shareCtx = await InvokeResponseHeadersMiddlewareAsync("/s/sample-share-token");
        Assert.Equal("no-referrer", shareCtx.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("noindex, nofollow, noarchive", shareCtx.Response.Headers["X-Robots-Tag"].ToString());
    }

    [Fact]
    public async Task RelayCallback_SendsBoundServerPublicCallbackUrlAndProvider_IgnoringSpoofedHostHeader()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        string? capturedExchangeJson = null;

        var socialService = CreateSocialAuthService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/relay-auth/exchange", StringComparison.Ordinal))
            {
                capturedExchangeJson = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        provider = "google",
                        providerSub = "g-bound-user-1",
                        name = "Alex Tremblay",
                        email = "alex@acme.test",
                        emailVerified = true
                    }), Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"authorizeUrl":"https://accounts.google.com/o/oauth2/v2/auth?state=ra1.enc"}""", Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        _coreContext.OpenIdAccounts.Save(new OpenIdAccount
        {
            Sub = SocialAuthService.BuildCanonicalSubject("google", "g-bound-user-1"),
            Provider = "google",
            LinkedEmployeeId = _existingMember.Id,
            Name = "Alex Tremblay",
            Email = "alex@acme.test"
        });

        // Start flow from legitimate server origin
        var startController = CreateController(socialService, challenges, dataProtection, out var startCtx);
        startCtx.Request.Headers.Origin = "https://family.acme.test";
        var startRes = Assert.IsType<RedirectResult>(await startController.StartRelayAuthAsync(
            "google", "/chat", null, "1", null, null, null, CancellationToken.None));
        Assert.Contains("accounts.google.com", startRes.Url, StringComparison.Ordinal);

        // Extract the correlation cookie set on start, and simulate callback with a spoofed Host header
        var setCookie = startCtx.Response.Headers.SetCookie.ToString();
        Assert.Contains(SocialUnlockCookieHelper.CorrelationCookieName, setCookie, StringComparison.Ordinal);

        var challenge = challenges.CreateChallenge(
            provider: "google",
            returnUrl: "/chat",
            deviceId: null,
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: true,
            callbackUrl: "https://family.acme.test/sso/relay/callback");

        var cbController = CreateController(socialService, challenges, dataProtection, out var cbCtx);
        cbCtx.Request.Host = new HostString("evil.attacker.test");
        cbCtx.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={challenge.BrowserCorrelationToken}";

        var cbRes = Assert.IsType<RedirectResult>(await cbController.RelayCallbackAsync(
            "rx1.sealed.code.tag", challenge.State, null, CancellationToken.None));
        Assert.Equal("/chat", cbRes.Url);

        Assert.NotNull(capturedExchangeJson);
        using var doc = JsonDocument.Parse(capturedExchangeJson!);
        Assert.Equal("https://family.acme.test/sso/relay/callback", doc.RootElement.GetProperty("callbackUrl").GetString());
        Assert.Equal("google", doc.RootElement.GetProperty("provider").GetString());
        Assert.Equal(challenge.CodeVerifier, doc.RootElement.GetProperty("codeVerifier").GetString());
    }

    [Fact]
    public async Task MobileRelayExchange_EnforcesPerIpRateLimit()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK), cache, challenges);

        var controller = CreateController(socialService, challenges, dataProtection, out var ctx);
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.88");

        var req = new SocialAuthController.MobileRelayExchangeRequest
        {
            Code = "nonexistent-code",
            DeviceId = "dev-rate-limit-1",
            State = "state-1"
        };

        for (int i = 0; i < 30; i++)
        {
            var res = await controller.MobileRelayExchangeAsync(req, CancellationToken.None);
            Assert.IsType<BadRequestObjectResult>(res);
        }

        var throttled = Assert.IsType<ObjectResult>(await controller.MobileRelayExchangeAsync(req, CancellationToken.None));
        Assert.Equal(429, throttled.StatusCode);
    }

    private static async Task<DefaultHttpContext> InvokeResponseHeadersMiddlewareAsync(string path)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var appBuilder = new Microsoft.AspNetCore.Builder.ApplicationBuilder(services);
        Spokes_Server.Core.Extensions.SpokesMiddlewareExtensions.UseSpokesResponseHeaders(appBuilder);
        Microsoft.AspNetCore.Builder.RunExtensions.Run(appBuilder, async ctx =>
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync("ok");
        });

        var pipeline = appBuilder.Build();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Path = path;

        var responseFeature = new TestResponseStartFeature();
        httpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(responseFeature);
        httpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>(
            new StreamResponseBodyFeature(new MemoryStream()));

        await pipeline(httpContext);
        await responseFeature.FireOnStartingAsync();
        return httpContext;
    }

    [Theory]
    [InlineData(false, SocialAuthGateMode.Open, false)]
    [InlineData(false, SocialAuthGateMode.CodeRequired, false)]
    [InlineData(false, SocialAuthGateMode.InviteLinkRequired, false)]
    [InlineData(false, SocialAuthGateMode.InviteLinkOrCode, false)]
    [InlineData(true, SocialAuthGateMode.Open, false)]
    [InlineData(true, SocialAuthGateMode.CodeRequired, true)]
    [InlineData(true, SocialAuthGateMode.InviteLinkRequired, false)]
    [InlineData(true, SocialAuthGateMode.InviteLinkOrCode, true)]
    public void SocialAuthConfig_IsAccessCodeGateActive_RequiresEnabledAndCodeAcceptingGateMode(
        bool enabled,
        SocialAuthGateMode gateMode,
        bool expected)
    {
        var config = new SocialAuthConfig
        {
            Enabled = enabled,
            GateMode = gateMode
        };

        Assert.Equal(expected, config.IsAccessCodeGateActive);
    }

    [Fact]
    public void SocialAuthConfig_LegacyUseRelayTurnstileProperty_DeserializesCleanly()
    {
        const string legacyJson = """
        {
          "Enabled": true,
          "EnabledProviders": ["google", "discord"],
          "GateMode": 0,
          "AllowReturningMembersBypassGate": true,
          "AllowUserSelfLinking": true,
          "UseRelayTurnstile": false,
          "LocalTurnstileEnabled": false,
          "LocalTurnstileSiteKey": "1x00000000000000000000AA"
        }
        """;

        var deserialized = JsonSerializer.Deserialize<SocialAuthConfig>(legacyJson);

        Assert.NotNull(deserialized);
        Assert.True(deserialized!.Enabled);
        Assert.Contains("google", deserialized.EnabledProviders);
        Assert.Equal("1x00000000000000000000AA", deserialized.LocalTurnstileSiteKey);
        Assert.False(deserialized.IsLocalTurnstileEnabled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(1023)]
    [InlineData(65536)]
    public async Task StartRelayAuth_DesktopMode_RejectsInvalidCallbackPorts(int? badPort)
    {
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.EnabledProviders = [SocialAuthProviders.Google, SocialAuthProviders.Discord];
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.Open;
        _coreContext.CompanyProfile.Save(profile);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"authorizeUrl":"https://push.spokes.sh/api/relay-auth/gate?token=rg1.test"}""", Encoding.UTF8, "application/json")
        }, cache, challenges);

        var controller = CreateController(socialService, challenges, dataProtection, out var ctx);
        ctx.Request.Headers.Origin = "https://family.acme.test";

        var res = Assert.IsType<BadRequestObjectResult>(await controller.StartRelayAuthAsync(
            "discord", "/chat", "desk_alpha_1", null, "desktop", "desk_state_1", null,
            CancellationToken.None, inviteToken: null, callbackPort: badPort));

        Assert.Equal(400, res.StatusCode);
        Assert.Contains("INVALID_CALLBACK_PORT", JsonSerializer.Serialize(res.Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopLoopbackSocialLogin_EndToEnd_RedirectsToLoopbackAndEstablishesDesktopCookies()
    {
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.EnabledProviders = [SocialAuthProviders.Google, SocialAuthProviders.Discord];
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.Open;
        _coreContext.CompanyProfile.Save(profile);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        string? capturedRelayState = null;

        var socialService = CreateSocialAuthService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/relay-auth/start", StringComparison.Ordinal))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                capturedRelayState = doc.RootElement.GetProperty("clientState").GetString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"authorizeUrl":"https://push.spokes.sh/api/relay-auth/gate?token=rg1.desk"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    provider = "discord",
                    providerSub = "disc-desktop-user-1",
                    name = "Alex Tremblay",
                    email = "alex@acme.test",
                    emailVerified = true
                }), Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        _coreContext.OpenIdAccounts.Save(new OpenIdAccount
        {
            Sub = SocialAuthService.BuildCanonicalSubject("discord", "disc-desktop-user-1"),
            Provider = "discord",
            LinkedEmployeeId = _existingMember.Id,
            Name = "Alex Tremblay",
            Email = "alex@acme.test"
        });

        // 1. Desktop starts social login with mode=desktop and an ephemeral loopback port
        var startController = CreateController(socialService, challenges, dataProtection, out var startCtx);
        startCtx.Request.Headers.Origin = "https://family.acme.test";

        var startOk = Assert.IsType<OkObjectResult>(await startController.StartRelayAuthAsync(
            "discord", "/chat", "desk_workstation_42", null, "desktop", "desk_state_xyz", null,
            CancellationToken.None, inviteToken: null, callbackPort: 49201));
        var startJson = JsonSerializer.Serialize(startOk.Value);
        using var startDoc = JsonDocument.Parse(startJson);
        Assert.Equal("https://push.spokes.sh/api/relay-auth/gate?token=rg1.desk", startDoc.RootElement.GetProperty("authorizeUrl").GetString());
        Assert.Equal("desk_state_xyz", startDoc.RootElement.GetProperty("state").GetString());
        Assert.False(string.IsNullOrWhiteSpace(capturedRelayState));

        // 2. Callback arrives in OS browser (no WebView correlation cookie) -> redirects to 127.0.0.1 loopback
        var cbController = CreateController(socialService, challenges, dataProtection, out _);
        var cbRedirect = Assert.IsType<RedirectResult>(await cbController.RelayCallbackAsync(
            "rx1.sealed.code.tag", capturedRelayState, null, CancellationToken.None));
        Assert.StartsWith("http://127.0.0.1:49201/auth-callback?", cbRedirect.Url, StringComparison.Ordinal);

        var cbUri = new Uri(cbRedirect.Url);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(cbUri.Query);
        var ticketCode = query["code"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(ticketCode));
        Assert.Equal("desk_state_xyz", query["state"].ToString());
        Assert.Equal("relay", query["mode"].ToString());

        // 3. Mismatched deviceId or state must be rejected (and consumes ticket — use fresh ticket for mismatch test)
        var exchangeController = CreateController(socialService, challenges, dataProtection, out var exchangeCtx);
        var exchangeOk = Assert.IsType<OkObjectResult>(await exchangeController.MobileRelayExchangeAsync(
            new SocialAuthController.MobileRelayExchangeRequest
            {
                Code = ticketCode,
                DeviceId = "desk_workstation_42",
                State = "desk_state_xyz"
            }, CancellationToken.None));

        var exJson = JsonSerializer.Serialize(exchangeOk.Value);
        using var exDoc = JsonDocument.Parse(exJson);
        Assert.Equal("authenticated", exDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("/chat", exDoc.RootElement.GetProperty("redirectUrl").GetString());

        var setCookie = exchangeCtx.Response.Headers.SetCookie.ToString();
        Assert.Contains("Spokes_Refresh=", setCookie, StringComparison.Ordinal);
        Assert.Contains("Spokes_Device=desk_workstation_42", setCookie, StringComparison.Ordinal);

        var createdSession = _coreContext.DeviceSessions.GetAll()
            .Single(s => s.DeviceId == "desk_workstation_42" && s.RevokedAt == null);
        Assert.False(createdSession.IsCapacitor);
        Assert.Equal(Spokes_Server.Core.Models.Core.DeviceType.Desktop, createdSession.DeviceType);
        Assert.Equal("discord", createdSession.AuthProvider);

        // 4. Replay of the same one-time code must fail closed
        var replayRes = await exchangeController.MobileRelayExchangeAsync(
            new SocialAuthController.MobileRelayExchangeRequest
            {
                Code = ticketCode,
                DeviceId = "desk_workstation_42",
                State = "desk_state_xyz"
            }, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(replayRes);
    }

    [Fact]
    public async Task DesktopLoopbackSocialLogin_UnlinkedIdentity_RoutesToPendingAccess()
    {
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.Open;
        _coreContext.CompanyProfile.Save(profile);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        string? capturedRelayState = null;

        var socialService = CreateSocialAuthService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/relay-auth/start", StringComparison.Ordinal))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                capturedRelayState = doc.RootElement.GetProperty("clientState").GetString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"authorizeUrl":"https://push.spokes.sh/api/relay-auth/gate?token=rg1.pending"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    provider = "google",
                    providerSub = "google-new-desktop-user",
                    name = "Sophie Martin",
                    email = "sophie@acme.test",
                    emailVerified = true
                }), Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        var startController = CreateController(socialService, challenges, dataProtection, out var startCtx);
        startCtx.Request.Headers.Origin = "https://family.acme.test";
        Assert.IsType<OkObjectResult>(await startController.StartRelayAuthAsync(
            "google", "/chat", "desk_pending_9", null, "desktop", "desk_pending_state", null,
            CancellationToken.None, inviteToken: null, callbackPort: 49203));

        var cbController = CreateController(socialService, challenges, dataProtection, out _);
        var cbRedirect = Assert.IsType<RedirectResult>(await cbController.RelayCallbackAsync(
            "rx1.pending.code.tag", capturedRelayState, null, CancellationToken.None));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(cbRedirect.Url).Query);
        Assert.Equal("relay_pending", query["mode"].ToString());

        var exController = CreateController(socialService, challenges, dataProtection, out _);
        var exOk = Assert.IsType<OkObjectResult>(await exController.MobileRelayExchangeAsync(
            new SocialAuthController.MobileRelayExchangeRequest
            {
                Code = query["code"].ToString(),
                DeviceId = "desk_pending_9",
                State = "desk_pending_state"
            }, CancellationToken.None));

        using var exDoc = JsonDocument.Parse(JsonSerializer.Serialize(exOk.Value));
        Assert.Equal("pending", exDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("/access-pending", exDoc.RootElement.GetProperty("redirectUrl").GetString());
    }

    [Fact]
    public async Task DesktopLoopbackSelfLink_LinksSocialAccountToAuthenticatedEmployee()
    {
        var profile = _coreContext.CompanyProfile.Get();
        profile.Auth.SocialAuth.EnabledProviders = [SocialAuthProviders.Google, SocialAuthProviders.Discord];
        profile.Auth.SocialAuth.AllowUserSelfLinking = true;
        _coreContext.CompanyProfile.Save(profile);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");
        string? capturedRelayState = null;

        var socialService = CreateSocialAuthService(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/relay-auth/start", StringComparison.Ordinal))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                capturedRelayState = doc.RootElement.GetProperty("clientState").GetString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"authorizeUrl":"https://push.spokes.sh/api/relay-auth/gate?token=rg1.link"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    provider = "discord",
                    providerSub = "disc-selflink-desktop-1",
                    name = "Alex Discord",
                    email = "alex.discord@acme.test",
                    emailVerified = true
                }), Encoding.UTF8, "application/json")
            };
        }, cache, challenges);

        var activeSession = new DeviceSession
        {
            EmployeeId = _existingMember.Id,
            DeviceId = "desk_link_7",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };
        _coreContext.DeviceSessions.Save(activeSession);

        var startController = CreateController(socialService, challenges, dataProtection, out var startCtx);
        startCtx.Request.Headers.Origin = "https://family.acme.test";
        startCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("EmployeeId", _existingMember.Id),
            new Claim("SessionId", activeSession.Id)
        ], "Cookies"));

        Assert.IsType<OkObjectResult>(await startController.StartSelfLinkAsync(
            "discord", "/chat", "desk_link_7", "desktop", "desk_link_state",
            CancellationToken.None, callbackPort: 49204));

        var cbController = CreateController(socialService, challenges, dataProtection, out _);
        var cbRedirect = Assert.IsType<RedirectResult>(await cbController.RelayCallbackAsync(
            "rx1.link.code.tag", capturedRelayState, null, CancellationToken.None));
        Assert.StartsWith("http://127.0.0.1:49204/auth-callback?", cbRedirect.Url, StringComparison.Ordinal);

        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(cbRedirect.Url).Query);
        Assert.Equal("relay_link", query["mode"].ToString());

        var completeController = CreateController(socialService, challenges, dataProtection, out var completeCtx);
        completeCtx.User = startCtx.User;
        var completeOk = Assert.IsType<OkObjectResult>(completeController.MobileRelayLinkComplete(
            new SocialAuthController.MobileRelayExchangeRequest
            {
                Code = query["code"].ToString(),
                DeviceId = "desk_link_7",
                State = "desk_link_state"
            }));

        using var completeDoc = JsonDocument.Parse(JsonSerializer.Serialize(completeOk.Value));
        Assert.True(completeDoc.RootElement.GetProperty("linked").GetBoolean());
        Assert.Equal("discord", completeDoc.RootElement.GetProperty("provider").GetString());

        var linkedAccount = _coreContext.OpenIdAccounts.GetBySub(
            SocialAuthService.BuildCanonicalSubject("discord", "disc-selflink-desktop-1"));
        Assert.NotNull(linkedAccount);
        Assert.Equal(_existingMember.Id, linkedAccount!.LinkedEmployeeId);
    }

    [Fact]
    public async Task WebSocialCallback_WithDeviceId_SetsSpokesDeviceCookieForSilentRenewal()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = new SocialAuthChallengeService();
        var dataProtection = DataProtectionProvider.Create("SpokesTests");

        var socialService = CreateSocialAuthService(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                provider = "google",
                providerSub = "g-web-dev-cookie-1",
                name = "Alex Tremblay",
                email = "alex@acme.test",
                emailVerified = true
            }), Encoding.UTF8, "application/json")
        }, cache, challenges);

        _coreContext.OpenIdAccounts.Save(new OpenIdAccount
        {
            Sub = SocialAuthService.BuildCanonicalSubject("google", "g-web-dev-cookie-1"),
            Provider = "google",
            LinkedEmployeeId = _existingMember.Id,
            Name = "Alex Tremblay",
            Email = "alex@acme.test"
        });

        var challenge = challenges.CreateChallenge(
            provider: "google",
            returnUrl: "/chat",
            deviceId: "web-device-uuid-99",
            isMobile: false,
            mobileState: null,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: true,
            callbackUrl: "https://family.acme.test/sso/relay/callback");

        var cbController = CreateController(socialService, challenges, dataProtection, out var cbCtx);
        cbCtx.Request.Headers.Cookie = $"{SocialUnlockCookieHelper.CorrelationCookieName}={challenge.BrowserCorrelationToken}";

        var cbRes = Assert.IsType<RedirectResult>(await cbController.RelayCallbackAsync(
            "rx1.web.code.tag", challenge.State, null, CancellationToken.None));
        Assert.Equal("/chat", cbRes.Url);
        Assert.Contains("Spokes_Device=web-device-uuid-99", cbCtx.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);
    }

    private sealed class TestResponseStartFeature : Microsoft.AspNetCore.Http.Features.IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _callbacks = [];
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = new MemoryStream();
        public bool HasStarted { get; private set; }
        public void OnStarting(Func<object, Task> callback, object state) => _callbacks.Add((callback, state));
        public void OnCompleted(Func<object, Task> callback, object state) { }
        public async Task FireOnStartingAsync()
        {
            HasStarted = true;
            for (int i = _callbacks.Count - 1; i >= 0; i--)
            {
                await _callbacks[i].Callback(_callbacks[i].State);
            }
        }
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubMessageHandler(handler));

        private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(handler(request));
        }
    }
}
