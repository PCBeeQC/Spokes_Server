using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Storage;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Xunit;

namespace Spokes_Server.Tests.Core.Security;

[Collection("ExternalCircuitLimiterStaticState")]
public sealed class ExternalShareSecurityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;
    private readonly IConfiguration _config;
    private readonly ExternalShareLinkRepository _links;
    private readonly ExternalGuestSessionRepository _sessions;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EmployeeRepository _employees;
    private readonly MeetingRoomRepository _meetings;
    private readonly ChatChannelRepository _channels;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly Mock<LiveKitService> _liveKitMock;
    private readonly VoiceStateService _voiceState;
    private readonly MeetingShareProvider _meetingProvider;
    private readonly EncryptionService _encryption;
    private readonly ExternalShareService _shareService;
    private readonly MeetingService _meetingService;
    private readonly Employee _hostUser;

    public ExternalShareSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spokes_extshare_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "test-master-password-12345"
            })
            .Build();
        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);

        _links = new ExternalShareLinkRepository(_disk, _config);
        _sessions = new ExternalGuestSessionRepository(_disk, _config);
        _companyProfile = new CompanyProfileRepository(_disk, _config);
        _employees = new EmployeeRepository(_disk, _config);
        _meetings = new MeetingRoomRepository(_disk, _config);
        _channels = new ChatChannelRepository(_disk, _config);
        _systemConfigs = new SystemConfigRepository(_disk, _config);

        var profile = _companyProfile.GetOrCreate();
        profile.Meetings.Enabled = true;
        profile.ExternalShare.Enabled = true;
        profile.ExternalShare.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeMeeting] = true;
        profile.ExternalShare.AllowGuestVoiceChannelInvites = true;
        _companyProfile.Save(profile);

        var sys = _systemConfigs.Get();
        sys.LiveKitApiKey = "test-livekit-api-key-123456";
        sys.LiveKitApiSecret = "test-livekit-api-secret-very-long-key-value-1234567890";
        _systemConfigs.Save(sys);

        _hostUser = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            Email = "alex@example.test",
            IsActive = true,
            Permissions =
            [
                AppPermissions.Chat.Use,
                AppPermissions.Chat.ViewInviteLinks,
                AppPermissions.Chat.CreateInviteLinks,
                AppPermissions.Meetings.View,
                AppPermissions.Meetings.Create
            ]
        };
        _employees.Save(_hostUser);

        _liveKitMock = new Mock<LiveKitService>(NullLogger<LiveKitService>.Instance, null!);
        _liveKitMock
            .Setup(l => l.RemoveParticipantByRoomNameAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()))
            .Returns(Task.CompletedTask);
        _liveKitMock
            .Setup(l => l.DeleteRoomAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()))
            .Returns(Task.CompletedTask);

        var teams = new TeamRepository(_disk, _config);
        var commCtx = new CommunicationContext(_channels, null!, null!, null!, null!, null!, _companyProfile, meetingRooms: _meetings);
        var hrCtx = new HrContext(_employees, teams, null!);
        var chatAuth = new ChatAuthorizationService(commCtx, hrCtx);
        var privacyService = new UserPrivacyService(_companyProfile, _employees, teams);
        var coreCtx = new CoreContext(_companyProfile, null!, null!, _systemConfigs, null!, null!, externalShareLinks: _links, externalGuestSessions: _sessions);
        var db = new Database(hrCtx, commCtx, coreCtx);
        _meetingProvider = new MeetingShareProvider(db, _liveKitMock.Object, chatAuth, privacyService);

        _encryption = new EncryptionService(_config);
        _shareService = new ExternalShareService(
            coreCtx, hrCtx, [_meetingProvider], _encryption);

        _voiceState = new VoiceStateService();
        var meetingAuth = new MeetingAuthorizationService(db, _shareService, _voiceState, chatAuth, privacyService);
        _meetingService = new MeetingService(
            db, _shareService, _voiceState, _liveKitMock.Object, meetingAuth, chatAuth);
    }

    [Fact]
    public async Task ExternalSharePrincipal_CannotPassDefaultPolicyOrInternalPermissions()
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Family Call"));
        Assert.True(created.IsSuccess);

        var redeemed = await _shareService.RedeemAsync(created.Value!.Share.RawToken, passcode: null, remoteIp: "198.51.100.10");
        Assert.True(redeemed.IsSuccess);

        var guestIdentity = _shareService.BuildGuestIdentity(redeemed.Value!.Link, redeemed.Value.Session);
        var guestPrincipal = new ClaimsPrincipal(guestIdentity);

        // 1. Guest principal must have ZERO EmployeeId / Role / Permission claims
        Assert.Null(guestPrincipal.FindFirst("EmployeeId"));
        Assert.Null(guestPrincipal.FindFirst(ClaimTypes.Role));
        Assert.Null(guestPrincipal.FindFirst("Permission"));

        // 2. DefaultPolicy strictly requires "Smart" + "EmployeeId" -> guest must FAIL bare [Authorize]
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder("Smart")
                .RequireAuthenticatedUser()
                .RequireClaim("EmployeeId")
                .Build();
        });
        using var sp = services.BuildServiceProvider();
        var authz = sp.GetRequiredService<IAuthorizationService>();
        var policyProvider = sp.GetRequiredService<IAuthorizationPolicyProvider>();
        var defaultPolicy = await policyProvider.GetDefaultPolicyAsync();
        var defaultPolicyResult = await authz.AuthorizeAsync(guestPrincipal, resource: null, defaultPolicy);
        Assert.False(defaultPolicyResult.Succeeded);

        // 3. PermissionAuthorizationHandler must reject guest for any internal permission
        var permHandler = new PermissionAuthorizationHandler(_employees);
        var permContext = new AuthorizationHandlerContext(
            [new PermissionRequirement(AppPermissions.Chat.Use)],
            guestPrincipal,
            resource: null);
        await permHandler.HandleAsync(permContext);
        Assert.False(permContext.HasSucceeded);
    }

    [Fact]
    public async Task ExternalShareAuthorizationHandler_BlocksCrossShareIdorAccess()
    {
        var meetingA = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Room Alpha"));
        var meetingB = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Room Beta"));
        Assert.True(meetingA.IsSuccess);
        Assert.True(meetingB.IsSuccess);

        var redeemedA = await _shareService.RedeemAsync(meetingA.Value!.Share.RawToken, null, "198.51.100.20");
        Assert.True(redeemedA.IsSuccess);
        var guestPrincipalA = new ClaimsPrincipal(_shareService.BuildGuestIdentity(redeemedA.Value!.Link, redeemedA.Value.Session));

        var req = new ExternalShareRequirement(
            targetResourceType: ExternalShareCapabilities.ResourceTypeMeeting,
            requiredCapability: ExternalShareCapabilities.Meeting.Join,
            routeIdKey: "shareId");

        // Accessing Share A succeeds
        var ctxA = new DefaultHttpContext();
        ctxA.Request.RouteValues["shareId"] = meetingA.Value.Share.Link.Id;
        var handlerA = new ExternalShareAuthorizationHandler(_shareService, new HttpContextAccessor { HttpContext = ctxA });
        var authCtxA = new AuthorizationHandlerContext([req], guestPrincipalA, ctxA);
        await handlerA.HandleAsync(authCtxA);
        Assert.True(authCtxA.HasSucceeded);

        // Accessing Share B with Share A's cookie MUST FAIL (anti-IDOR)
        var ctxB = new DefaultHttpContext();
        ctxB.Request.RouteValues["shareId"] = meetingB.Value.Share.Link.Id;
        var handlerB = new ExternalShareAuthorizationHandler(_shareService, new HttpContextAccessor { HttpContext = ctxB });
        var authCtxB = new AuthorizationHandlerContext([req], guestPrincipalA, ctxB);
        await handlerB.HandleAsync(authCtxB);
        Assert.False(authCtxB.HasSucceeded);
    }

    [Fact]
    public async Task TokenAndPasscode_PersistAcrossReload_AndNeverStorePlaintextOnDisk()
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Secret Sync",
            Passcode: "S3cr3tPass!"));
        Assert.True(created.IsSuccess);

        var rawToken = created.Value!.Share.RawToken;
        var redeemed = await _shareService.RedeemAsync(rawToken, "S3cr3tPass!", "198.51.100.30");
        Assert.True(redeemed.IsSuccess);
        var rawSessionToken = redeemed.Value!.RawSessionToken;

        await _disk.FlushAllAsync();

        // Disk files must never contain raw token, raw passcode, or raw guest session token
        var allJsonFiles = Directory.GetFiles(Path.Combine(_tempDir, "ExternalShares"), "*.json", SearchOption.AllDirectories);
        Assert.NotEmpty(allJsonFiles);
        foreach (var file in allJsonFiles)
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(rawToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain("S3cr3tPass!", text, StringComparison.Ordinal);
            Assert.DoesNotContain(rawSessionToken, text, StringComparison.Ordinal);
        }

        // Reload fresh repositories from disk and verify validation still works
        var reloadedLinks = new ExternalShareLinkRepository(_disk, _config);
        var reloadedSessions = new ExternalGuestSessionRepository(_disk, _config);
        var reloadedCoreCtx = new CoreContext(_companyProfile, null!, null!, _systemConfigs, null!, null!, externalShareLinks: reloadedLinks, externalGuestSessions: reloadedSessions);
        var reloadedHrCtx = new HrContext(_employees, null!, null!);
        var reloadedService = new ExternalShareService(
            reloadedCoreCtx, reloadedHrCtx, [_meetingProvider], _encryption);

        Assert.NotNull(reloadedService.ResolveActiveLinkByRawToken(rawToken));
        Assert.NotNull(reloadedService.ValidateGuestSession(rawSessionToken));
        var revealedAfterReload = reloadedService.RevealShareRelativeUrl(created.Value.Share.Link.Id, _hostUser);
        Assert.True(revealedAfterReload.IsSuccess);
        Assert.Equal($"/s/{rawToken}", revealedAfterReload.Value);
    }

    [Fact]
    public void ShortCode_RequiresPasscodeOrLobby_FailsClosedOtherwise()
    {
        // Unguarded short code (Lobby OFF + no Passcode) must be rejected
        var unguarded = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Open Room",
            RequireLobby: false,
            Passcode: null,
            UseShortCode: true));
        Assert.False(unguarded.IsSuccess);
        Assert.Equal("SHORT_CODE_REQUIRES_GUARD", unguarded.Code);

        // Short code with Lobby ON succeeds
        var withLobby = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Lobby Room",
            RequireLobby: true,
            Passcode: null,
            UseShortCode: true));
        Assert.True(withLobby.IsSuccess);
        Assert.True(withLobby.Value!.Share.Link.IsShortCode);

        // Short code with Passcode (even if Lobby OFF) succeeds
        var withPasscode = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Passcode Room",
            RequireLobby: false,
            Passcode: "4829",
            UseShortCode: true));
        Assert.True(withPasscode.IsSuccess);
    }

    [Fact]
    public async Task GlobalKillSwitch_CreatorBan_AndRevocation_ImmediatelyInvalidateGuestSession()
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Standup"));
        Assert.True(created.IsSuccess);
        var redeemed = await _shareService.RedeemAsync(created.Value!.Share.RawToken, null, "198.51.100.40");
        Assert.True(redeemed.IsSuccess);

        var rawSession = redeemed.Value!.RawSessionToken;
        var principal = new ClaimsPrincipal(_shareService.BuildGuestIdentity(redeemed.Value.Link, redeemed.Value.Session));
        Assert.True(_shareService.IsGuestPrincipalValid(principal));

        // 1. Global kill switch blocks immediately
        var profile = _companyProfile.Get();
        profile.ExternalShare.Enabled = false;
        _companyProfile.Save(profile);
        Assert.Null(_shareService.ValidateGuestSession(rawSession));
        Assert.False(_shareService.IsGuestPrincipalValid(principal));

        // Re-enable -> valid again
        profile.ExternalShare.Enabled = true;
        _companyProfile.Save(profile);
        Assert.True(_shareService.IsGuestPrincipalValid(principal));

        // 2. Creator ban blocks immediately
        _hostUser.IsBanned = true;
        _employees.Save(_hostUser);
        Assert.False(_shareService.IsGuestPrincipalValid(principal));

        // Unban -> valid again
        _hostUser.IsBanned = false;
        _employees.Save(_hostUser);
        Assert.True(_shareService.IsGuestPrincipalValid(principal));

        // 3. Explicit revocation invalidates permanently
        var revokeRes = await _shareService.RevokeGrantAsync(created.Value.Share.Link.Id, _hostUser);
        Assert.True(revokeRes.IsSuccess);
        Assert.False(_shareService.IsGuestPrincipalValid(principal));
        Assert.Null(_shareService.ValidateGuestSession(rawSession));
    }

    [Fact]
    public async Task PasscodeBruteForce_TriggersLockout()
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Protected Call",
            Passcode: "998877"));
        Assert.True(created.IsSuccess);
        var rawToken = created.Value!.Share.RawToken;

        for (int i = 0; i < 10; i++)
        {
            var bad = await _shareService.RedeemAsync(rawToken, "wrong-pass", "198.51.100.55");
            Assert.False(bad.IsSuccess);
            Assert.Equal("INVALID_PASSCODE", bad.Code);
        }

        // 11th attempt even with CORRECT passcode is locked out
        var locked = await _shareService.RedeemAsync(rawToken, "998877", "198.51.100.55");
        Assert.False(locked.IsSuccess);
        Assert.Equal("PASSCODE_LOCKED", locked.Code);
    }

    [Fact]
    public async Task RevealShareRelativeUrl_AuthorizesCreatorViewerManagerAndAdmin_DeniesUsersWithoutMeetingsView()
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Family Call"));
        Assert.True(created.IsSuccess);
        var linkId = created.Value!.Share.Link.Id;
        var expectedPath = $"/s/{created.Value.Share.RawToken}";

        var noMeetingsUser = new Employee
        {
            Id = "emp-sophie",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@example.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _employees.Save(noMeetingsUser);

        var meetingViewer = new Employee
        {
            Id = "emp-viewer",
            FirstName = "Claire",
            LastName = "Bouchard",
            Email = "claire@example.test",
            IsActive = true,
            Permissions = [AppPermissions.Meetings.View]
        };
        _employees.Save(meetingViewer);

        var adminUser = new Employee
        {
            Id = "emp-admin",
            FirstName = "Morgan",
            LastName = "Roy",
            Email = "morgan@example.test",
            IsActive = true,
            IsAdmin = true
        };
        _employees.Save(adminUser);

        // Creator can reveal
        var creatorReveal = _shareService.RevealShareRelativeUrl(linkId, _hostUser);
        Assert.True(creatorReveal.IsSuccess);
        Assert.Equal(expectedPath, creatorReveal.Value);

        // Discoverable member with Meetings.View can reveal/copy active meeting invite link
        var viewerReveal = _shareService.RevealShareRelativeUrl(linkId, meetingViewer);
        Assert.True(viewerReveal.IsSuccess);
        Assert.Equal(expectedPath, viewerReveal.Value);

        // Admin can reveal
        var adminReveal = _shareService.RevealShareRelativeUrl(linkId, adminUser);
        Assert.True(adminReveal.IsSuccess);
        Assert.Equal(expectedPath, adminReveal.Value);

        // Member without Meetings.View is denied
        var otherReveal = _shareService.RevealShareRelativeUrl(linkId, noMeetingsUser);
        Assert.False(otherReveal.IsSuccess);
        Assert.Equal("FORBIDDEN", otherReveal.Code);

        // Revoked link cannot be revealed
        var revoke = await _shareService.RevokeGrantAsync(linkId, _hostUser);
        Assert.True(revoke.IsSuccess);
        var afterRevoke = _shareService.RevealShareRelativeUrl(linkId, _hostUser);
        Assert.False(afterRevoke.IsSuccess);
        Assert.Equal("NOT_FOUND", afterRevoke.Code);
    }

    [Theory]
    [InlineData("chan-42", "channel-chan-42")]
    [InlineData("meeting-abc123", "meeting-abc123")]
    public void LiveKitGetRoomName_PreservesMeetingRoomPrefixWithoutDoublePrefixing(string roomKey, string expectedLiveKitRoomName)
    {
        Assert.Equal(expectedLiveKitRoomName, LiveKitService.GetRoomName(roomKey));
    }

    [Fact]
    public async Task ExternalShareBlazorHydration_PrefersExternalShareOnGuestRoutes_WhileKeepingMemberTabsOnSmart()
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Hybrid Test"));
        Assert.True(created.IsSuccess);
        var redeemed = await _shareService.RedeemAsync(created.Value!.Share.RawToken, null, "198.51.100.70");
        Assert.True(redeemed.IsSuccess);
        var guestPrincipal = new ClaimsPrincipal(_shareService.BuildGuestIdentity(redeemed.Value!.Link, redeemed.Value.Session));

        var authServiceMock = new Mock<IAuthenticationService>();
        authServiceMock
            .Setup(a => a.AuthenticateAsync(It.IsAny<HttpContext>(), ExternalShareAuthConstants.SchemeName))
            .ReturnsAsync(AuthenticateResult.Success(new AuthenticationTicket(guestPrincipal, ExternalShareAuthConstants.SchemeName)));

        var sp = new ServiceCollection()
            .AddSingleton(authServiceMock.Object)
            .BuildServiceProvider();

        var appBuilder = new ApplicationBuilder(sp);
        appBuilder.UseSpokesExternalShareBlazorHydration();
        appBuilder.Run(_ => Task.CompletedTask);
        var pipeline = appBuilder.Build();

        ClaimsPrincipal BuildMemberPrincipal() =>
            new(new ClaimsIdentity([new Claim("EmployeeId", _hostUser.Id)], "Cookies"));

        // 1. Same browser (already logged in as member) navigating to /s/app/meeting/{id} -> MUST switch to ExternalShare
        var guestAppCtx = new DefaultHttpContext { RequestServices = sp, User = BuildMemberPrincipal() };
        guestAppCtx.Request.Path = $"/s/app/meeting/{created.Value.Share.Link.Id}";
        guestAppCtx.Request.Headers.Cookie = $"{ExternalShareAuthConstants.CookieName}={redeemed.Value.RawSessionToken}";
        await pipeline(guestAppCtx);
        Assert.Equal(ExternalShareAuthConstants.SchemeName, guestAppCtx.User.Identity?.AuthenticationType);

        // 2. Same browser opening /_blazor?extshare=1 from guest tab -> MUST switch to ExternalShare
        var guestCircuitCtx = new DefaultHttpContext { RequestServices = sp, User = BuildMemberPrincipal() };
        guestCircuitCtx.Request.Path = "/_blazor";
        guestCircuitCtx.Request.QueryString = new QueryString("?extshare=1");
        guestCircuitCtx.Request.Headers.Cookie = $"{ExternalShareAuthConstants.CookieName}={redeemed.Value.RawSessionToken}";
        await pipeline(guestCircuitCtx);
        Assert.Equal(ExternalShareAuthConstants.SchemeName, guestCircuitCtx.User.Identity?.AuthenticationType);

        // 3. Same browser opening normal member /_blazor tab (no extshare=1) -> MUST stay on member principal
        var memberCircuitCtx = new DefaultHttpContext { RequestServices = sp, User = BuildMemberPrincipal() };
        memberCircuitCtx.Request.Path = "/_blazor";
        memberCircuitCtx.Request.Headers.Cookie = $"{ExternalShareAuthConstants.CookieName}={redeemed.Value.RawSessionToken}";
        await pipeline(memberCircuitCtx);
        Assert.Equal("Cookies", memberCircuitCtx.User.Identity?.AuthenticationType);
        Assert.Equal(_hostUser.Id, memberCircuitCtx.User.FindFirst("EmployeeId")?.Value);

        // 4. Incognito guest opening /_blazor (unauthenticated Smart) -> MUST hydrate ExternalShare
        var anonCircuitCtx = new DefaultHttpContext { RequestServices = sp };
        anonCircuitCtx.Request.Path = "/_blazor";
        anonCircuitCtx.Request.Headers.Cookie = $"{ExternalShareAuthConstants.CookieName}={redeemed.Value.RawSessionToken}";
        await pipeline(anonCircuitCtx);
        Assert.Equal(ExternalShareAuthConstants.SchemeName, anonCircuitCtx.User.Identity?.AuthenticationType);
    }

    [Fact]
    public async Task GetActiveLinksForResource_EnforcesChatViewCreateModeratorAndSettingsPermissions()
    {
        var voiceChanA = new ChatChannel { Id = "vc-alpha", Name = "Voice Alpha", IsVoiceChannel = true };
        var voiceChanB = new ChatChannel { Id = "vc-beta", Name = "Voice Beta", IsVoiceChannel = true };
        _channels.Save(voiceChanA);
        _channels.Save(voiceChanB);

        var createOnlyUser = new Employee
        {
            Id = "emp-sophie-vc",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie.vc@example.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.CreateInviteLinks]
        };
        var viewOnlyUser = new Employee
        {
            Id = "emp-viewer-vc",
            FirstName = "Nadia",
            LastName = "Cote",
            Email = "nadia.vc@example.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.ViewInviteLinks]
        };
        var moderatorUser = new Employee
        {
            Id = "emp-mod-vc",
            FirstName = "Marc",
            LastName = "Gagnon",
            Email = "marc.vc@example.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.Moderator]
        };
        var settingsManager = new Employee
        {
            Id = "emp-settings-vc",
            FirstName = "Morgan",
            LastName = "Roy",
            Email = "morgan.vc@example.test",
            IsActive = true,
            Permissions = [AppPermissions.Admin.ManageSettings]
        };
        _employees.Save(createOnlyUser);
        _employees.Save(viewOnlyUser);
        _employees.Save(moderatorUser);
        _employees.Save(settingsManager);

        var linkAlexA = _meetingService.CreateVoiceChannelInvite(_hostUser, new CreateVoiceChannelInviteRequest("vc-alpha"));
        var linkSophieA = _meetingService.CreateVoiceChannelInvite(createOnlyUser, new CreateVoiceChannelInviteRequest("vc-alpha"));
        var linkAlexB = _meetingService.CreateVoiceChannelInvite(_hostUser, new CreateVoiceChannelInviteRequest("vc-beta"));
        Assert.True(linkAlexA.IsSuccess);
        Assert.True(linkSophieA.IsSuccess);
        Assert.True(linkAlexB.IsSuccess);

        // View-only user cannot create new voice invite links
        var viewOnlyCreate = _meetingService.CreateVoiceChannelInvite(viewOnlyUser, new CreateVoiceChannelInviteRequest("vc-alpha"));
        Assert.False(viewOnlyCreate.IsSuccess);
        Assert.Equal("FORBIDDEN", viewOnlyCreate.Code);

        // Create-only user (without Chat.ViewInviteLinks) sees only their own link on vc-alpha
        var sophieViewA = _shareService.GetActiveLinksForResource(ExternalShareCapabilities.ResourceTypeMeeting, "vc-alpha", createOnlyUser);
        Assert.Single(sophieViewA);
        Assert.Equal(linkSophieA.Value!.Share!.Link.Id, sophieViewA[0].Id);
        Assert.False(_shareService.CanRevokeGrant(linkAlexA.Value!.Share!.Link, createOnlyUser));

        // View-only user sees & can copy ALL active links on vc-alpha, but cannot revoke anyone's link
        var nadiaViewA = _shareService.GetActiveLinksForResource(ExternalShareCapabilities.ResourceTypeMeeting, "vc-alpha", viewOnlyUser);
        Assert.Equal(2, nadiaViewA.Count);
        Assert.DoesNotContain(nadiaViewA, l => l.Id == linkAlexB.Value!.Share!.Link.Id);
        Assert.True(_shareService.RevealShareRelativeUrl(linkAlexA.Value.Share.Link.Id, viewOnlyUser).IsSuccess);
        Assert.False(_shareService.CanRevokeGrant(linkAlexA.Value.Share.Link, viewOnlyUser));
        Assert.False((await _shareService.RevokeGrantAsync(linkAlexA.Value.Share.Link.Id, viewOnlyUser)).IsSuccess);

        // Chat.Moderator sees all active links on accessible voice channel and CAN revoke another user's link
        var modViewA = _shareService.GetActiveLinksForResource(ExternalShareCapabilities.ResourceTypeMeeting, "vc-alpha", moderatorUser);
        Assert.Equal(2, modViewA.Count);
        Assert.True(_shareService.CanRevokeGrant(linkSophieA.Value.Share.Link, moderatorUser));
        Assert.True((await _shareService.RevokeGrantAsync(linkSophieA.Value.Share.Link.Id, moderatorUser)).IsSuccess);

        // Admin.ManageSettings handles server-wide link listing and RevokeAllActiveGrantsAsync
        var serverAll = _shareService.GetActiveLinksForUser(settingsManager, includeAll: true);
        Assert.Equal(2, serverAll.Count);
        var revokedAll = await _shareService.RevokeAllActiveGrantsAsync(settingsManager);
        Assert.Equal(2, revokedAll);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PublicShareRedeemController_CookieSecureFlagFollowsActualTransportIsHttps(bool transportIsHttps, bool expectSecureFlag)
    {
        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Cookie Test"));
        Assert.True(created.IsSuccess);

        var httpContext = new DefaultHttpContext();
        // Simulate Program.cs ServerPublicUrl HTTPS rewrite even when raw transport is HTTP
        httpContext.Request.Scheme = "https";
        httpContext.Items["Spokes.TransportIsHttps"] = transportIsHttps;

        var controller = new PublicShareRedeemController(_shareService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        var result = await controller.RedeemAsync(created.Value!.Share.RawToken, passcode: null, default);
        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal($"/s/app/meeting/{created.Value.Share.Link.Id}", redirect.Url);

        var setCookie = httpContext.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{ExternalShareAuthConstants.CookieName}=", setCookie, StringComparison.Ordinal);
        Assert.Contains("max-age=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectSecureFlag, setCookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AssemblyPageAuthorizationAudit_SeparatesGuestExternalPagesFromMemberDefaultPolicy()
    {
        var componentAssembly = typeof(Spokes_Server.ExternalPages.PublicMeetingPage).Assembly;
        var pageTypes = componentAssembly
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.GetCustomAttributes(typeof(Microsoft.AspNetCore.Components.RouteAttribute), inherit: true).Length > 0)
            .ToList();

        Assert.NotEmpty(pageTypes);

        // 1. Every /s/app/* interactive guest page MUST require ExternalShare.Session and NEVER inherit bare DefaultPolicy [Authorize]
        var externalAppPages = pageTypes
            .Where(t => t.GetCustomAttributes(typeof(Microsoft.AspNetCore.Components.RouteAttribute), inherit: true)
                .Cast<Microsoft.AspNetCore.Components.RouteAttribute>()
                .Any(r => r.Template.StartsWith("/s/app/", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.NotEmpty(externalAppPages);

        foreach (var page in externalAppPages)
        {
            var authorizeAttrs = page.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
                .Cast<AuthorizeAttribute>()
                .ToList();
            Assert.NotEmpty(authorizeAttrs);
            Assert.All(authorizeAttrs, a => Assert.Equal(ExternalShareAuthConstants.SessionPolicy, a.Policy));
            Assert.DoesNotContain(authorizeAttrs, a => string.IsNullOrWhiteSpace(a.Policy));
        }

        // 2. Every internal member page under Components.Pages that is not [AllowAnonymous] MUST still inherit [Authorize]
        var internalPages = pageTypes
            .Where(t => t.Namespace?.StartsWith("Spokes_Server.Components.Pages", StringComparison.Ordinal) == true)
            .ToList();
        Assert.NotEmpty(internalPages);

        foreach (var page in internalPages)
        {
            bool allowAnon = page.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true).Length > 0;
            if (allowAnon) continue;

            var authorizeAttrs = page.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true);
            Assert.NotEmpty(authorizeAttrs);
        }
    }

    [Fact]
    public async Task VoiceChannelInvite_SupportsNeverExpiry_AndSetsChannelInviteAttribution()
    {
        var profile = _companyProfile.Get();
        profile.ExternalShare.MaxLinkLifetime = new LinkLifetimeDuration { Unit = LinkLifetimeUnit.Never };
        _companyProfile.Save(profile);

        var voiceChan = new ChatChannel { Id = "vc-never", Name = "Family Lounge", IsVoiceChannel = true };
        _channels.Save(voiceChan);

        var created = _meetingService.CreateVoiceChannelInvite(_hostUser, new CreateVoiceChannelInviteRequest(
            ChannelId: "vc-never",
            Expiry: new LinkLifetimeDuration { Unit = LinkLifetimeUnit.Never }));
        Assert.True(created.IsSuccess);
        Assert.Null(created.Value!.Share!.Link.ExpiresAtUtc);
        Assert.True(created.Value.Share.Link.IsActive);

        var channelLanding = await _shareService.ResolveLandingAsync(created.Value.Share.RawToken);
        Assert.NotNull(channelLanding);
        Assert.True(channelLanding!.IsChannelInvite);
        Assert.Equal(string.Empty, channelLanding.Subtitle);

        // Redeeming a never-expiring link still mints a bounded 24h guest session
        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.88");
        Assert.True(redeemed.IsSuccess);
        Assert.True(redeemed.Value!.Session.ExpiresAtUtc <= DateTime.UtcNow.AddHours(24).AddMinutes(1));

        // Standalone meeting landing uses Hosted by (IsChannelInvite == false) and omits redundant subtitle when unlocked
        var standalone = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Sunday Call",
            Expiry: new LinkLifetimeDuration { Unit = LinkLifetimeUnit.Never }));
        Assert.True(standalone.IsSuccess);
        Assert.Null(standalone.Value!.Share!.Link.ExpiresAtUtc);
        var meetingLanding = await _shareService.ResolveLandingAsync(standalone.Value.Share.RawToken);
        Assert.NotNull(meetingLanding);
        Assert.False(meetingLanding!.IsChannelInvite);
        Assert.Equal(string.Empty, meetingLanding.Subtitle);
    }

    [Fact]
    public void MaxLinkLifetime_EnforcesServerCapOnTimedAndNeverExpiryLinks_AndDecouplesVoiceChannelInvites()
    {
        var voiceChan = new ChatChannel { Id = "vc-cap", Name = "Cap Test Voice", IsVoiceChannel = true };
        _channels.Save(voiceChan);

        // Server max = 2 Days -> requesting 10 Days or Never MUST be capped to <= 2 Days
        var profile = _companyProfile.Get();
        profile.ExternalShare.MaxLinkLifetime = new LinkLifetimeDuration { Value = 2, Unit = LinkLifetimeUnit.Days };
        _companyProfile.Save(profile);

        var before = DateTime.UtcNow;
        var overCapTimed = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Over Cap Timed",
            Expiry: new LinkLifetimeDuration { Value = 10, Unit = LinkLifetimeUnit.Days }));
        Assert.True(overCapTimed.IsSuccess);
        Assert.NotNull(overCapTimed.Value!.Share!.Link.ExpiresAtUtc);
        Assert.True(overCapTimed.Value.Share.Link.ExpiresAtUtc!.Value <= before.AddDays(2).AddMinutes(1));

        var overCapNever = _meetingService.CreateVoiceChannelInvite(_hostUser, new CreateVoiceChannelInviteRequest(
            ChannelId: voiceChan.Id,
            Expiry: new LinkLifetimeDuration { Unit = LinkLifetimeUnit.Never }));
        Assert.True(overCapNever.IsSuccess);
        Assert.NotNull(overCapNever.Value!.Share!.Link.ExpiresAtUtc);
        Assert.True(overCapNever.Value.Share.Link.ExpiresAtUtc!.Value <= DateTime.UtcNow.AddDays(2).AddMinutes(1));

        // Server max = 1 Year -> requesting 2 Years is capped to 1 Year; requesting 180 Days is honored
        profile.ExternalShare.MaxLinkLifetime = new LinkLifetimeDuration { Value = 1, Unit = LinkLifetimeUnit.Years };
        _companyProfile.Save(profile);

        var withinYear = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Half Year Meeting",
            Expiry: new LinkLifetimeDuration { Value = 180, Unit = LinkLifetimeUnit.Days }));
        Assert.True(withinYear.IsSuccess);
        Assert.True(withinYear.Value!.Share!.Link.ExpiresAtUtc!.Value >= DateTime.UtcNow.AddDays(179));

        var overYear = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Two Year Meeting",
            Expiry: new LinkLifetimeDuration { Value = 2, Unit = LinkLifetimeUnit.Years }));
        Assert.True(overYear.IsSuccess);
        Assert.True(overYear.Value!.Share!.Link.ExpiresAtUtc!.Value <= DateTime.UtcNow.AddYears(1).AddMinutes(1));

        // Disabling Meetings (or Guest Meeting Links) must NOT block Voice Channel Guest Invites
        profile.Meetings.Enabled = false;
        profile.ExternalShare.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeMeeting] = false;
        profile.ExternalShare.AllowGuestVoiceChannelInvites = true;
        _companyProfile.Save(profile);

        var blockedMeeting = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Blocked Meeting"));
        Assert.False(blockedMeeting.IsSuccess);

        var allowedVoiceInvite = _meetingService.CreateVoiceChannelInvite(_hostUser, new CreateVoiceChannelInviteRequest(voiceChan.Id));
        Assert.True(allowedVoiceInvite.IsSuccess);
        Assert.True(_shareService.IsLinkCurrentlyActive(allowedVoiceInvite.Value!.Share!.Link));
    }

    [Theory]
    [InlineData("/s/abc123", true, false)]
    [InlineData("/s/expired", true, false)]
    [InlineData("/s/app/meeting/xyz", false, true)]
    [InlineData("/chat", false, false)]
    public void RequestClassifier_RoutesExternalShareLandingToStaticSsrOnly(string path, bool expectedStaticSsr, bool expectedExternalApp)
    {
        var p = new PathString(path);
        Assert.Equal(expectedStaticSsr, SpokesRequestClassifier.IsStaticSsrRoute(p));
        Assert.Equal(expectedExternalApp, SpokesRequestClassifier.IsExternalShareAppRoute(p));
    }

    [Fact]
    public async Task PublicMeetingAvatarEndpoint_EnforcesAdmissionAndActiveRoomMembership_ZeroEmployeeEnumeration()
    {
        var outsider = new Employee
        {
            Id = "emp-outsider",
            FirstName = "Jordan",
            LastName = "Lee",
            Email = "jordan@example.test",
            IsActive = true
        };
        _employees.Save(outsider);

        var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest(
            Title: "Avatar Security Test",
            RequireLobby: true));
        Assert.True(created.IsSuccess);

        var link = created.Value!.Share.Link;
        var meeting = created.Value.Meeting!;
        var roomKey = LiveKitService.GetMeetingRoomName(meeting.Id);

        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.77");
        Assert.True(redeemed.IsSuccess);
        var session = redeemed.Value!.Session;

        // Place host actively in the meeting room (outsider is NOT in the room)
        _voiceState.NotifyVoiceMemberJoined(roomKey, _hostUser.Id);

        var envMock = new Mock<IWebHostEnvironment>();
        envMock.SetupGet(e => e.WebRootPath).Returns(_tempDir);
        var fileSvcMock = new Mock<IFileService>();
        var avatarGen = new AvatarGeneratorService(envMock.Object);

        var controller = new PublicMeetingController(
            _shareService,
            _employees,
            _voiceState,
            fileSvcMock.Object,
            avatarGen);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(_shareService.BuildGuestIdentity(link, session))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        // 1. Pending lobby guest MUST be rejected (403) even for active room member
        var pendingRes = controller.GetActiveParticipantAvatar(link.Id, _hostUser.Id);
        var pendingObj = Assert.IsType<ObjectResult>(pendingRes);
        Assert.Equal(StatusCodes.Status403Forbidden, pendingObj.StatusCode);

        // Admit the guest
        var admitRes = _meetingService.AdmitGuest(session.Id, _hostUser);
        Assert.True(admitRes.IsSuccess);

        // 2. Admitted guest probing an employee NOT in this room MUST receive 404 (no enumeration)
        var outsiderRes = controller.GetActiveParticipantAvatar(link.Id, outsider.Id);
        Assert.IsType<NotFoundResult>(outsiderRes);

        // 3. Admitted guest probing a guest or bot identity MUST receive 404
        Assert.IsType<NotFoundResult>(controller.GetActiveParticipantAvatar(link.Id, "guest-other"));
        Assert.IsType<NotFoundResult>(controller.GetActiveParticipantAvatar(link.Id, "bot:spokes-voice"));

        // 4. Admitted guest requesting active room member returns raw image/png bytes with no-store headers
        var okRes = controller.GetActiveParticipantAvatar(link.Id, _hostUser.Id);
        var fileRes = Assert.IsType<FileContentResult>(okRes);
        Assert.Equal("image/png", fileRes.ContentType);
        Assert.True(fileRes.FileContents.Length > 0);
        Assert.Equal("private, no-store", httpContext.Response.Headers["Cache-Control"].ToString());
        Assert.Equal("no-referrer", httpContext.Response.Headers["Referrer-Policy"].ToString());

        // 5. Once member leaves the room, avatar access revokes immediately (404)
        _voiceState.TryNotifyVoiceMemberLeft(roomKey, _hostUser.Id, expectedSessionId: null);
        Assert.IsType<NotFoundResult>(controller.GetActiveParticipantAvatar(link.Id, _hostUser.Id));
    }

    private sealed class StaticAuthStateProvider(ClaimsPrincipal user) : Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider
    {
        public override Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(user));
    }

    [Fact]
    public async Task ExternalCircuitLimiter_DisconnectReleasesSlotAndEnforcesPerSessionAndAnonymousCaps()
    {
        ExternalCircuitLimiter.ResetTrackingForTests();
        try
        {
            var profile = _companyProfile.GetOrCreate();
            profile.ExternalShare.MaxConcurrentExternalCircuits = 5;
            _companyProfile.Save(profile);

            var created = _meetingService.CreateStandaloneMeeting(_hostUser, new CreateStandaloneMeetingRequest("Circuit Test")).Value!;
            var link = created.Share.Link;
            var redeemed = (await _shareService.RedeemAsync(created.Share.RawToken, null, "203.0.113.10")).Value!;
            var guestPrincipal = new ClaimsPrincipal(_shareService.BuildGuestIdentity(link, redeemed.Session));

            // 1. Open and disconnect 6 guest circuits (greater than MaxConcurrentExternalCircuits=5):
            // releasing on OnConnectionDown prevents retained disconnected circuits from pinning global capacity.
            var limiters = new List<ExternalCircuitLimiter>();
            for (int i = 0; i < 6; i++)
            {
                var acc = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
                acc.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.10");
                var limiter = new ExternalCircuitLimiter(new StaticAuthStateProvider(guestPrincipal), _shareService, null, acc);
                var cid = $"ext-drop-{i}";
                await limiter.OnCircuitOpenedForIdAsync(cid);
                limiter.OnConnectionDownForId(cid);
                limiters.Add(limiter);
            }
            Assert.Equal(0, ExternalCircuitLimiter.ActiveCount);

            // 2. Per-GuestSessionId cap (4) blocks a 5th simultaneously connected circuit for the same session
            var activeCircuits = new List<(ExternalCircuitLimiter Limiter, string CircuitId)>();
            for (int i = 0; i < ExternalCircuitLimiter.MaxExternalCircuitsPerGuestSession; i++)
            {
                var acc = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
                acc.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.20");
                var limiter = new ExternalCircuitLimiter(new StaticAuthStateProvider(guestPrincipal), _shareService, null, acc);
                var cid = $"ext-live-{i}";
                await limiter.OnCircuitOpenedForIdAsync(cid);
                activeCircuits.Add((limiter, cid));
            }
            var extraAcc = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            extraAcc.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.20");
            var extraLimiter = new ExternalCircuitLimiter(new StaticAuthStateProvider(guestPrincipal), _shareService, null, extraAcc);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                extraLimiter.OnCircuitOpenedForIdAsync("ext-live-overflow"));

            foreach (var (limiter, cid) in activeCircuits)
                limiter.OnCircuitClosedForId(cid);

            // 3. Unauthenticated /_blazor circuits enforce per-IP cap (5)
            var anonUser = new ClaimsPrincipal(new ClaimsIdentity());
            var anonList = new List<(ExternalCircuitLimiter Limiter, string CircuitId)>();
            for (int i = 0; i < ExternalCircuitLimiter.MaxAnonymousCircuitsPerIp; i++)
            {
                var acc = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
                acc.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("198.51.100.5");
                var limiter = new ExternalCircuitLimiter(new StaticAuthStateProvider(anonUser), _shareService, null, acc);
                var cid = $"anon-{i}";
                await limiter.OnCircuitOpenedForIdAsync(cid);
                anonList.Add((limiter, cid));
            }
            var anonOverflowAcc = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            anonOverflowAcc.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("198.51.100.5");
            var anonOverflow = new ExternalCircuitLimiter(new StaticAuthStateProvider(anonUser), _shareService, null, anonOverflowAcc);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                anonOverflow.OnCircuitOpenedForIdAsync("anon-overflow"));

            foreach (var (limiter, cid) in anonList)
                limiter.OnCircuitClosedForId(cid);
        }
        finally
        {
            ExternalCircuitLimiter.ResetTrackingForTests();
        }
    }

    [Fact]
    public async Task RedeemAsync_PerLinkPasscodeLockoutBackstop_BlocksDistributedBruteForceAcrossDistinctIps()
    {
        var created = _meetingService.CreateStandaloneMeeting(
            _hostUser,
            new CreateStandaloneMeetingRequest("Passcode Call", Passcode: "secret-pass"));
        Assert.True(created.IsSuccess);
        var token = created.Value!.Share.RawToken;

        // 1. Single IP failing 10 times locks out that IP, while a different IP can still redeem
        for (int i = 0; i < 10; i++)
        {
            var wrong = await _shareService.RedeemAsync(token, "wrong-1", "198.51.100.1");
            Assert.Equal("INVALID_PASSCODE", wrong.Code);
        }
        var lockedFirstIp = await _shareService.RedeemAsync(token, "secret-pass", "198.51.100.1");
        Assert.Equal("PASSCODE_LOCKED", lockedFirstIp.Code);

        var legitimateSecondIp = await _shareService.RedeemAsync(token, "secret-pass", "198.51.100.2");
        Assert.True(legitimateSecondIp.IsSuccess);

        // 2. 15 more failed attempts spread across distinct IPs (25 total for this link) trigger the per-link backstop
        for (int i = 0; i < 15; i++)
        {
            var wrong = await _shareService.RedeemAsync(token, "wrong-dist", $"203.0.113.{10 + i}");
            Assert.Equal("INVALID_PASSCODE", wrong.Code);
        }

        // Fresh unseen IP is now blocked by the per-link backstop even with the correct passcode
        var blockedFreshIp = await _shareService.RedeemAsync(token, "secret-pass", "203.0.113.99");
        Assert.Equal("PASSCODE_LOCKED", blockedFreshIp.Code);
    }

    public void Dispose()
    {
        _disk.Dispose();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }
}
