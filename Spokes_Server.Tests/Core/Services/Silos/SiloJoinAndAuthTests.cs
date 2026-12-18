using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.Storage;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Silos;

public sealed class SiloJoinAndAuthTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;
    private readonly IConfiguration _config;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly SiloRepository _silos;
    private readonly SiloInviteLinkRepository _inviteLinks;
    private readonly SiloJoinRequestRepository _joinRequests;
    private readonly SiloCreationRequestRepository _creationRequests;
    private readonly OpenIdAccountRepository _openIdAccounts;
    private readonly ChatChannelRepository _channels;
    private readonly ChatCategoryRepository _categories;
    private readonly ChatMessageRepository _messages;
    private readonly ReportedMessageRepository _reports;
    private readonly CoreContext _coreContext;
    private readonly HrContext _hrContext;
    private readonly CommunicationContext _commContext;
    private readonly SiloService _siloService;
    private readonly SiloJoinService _joinService;
    private readonly ChatAuthorizationService _chatAuth;

    private readonly Employee _admin;
    private readonly Employee _manager;
    private readonly Employee _member;
    private readonly Employee _outsider;

    public SiloJoinAndAuthTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_SiloJoinTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "TestMasterPassword123!"
            })
            .Build();

        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _companyProfile = new CompanyProfileRepository(_disk, _config);
        _employees = new EmployeeRepository(_disk, _config);
        _teams = new TeamRepository(_disk, _config);
        _silos = new SiloRepository(_disk, _config);
        _inviteLinks = new SiloInviteLinkRepository(_disk, _config);
        _joinRequests = new SiloJoinRequestRepository(_disk, _config);
        _creationRequests = new SiloCreationRequestRepository(_disk, _config);
        _openIdAccounts = new OpenIdAccountRepository(_disk, _config);
        _channels = new ChatChannelRepository(_disk, _config);
        _categories = new ChatCategoryRepository(_disk, _config);
        _messages = new ChatMessageRepository(_disk, _config, _companyProfile);
        _reports = new ReportedMessageRepository(_disk, _config);

        _companyProfile.Save(new CompanyProfile { CompanyName = "Northstar Demo", Edition = "Family" });
        _categories.EnsureDefaultCategories();
        _channels.GetOrCreateDefaultGeneral();

        _admin = new Employee { Id = "emp-admin", FirstName = "Admin", LastName = "Owner", Email = "admin@northstar.test", IsActive = true, IsAdmin = true };
        _manager = new Employee { Id = "emp-mgr", FirstName = "Morgan", LastName = "Lead", Email = "morgan@northstar.test", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _member = new Employee { Id = "emp-mem", FirstName = "Sam", LastName = "Member", Email = "sam@northstar.test", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _outsider = new Employee { Id = "emp-out", FirstName = "Taylor", LastName = "Friend", Email = "taylor@northstar.test", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(_admin);
        _employees.Save(_manager);
        _employees.Save(_member);
        _employees.Save(_outsider);

        _coreContext = new CoreContext(
            _companyProfile,
            _openIdAccounts,
            new ServerConfigRepository(_disk, _config),
            new SystemConfigRepository(_disk, _config),
            new DeviceSessionRepository(_disk, _config),
            new DemoConfigRepository(_disk, _config),
            new ExternalShareLinkRepository(_disk, _config),
            new ExternalGuestSessionRepository(_disk, _config),
            _silos,
            _inviteLinks,
            _joinRequests,
            _creationRequests);

        _hrContext = new HrContext(_employees, _teams, new CalendarEventRepository(_disk, _config));
        _commContext = new CommunicationContext(
            _channels,
            _categories,
            _messages,
            new ChatReadStateRepository(_disk, _config, _companyProfile),
            _reports,
            new AlbumRepository(_disk, _config),
            _companyProfile,
            new PhysicalVoiceRoomRepository(_disk, _config),
            new ChatPollRepository(_disk, _config),
            new ArrivalCheckInRepository(_disk, _config),
            new MeetingRoomRepository(_disk, _config));

        var privacy = new UserPrivacyService(_companyProfile, _employees, _teams, null, _silos);
        _chatAuth = new ChatAuthorizationService(_commContext, _hrContext, privacy, null, _silos);
        _siloService = new SiloService(_coreContext, _hrContext, _commContext, new SiloStateService(), new ChatStateService(), privacy);
        _joinService = new SiloJoinService(_coreContext, _hrContext, _siloService, new SiloStateService(), privacyService: privacy);

        _siloService.EnsureDefaultSiloAndMigrate();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task InviteLink_ApprovalWorkflow_CreatesPendingRequestAndAddsMemberOnApproval()
    {
        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_member.Id],
            ManagerIds: [_manager.Id]), _admin.Id)).Value!;

        var createdLink = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: family.Id,
            Label: "Holiday Invite",
            MaxUses: 5,
            RequireApproval: true), _manager.Id);

        Assert.True(createdLink.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(createdLink.Value!.RawToken));

        var redeem = await _joinService.RedeemForEmployeeAsync(createdLink.Value.RawToken, _outsider.Id);
        Assert.True(redeem.IsSuccess);
        Assert.False(redeem.Value!.JoinedImmediately);
        Assert.NotNull(redeem.Value.JoinRequest);
        Assert.False(_siloService.IsMember(family.Id, _outsider.Id));
        Assert.Equal(1, _joinService.GetPendingRequestCountForUser(_manager, family.Id));

        var approve = await _joinService.ApproveRequestAsync(redeem.Value.JoinRequest!.Id, _manager.Id);
        Assert.True(approve.IsSuccess);
        Assert.True(_siloService.IsMember(family.Id, _outsider.Id));
        Assert.Equal(0, _joinService.GetPendingRequestCountForUser(_manager, family.Id));
    }

    [Fact]
    public async Task InviteLink_UnlinkedOpenIdAccount_SupportsCreateNewEmployeeAndAdminLinkExisting()
    {
        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_admin.Id],
            ManagerIds: [_manager.Id]), _admin.Id)).Value!;

        var link = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(SiloId: family.Id, RequireApproval: true), _manager.Id).Value!;

        // 1. Approve & Create New Employee by Silo Manager
        var newAccount = new OpenIdAccount { Id = "oidc-new", Sub = "sub-new-1", Name = "Jamie Newcomer", Email = "jamie@northstar.test" };
        _openIdAccounts.Save(newAccount);

        var submitRes = await _joinService.SubmitForOpenIdAccountAsync(link.RawToken, newAccount, "google");
        Assert.True(submitRes.IsSuccess);

        var approveCreate = await _joinService.ApproveRequestAsync(submitRes.Value!.Id, _manager.Id);
        Assert.True(approveCreate.IsSuccess);
        Assert.Equal(SiloJoinResolutionKind.CreatedNewEmployee, approveCreate.Value!.ResolutionKind);
        Assert.False(string.IsNullOrWhiteSpace(approveCreate.Value.EmployeeId));
        Assert.Equal(approveCreate.Value.EmployeeId, _openIdAccounts.GetById("oidc-new")!.LinkedEmployeeId);
        Assert.True(_siloService.IsMember(family.Id, approveCreate.Value.EmployeeId));
        Assert.False(_siloService.IsMember(SiloConstants.DefaultSiloId, approveCreate.Value.EmployeeId)); // Never leaked into Default silo!

        // 2. Approve & Link to Existing User (Admin-only)
        var secondAccount = new OpenIdAccount { Id = "oidc-alt", Sub = "sub-alt-2", Name = "Taylor Alt", Email = "taylor.alt@northstar.test" };
        _openIdAccounts.Save(secondAccount);
        var submitAlt = await _joinService.SubmitForOpenIdAccountAsync(link.RawToken, secondAccount, "facebook");
        Assert.True(submitAlt.IsSuccess);

        // Non-admin manager cannot link to an arbitrary existing employee
        var mgrLinkAttempt = await _joinService.ApproveRequestAsync(submitAlt.Value!.Id, _manager.Id, linkToExistingEmployeeId: _outsider.Id);
        Assert.False(mgrLinkAttempt.IsSuccess);

        // Admin can link the IdP account to existing employee _outsider
        var adminLink = await _joinService.ApproveRequestAsync(submitAlt.Value.Id, _admin.Id, linkToExistingEmployeeId: _outsider.Id);
        Assert.True(adminLink.IsSuccess);
        Assert.Equal(SiloJoinResolutionKind.LinkedExistingEmployee, adminLink.Value!.ResolutionKind);
        Assert.Equal(_outsider.Id, _openIdAccounts.GetById("oidc-alt")!.LinkedEmployeeId);
        Assert.True(_siloService.IsMember(family.Id, _outsider.Id));
    }

    [Fact]
    public async Task ModerationAuthorization_ScopesSiloManagersAndGivesAdminOrphanFallback()
    {
        var managedSilo = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Managed Family",
            MemberIds: [_member.Id],
            ManagerIds: [_manager.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;

        var unmanagedSilo = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Orphaned Club",
            MemberIds: [_member.Id],
            ManagerIds: [],
            CreateDefaultChannel: true), _admin.Id)).Value!;

        var managedCh = _channels.GetAll().First(c => c.SiloId == managedSilo.Id);
        var unmanagedCh = _channels.GetAll().First(c => c.SiloId == unmanagedSilo.Id);

        var reportInManaged = new ReportedMessage { Id = "rep-1", ChannelId = managedCh.Id, ReporterId = _member.Id, ReportedUserId = _member.Id, Reason = "Spam", Status = ReportedMessageStatus.Open };
        var reportInUnmanaged = new ReportedMessage { Id = "rep-2", ChannelId = unmanagedCh.Id, ReporterId = _member.Id, ReportedUserId = _member.Id, Reason = "Abuse", Status = ReportedMessageStatus.Open };
        _reports.Save(reportInManaged);
        _reports.Save(reportInUnmanaged);

        var mockChatService = new Mock<IChatService>();
        mockChatService.Setup(s => s.AdminDeleteMessageAsync(It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync(SpokesResult.Success());

        var modService = new ModerationReportService(_commContext, _hrContext, mockChatService.Object, new ChatStateService(), null, null, null, null, _chatAuth, null, null, _silos);

        // Silo Manager sees ONLY report in their managed silo
        Assert.True(modService.CanModerate(_manager));
        var mgrItems = modService.GetReportItems(viewerEmployeeId: _manager.Id);
        Assert.Single(mgrItems);
        Assert.Equal("rep-1", mgrItems[0].Report.Id);

        // Admin is NOT joined to managedSilo (which has an active manager) -> does NOT clutter admin feed
        // Admin IS given fallback visibility into unmanagedSilo (which has zero active managers)
        Assert.Equal(1, modService.GetOrphanedUnmanagedOpenReportCount(_admin.Id));
        var adminItemsWithFallback = modService.GetReportItems(viewerEmployeeId: _admin.Id, includeOrphanedUnmanagedSilos: true);
        Assert.Single(adminItemsWithFallback);
        Assert.Equal("rep-2", adminItemsWithFallback[0].Report.Id);

        var adminItemsStrictJoined = modService.GetReportItems(viewerEmployeeId: _admin.Id, includeOrphanedUnmanagedSilos: false);
        Assert.Empty(adminItemsStrictJoined);
    }

    [Fact]
    public async Task ApproveServerWideRequest_WithNoSilos_DoesNotLeakDefaultSilo_AndHonorsOpenServerDirectMessages()
    {
        var googleAccount = new OpenIdAccount
        {
            Id = "oidc-google-nosilo",
            Sub = "relay:google:g-001",
            Provider = "google",
            Name = "Noa Guest",
            Email = "noa@northstar.test"
        };
        _openIdAccounts.Save(googleAccount);

        // Server-wide social login request (SiloId == null)
        var submit = await _joinService.SubmitForOpenIdAccountAsync(rawToken: null, googleAccount, "google");
        Assert.True(submit.IsSuccess);
        Assert.Null(submit.Value!.SiloId);

        // Admin approves with 0 silos explicitly (and even if omitted, never leaks default silo)
        var approve = await _joinService.ApproveRequestAsync(
            submit.Value.Id,
            _admin.Id,
            assignedSiloIds: []);
        Assert.True(approve.IsSuccess);
        Assert.NotNull(approve.Value!.AssignedSiloIds);
        Assert.Empty(approve.Value!.AssignedSiloIds!);

        var createdEmp = _employees.GetById(approve.Value.EmployeeId!)!;
        Assert.NotNull(createdEmp);
        Assert.Empty(_siloService.GetUserSilos(createdEmp.Id));
        Assert.False(_siloService.IsMember(SiloConstants.DefaultSiloId, createdEmp.Id));

        // Zero silo channels visible to the new user
        var visibleChannels = _chatAuth.GetChannelsForUser(createdEmp.Id);
        Assert.Empty(visibleChannels);

        // Open server (NetworkScope.All) privacy allows the zero-silo user to discover and DM other users
        var privacy = new UserPrivacyService(_companyProfile, _employees, _teams, null, _silos);
        Assert.True(privacy.CanDiscoverUser(createdEmp, _member));

        // Verify persistence across disk reload
        await _disk.FlushAllAsync();
        var reloadedRequests = new SiloJoinRequestRepository(_disk, _config);
        reloadedRequests.LoadFromDisk();
        var persistedReq = reloadedRequests.GetById(approve.Value.Id)!;
        Assert.Equal(SiloJoinRequestStatus.Approved, persistedReq.Status);
        Assert.Empty(persistedReq.AssignedSiloIds);
    }

    [Fact]
    public async Task ApproveRequest_SupportsMultipleSilos_AndEnforcesManagerSiloScope()
    {
        var siloA = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Silo Alpha",
            ManagerIds: [_manager.Id]), _admin.Id)).Value!;
        var siloB = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Silo Beta",
            ManagerIds: [_manager.Id]), _admin.Id)).Value!;
        var siloC = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Silo Gamma",
            ManagerIds: []), _admin.Id)).Value!;

        var linkA = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(SiloId: siloA.Id, RequireApproval: true), _manager.Id).Value!;
        var acct1 = new OpenIdAccount { Id = "oidc-multi-1", Sub = "relay:google:m1", Provider = "google", Name = "Riley One", Email = "riley1@northstar.test" };
        _openIdAccounts.Save(acct1);
        var req1 = (await _joinService.SubmitForOpenIdAccountAsync(linkA.RawToken, acct1, "google")).Value!;

        // Silo Manager cannot include unmanaged Silo Gamma on approval
        var denied = await _joinService.ApproveRequestAsync(req1.Id, _manager.Id, assignedSiloIds: [siloA.Id, siloC.Id]);
        Assert.False(denied.IsSuccess);
        Assert.Equal("ACCESS_DENIED", denied.Code);
        Assert.Equal(SiloJoinRequestStatus.Pending, _joinRequests.GetById(req1.Id)!.Status);

        // Silo Manager CAN grant multiple silos they manage (Alpha + Beta)
        var mgrApprove = await _joinService.ApproveRequestAsync(req1.Id, _manager.Id, assignedSiloIds: [siloA.Id, siloB.Id]);
        Assert.True(mgrApprove.IsSuccess);
        var emp1Id = mgrApprove.Value!.EmployeeId!;
        Assert.True(_siloService.IsMember(siloA.Id, emp1Id));
        Assert.True(_siloService.IsMember(siloB.Id, emp1Id));
        Assert.False(_siloService.IsMember(siloC.Id, emp1Id));
        Assert.False(_siloService.IsMember(SiloConstants.DefaultSiloId, emp1Id));
        Assert.Equal(2, mgrApprove.Value.AssignedSiloIds.Count);

        // Global Admin (even if not personally joined to Gamma) can assign any combination of silos on a server-wide request
        var acct2 = new OpenIdAccount { Id = "oidc-multi-2", Sub = "relay:google:m2", Provider = "google", Name = "Casey Two", Email = "casey2@northstar.test" };
        _openIdAccounts.Save(acct2);
        var req2 = (await _joinService.SubmitForOpenIdAccountAsync(rawToken: null, acct2, "google")).Value!;

        var adminApprove = await _joinService.ApproveRequestAsync(req2.Id, _admin.Id, assignedSiloIds: [siloA.Id, siloC.Id]);
        Assert.True(adminApprove.IsSuccess);
        var emp2Id = adminApprove.Value!.EmployeeId!;
        Assert.True(_siloService.IsMember(siloA.Id, emp2Id));
        Assert.True(_siloService.IsMember(siloC.Id, emp2Id));
        Assert.False(_siloService.IsMember(SiloConstants.DefaultSiloId, emp2Id));
        Assert.Equal([siloA.Id, siloC.Id], adminApprove.Value.AssignedSiloIds);
    }

    [Fact]
    public async Task EmailMatchDetection_EnforcesPrivacyForSiloManagers_BlocksNonAdminDuplicates_AndEscalatesToGlobalAdmin()
    {
        // Restrict discovery to SameSilo so cross-silo user names stay private to non-admin managers
        var profile = _companyProfile.Get();
        profile.Privacy.BaseScope = Spokes_Server.Core.Configuration.NetworkScope.SameSilo;
        _companyProfile.Save(profile);

        // Manager manages Silo B; Admin is NOT a member of Silo B; Sam (_member) is ONLY in Default Silo (not Silo B)
        var siloB = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "External Guests",
            MemberIds: [_manager.Id],
            ManagerIds: [_manager.Id]), _admin.Id)).Value!;

        // Remove manager from Default Silo so manager does NOT share a silo with _member ("sam@northstar.test")
        var defaultSilo = _siloService.GetDefaultSilo();
        defaultSilo.MemberIds.Remove(_manager.Id);
        defaultSilo.MemberIds.Remove(_outsider.Id);
        _silos.Save(defaultSilo);

        // Add _outsider ("taylor@northstar.test") into Silo B so manager CAN discover _outsider
        siloB.MemberIds.Add(_outsider.Id);
        _silos.Save(siloB);

        var linkB = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(SiloId: siloB.Id, RequireApproval: true), _manager.Id).Value!;

        // 1. Unlinked OIDC request with _member's email (different case + whitespace) -> cross-silo hidden from Silo Manager
        var samOidc = new OpenIdAccount
        {
            Id = "oidc-sam-dup",
            Sub = "relay:google:sam-dup",
            Provider = "google",
            Name = "Sam Social",
            Email = "  SAM@NORTHSTAR.TEST "
        };
        _openIdAccounts.Save(samOidc);
        var conflictReq = (await _joinService.SubmitForOpenIdAccountAsync(linkB.RawToken, samOidc, "google")).Value!;

        // Admin sees the exact matching employee details
        var adminMatch = _joinService.GetEmailMatchForRequest(conflictReq, _admin);
        Assert.True(adminMatch.HasMatch);
        Assert.False(adminMatch.HasHiddenMatches);
        var matchedForAdmin = Assert.Single(adminMatch.VisibleMatches);
        Assert.Equal(_member.Id, matchedForAdmin.EmployeeId);
        Assert.True(matchedForAdmin.CanLink);

        // Silo Manager gets HasMatch=true, but cross-silo user identity is hidden (privacy preserved)
        var mgrMatchHidden = _joinService.GetEmailMatchForRequest(conflictReq, _manager);
        Assert.True(mgrMatchHidden.HasMatch);
        Assert.Empty(mgrMatchHidden.VisibleMatches);
        Assert.True(mgrMatchHidden.HasHiddenMatches);

        // Silo Manager is blocked server-side from approving and creating a duplicate account
        var mgrAttempt = await _joinService.ApproveRequestAsync(conflictReq.Id, _manager.Id);
        Assert.False(mgrAttempt.IsSuccess);
        Assert.Equal("EMAIL_CONFLICT", mgrAttempt.Code);
        Assert.Equal(SiloJoinRequestStatus.Pending, _joinRequests.GetById(conflictReq.Id)!.Status);

        // Deadlock prevention: Global Admin (even though NOT in Silo B, which has an active manager)
        // automatically gains review visibility for this email-conflict request and can link it!
        Assert.True(_joinService.CanReviewRequest(_admin, conflictReq));
        var adminQueue = _joinService.GetRequestsForManager(_admin, siloIdFilter: null, pendingOnly: true, includeServerWide: true);
        Assert.Contains(adminQueue, r => r.Id == conflictReq.Id);

        var adminLinkRes = await _joinService.ApproveRequestAsync(conflictReq.Id, _admin.Id, linkToExistingEmployeeId: _member.Id);
        Assert.True(adminLinkRes.IsSuccess);
        Assert.Equal(SiloJoinResolutionKind.LinkedExistingEmployee, adminLinkRes.Value!.ResolutionKind);
        Assert.Equal(_member.Id, _openIdAccounts.GetById(samOidc.Id)!.LinkedEmployeeId);
        Assert.True(_siloService.IsMember(siloB.Id, _member.Id));

        // 2. Same-silo discoverable user (_outsider) IS named for Silo Manager in VisibleMatches
        var taylorOidc = new OpenIdAccount
        {
            Id = "oidc-taylor-dup",
            Sub = "relay:google:taylor-dup",
            Provider = "google",
            Name = "Taylor Alt",
            Email = "taylor@northstar.test"
        };
        _openIdAccounts.Save(taylorOidc);
        var discoverableReq = (await _joinService.SubmitForOpenIdAccountAsync(linkB.RawToken, taylorOidc, "google")).Value!;

        var mgrMatchVisible = _joinService.GetEmailMatchForRequest(discoverableReq, _manager);
        Assert.True(mgrMatchVisible.HasMatch);
        Assert.False(mgrMatchVisible.HasHiddenMatches);
        Assert.Equal(_outsider.Id, Assert.Single(mgrMatchVisible.VisibleMatches).EmployeeId);

        // 3. Banned existing user is also detected (CanLink = false)
        var bannedUser = new Employee
        {
            Id = "emp-banned-email",
            FirstName = "Banned",
            LastName = "User",
            Email = "banned@northstar.test",
            IsActive = true,
            IsBanned = true
        };
        _employees.Save(bannedUser);
        var bannedOidc = new OpenIdAccount
        {
            Id = "oidc-banned-dup",
            Sub = "relay:google:banned-dup",
            Provider = "google",
            Name = "New Alias",
            Email = "banned@northstar.test"
        };
        _openIdAccounts.Save(bannedOidc);
        var bannedReq = (await _joinService.SubmitForOpenIdAccountAsync(null, bannedOidc, "google")).Value!;

        var bannedMatch = _joinService.GetEmailMatchForRequest(bannedReq, _admin);
        Assert.True(bannedMatch.HasMatch);
        var bannedCandidate = Assert.Single(bannedMatch.VisibleMatches);
        Assert.True(bannedCandidate.IsBanned);
        Assert.False(bannedCandidate.CanLink);
    }

    [Fact]
    public async Task ServerJoinRequest_NotifiesAdminsOnly_AndPurgesAndClearsOnResolution()
    {
        var routingMock = new Mock<INotificationRoutingService>();
        var queue = new NotificationQueueService(NullLogger<NotificationQueueService>.Instance, _disk, _config, _companyProfile);
        var joinSvc = new SiloJoinService(_coreContext, _hrContext, _siloService, new SiloStateService(), notificationRouting: routingMock.Object, notificationQueue: queue);

        var account = new OpenIdAccount { Id = "oidc-srv-notif", Sub = "relay:google:srv1", Provider = "google", Name = "Alex Newcomer", Email = "alex.new@northstar.test" };
        _openIdAccounts.Save(account);

        IReadOnlyCollection<string>? capturedRecipients = null;
        routingMock
            .Setup(r => r.RouteSiloJoinRequestNotificationAsync(
                It.IsAny<SiloJoinRequest>(),
                It.IsAny<string>(),
                "Alex Newcomer",
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .Callback<SiloJoinRequest, string, string, IReadOnlyCollection<string>, System.Threading.CancellationToken>((_, _, _, ids, _) => capturedRecipients = ids)
            .Returns(Task.CompletedTask);

        var submitRes = await joinSvc.SubmitForOpenIdAccountAsync(rawToken: null, account, "google");
        Assert.True(submitRes.IsSuccess);
        Assert.NotNull(capturedRecipients);
        Assert.Contains(_admin.Id, capturedRecipients!);
        Assert.DoesNotContain(_manager.Id, capturedRecipients!);
        Assert.DoesNotContain(_member.Id, capturedRecipients!);

        // Enqueue a delayed mobile push as NotificationRoutingService would, then approve
        var req = submitRes.Value!;
        var expectedThreadId = ModerationNotificationTags.ForJoinRequest(req.Id);
        queue.EnqueueDelayedMobilePush(new DelayedMobileNotification(
            new PushNotificationRequest
            {
                UserId = _admin.Id,
                Title = "Join Request: Northstar Demo",
                Body = "Alex Newcomer requested to join Northstar Demo.",
                Category = "moderation",
                Tag = expectedThreadId,
                ThreadId = expectedThreadId,
                SourceJoinRequestId = req.Id
            },
            expectedThreadId,
            expectedThreadId,
            "Moderation",
            TimeSpan.Zero));

        var approveRes = await joinSvc.ApproveRequestAsync(req.Id, _admin.Id, assignedSiloIds: []);
        Assert.True(approveRes.IsSuccess);
        Assert.Empty(queue.LeaseMaturedMobilePushes(TimeSpan.FromMinutes(1)));
        routingMock.Verify(r => r.ClearModerationNotificationAsync(
            expectedThreadId,
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(_admin.Id)),
            It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SiloJoinRequest_NotifiesSiloManagersAndManageAllMembers_AndClearsOnReject()
    {
        var manageAllMember = new Employee
        {
            Id = "emp-manageall",
            FirstName = "Jordan",
            LastName = "Overseer",
            Email = "jordan@northstar.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Silos.ManageAll]
        };
        _employees.Save(manageAllMember);

        var silo = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Clubhouse",
            MemberIds: [_manager.Id, manageAllMember.Id],
            ManagerIds: [_manager.Id]), _admin.Id)).Value!;

        var routingMock = new Mock<INotificationRoutingService>();
        var queue = new NotificationQueueService(NullLogger<NotificationQueueService>.Instance, _disk, _config, _companyProfile);
        var joinSvc = new SiloJoinService(_coreContext, _hrContext, _siloService, new SiloStateService(), notificationRouting: routingMock.Object, notificationQueue: queue);

        var link = joinSvc.CreateInviteLink(new CreateSiloInviteLinkRequest(SiloId: silo.Id, RequireApproval: true), _manager.Id).Value!;

        IReadOnlyCollection<string>? capturedRecipients = null;
        routingMock
            .Setup(r => r.RouteSiloJoinRequestNotificationAsync(
                It.IsAny<SiloJoinRequest>(),
                "Clubhouse",
                It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .Callback<SiloJoinRequest, string, string, IReadOnlyCollection<string>, System.Threading.CancellationToken>((_, _, _, ids, _) => capturedRecipients = ids)
            .Returns(Task.CompletedTask);

        var redeem = await joinSvc.RedeemForEmployeeAsync(link.RawToken, _outsider.Id);
        Assert.True(redeem.IsSuccess);
        Assert.NotNull(capturedRecipients);
        Assert.Contains(_manager.Id, capturedRecipients!);
        Assert.Contains(manageAllMember.Id, capturedRecipients!);
        Assert.DoesNotContain(_outsider.Id, capturedRecipients!);
        // Admin is not a member of Clubhouse and Clubhouse has an active manager, so admin is not notified
        Assert.DoesNotContain(_admin.Id, capturedRecipients!);

        var req = redeem.Value!.JoinRequest!;
        var rejectRes = await joinSvc.RejectRequestAsync(req.Id, _manager.Id, "Not this group");
        Assert.True(rejectRes.IsSuccess);
        routingMock.Verify(r => r.ClearModerationNotificationAsync(
            ModerationNotificationTags.ForJoinRequest(req.Id),
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(_manager.Id) && ids.Contains(manageAllMember.Id)),
            It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SiloCreationRequest_DispatchesPushToCanManageAllSilos_AndPurgesAndClearsOnApproveAndDecline()
    {
        var requester = new Employee
        {
            Id = "emp-requester",
            FirstName = "Casey",
            LastName = "Builder",
            Email = "casey@northstar.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Silos.Request]
        };
        var manageAllUser = new Employee
        {
            Id = "emp-silo-admin",
            FirstName = "Riley",
            LastName = "SiloAdmin",
            Email = "riley@northstar.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Silos.ManageAll]
        };
        _employees.Save(requester);
        _employees.Save(manageAllUser);

        var routingMock = new Mock<INotificationRoutingService>();
        var queue = new NotificationQueueService(NullLogger<NotificationQueueService>.Instance, _disk, _config, _companyProfile);
        var joinSvc = new SiloJoinService(_coreContext, _hrContext, _siloService, new SiloStateService(), notificationRouting: routingMock.Object, notificationQueue: queue);

        IReadOnlyCollection<string>? capturedRecipients = null;
        routingMock
            .Setup(r => r.RouteSiloCreationRequestNotificationAsync(
                It.IsAny<SiloCreationRequest>(),
                "Casey Builder",
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .Callback<SiloCreationRequest, string, IReadOnlyCollection<string>, System.Threading.CancellationToken>((_, _, ids, _) => capturedRecipients = ids)
            .Returns(Task.CompletedTask);

        var submit1 = await joinSvc.SubmitSiloCreationRequestAsync(new SubmitSiloCreationRequestInput("Photography Club", "Share photos"), requester.Id);
        Assert.True(submit1.IsSuccess);
        Assert.NotNull(capturedRecipients);
        Assert.Contains(_admin.Id, capturedRecipients!);
        Assert.Contains(manageAllUser.Id, capturedRecipients!);
        Assert.DoesNotContain(requester.Id, capturedRecipients!);
        Assert.DoesNotContain(_manager.Id, capturedRecipients!);

        var req1 = submit1.Value!;
        var tag1 = ModerationNotificationTags.ForSiloCreationRequest(req1.Id);
        queue.EnqueueDelayedMobilePush(new DelayedMobileNotification(
            new PushNotificationRequest
            {
                UserId = _admin.Id,
                Title = "New Silo Request: Photography Club",
                Body = "Casey Builder requested to create a new silo: Photography Club.",
                Category = "moderation",
                Tag = tag1,
                ThreadId = tag1,
                SourceSiloCreationRequestId = req1.Id
            },
            tag1,
            tag1,
            "Moderation",
            TimeSpan.Zero));

        var approveRes = await joinSvc.ApproveSiloCreationRequestAsync(req1.Id, _admin.Id);
        Assert.True(approveRes.IsSuccess);
        Assert.Empty(queue.LeaseMaturedMobilePushes(TimeSpan.FromMinutes(1)));
        routingMock.Verify(r => r.ClearModerationNotificationAsync(
            tag1,
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(_admin.Id) && ids.Contains(manageAllUser.Id)),
            It.IsAny<System.Threading.CancellationToken>()), Times.Once);

        // Also verify Decline purges queue and fires clear_notification
        var submit2 = await joinSvc.SubmitSiloCreationRequestAsync(new SubmitSiloCreationRequestInput("Book Club", "Books"), requester.Id);
        Assert.True(submit2.IsSuccess);
        var req2 = submit2.Value!;
        var tag2 = ModerationNotificationTags.ForSiloCreationRequest(req2.Id);
        queue.EnqueueDelayedMobilePush(new DelayedMobileNotification(
            new PushNotificationRequest
            {
                UserId = _admin.Id,
                Title = "New Silo Request: Book Club",
                Body = "Casey Builder requested to create a new silo: Book Club.",
                Category = "moderation",
                Tag = tag2,
                ThreadId = tag2,
                SourceSiloCreationRequestId = req2.Id
            },
            tag2,
            tag2,
            "Moderation",
            TimeSpan.Zero));

        var declineRes = joinSvc.DeclineSiloCreationRequest(req2.Id, _admin.Id, "Duplicate topic");
        Assert.True(declineRes.IsSuccess);
        Assert.Empty(queue.LeaseMaturedMobilePushes(TimeSpan.FromMinutes(1)));
        routingMock.Verify(r => r.ClearModerationNotificationAsync(
            tag2,
            It.Is<IReadOnlyCollection<string>>(ids => ids.Contains(_admin.Id) && ids.Contains(manageAllUser.Id)),
            It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ServerWideInviteLink_RedeemForEmployee_IncrementsAndPersistsUseCount_AndEnforcesMaxUses()
    {
        var created = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null,
            Label: "Mobile Onboarding",
            MaxUses: 2,
            RequireApproval: true), _admin.Id);
        Assert.True(created.IsSuccess);
        var rawToken = created.Value!.RawToken;
        var linkId = created.Value.Link.Id;

        var firstUse = await _joinService.RedeemForEmployeeAsync(rawToken, _member.Id);
        Assert.True(firstUse.IsSuccess);
        Assert.True(firstUse.Value!.JoinedImmediately);
        Assert.Null(firstUse.Value.Silo);

        // Reload from disk to verify persistence (AGENTS.md 2A / 2G)
        await _disk.FlushAllAsync();
        var reloadedLinks = new SiloInviteLinkRepository(_disk, _config);
        Assert.Equal(1, reloadedLinks.GetById(linkId)!.UseCount);

        var secondUse = await _joinService.RedeemForEmployeeAsync(rawToken, _admin.Id);
        Assert.True(secondUse.IsSuccess);
        await _disk.FlushAllAsync();
        Assert.Equal(2, new SiloInviteLinkRepository(_disk, _config).GetById(linkId)!.UseCount);

        // MaxUses = 2 reached -> 3rd redemption must fail
        var thirdUse = await _joinService.RedeemForEmployeeAsync(rawToken, _outsider.Id);
        Assert.False(thirdUse.IsSuccess);
        Assert.Equal("INVALID_TOKEN", thirdUse.Code);
    }

    [Fact]
    public void ValidateAccessCode_CrossAcceptsActiveAppJoinCode_AndRejectsRevokedCode()
    {
        var created = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null,
            Label: "Family App Invite"), _admin.Id);
        Assert.True(created.IsSuccess);

        var link = created.Value!.Link;
        link.RelayShortCode = "K7M9-P2QX";
        _inviteLinks.Save(link);

        // Hyphenated and lowercase/unhyphenated forms both unlock cleanly
        var match1 = _joinService.ValidateAccessCode("K7M9-P2QX");
        Assert.True(match1.IsSuccess);
        Assert.False(match1.Value!.IsServerWideCode);
        Assert.Equal(link.Id, match1.Value.InviteLink!.Id);
        Assert.Equal(created.Value.RawToken, match1.Value.RawInviteToken);

        var match2 = _joinService.ValidateAccessCode("k7m9p2qx");
        Assert.True(match2.IsSuccess);
        Assert.Equal(link.Id, match2.Value!.InviteLink!.Id);

        // Revoking the link immediately invalidates cross-acceptance
        Assert.True(_joinService.RevokeInviteLink(link.Id, _admin.Id).IsSuccess);
        var afterRevoke = _joinService.ValidateAccessCode("K7M9-P2QX");
        Assert.False(afterRevoke.IsSuccess);
    }

    [Fact]
    public void DeleteInviteLink_EnforcesAuthorizationAndRemovesLinkFromDisk()
    {
        var created = _joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null,
            Label: "Disposable Server Link"), _admin.Id);
        Assert.True(created.IsSuccess);
        var linkId = created.Value!.Link.Id;

        // Non-admin member cannot delete server-wide invite link
        var denied = _joinService.DeleteInviteLink(linkId, _member.Id);
        Assert.False(denied.IsSuccess);
        Assert.Equal("ACCESS_DENIED", denied.Code);
        Assert.NotNull(_inviteLinks.GetById(linkId));

        // Admin revokes then permanently deletes -> removed from both cache and disk
        Assert.True(_joinService.RevokeInviteLink(linkId, _admin.Id).IsSuccess);
        var deleted = _joinService.DeleteInviteLink(linkId, _admin.Id);
        Assert.True(deleted.IsSuccess);
        Assert.Null(_inviteLinks.GetById(linkId));

        _disk.FlushAll();
        var freshRepo = new SiloInviteLinkRepository(_disk, _config);
        Assert.Null(freshRepo.GetById(linkId));
    }

    private ChatService CreateRealChatService(IUserPrivacyService? privacyService = null, ChatAuthorizationService? chatAuth = null)
    {
        var auth = chatAuth ?? _chatAuth;
        var chatState = new ChatStateService();
        var crypto = new CryptoService();
        var escrow = new ServerEscrowService(_companyProfile, _coreContext.ServerConfigs, crypto, NullLogger<ServerEscrowService>.Instance, _config);
        var albumService = new AlbumService(_commContext, _hrContext, crypto, escrow, auth, privacyService: privacyService);
        return new ChatService(
            _commContext,
            _hrContext,
            chatState,
            new Mock<INotificationRoutingService>().Object,
            new PresenceStateService(new VoiceStateService()),
            new Mock<IFileService>().Object,
            new Mock<IContentModerationService>().Object,
            albumService,
            NullLogger<ChatService>.Instance,
            chatAuth: auth,
            crypto: crypto,
            privacyService: privacyService,
            silos: _silos);
    }

    [Fact]
    public async Task SiloManager_AutoElevatedChatLifecycle_ArchiveUnarchiveDeleteCategoryAndFileAccess()
    {
        var siloA = (await _siloService.CreateSiloAsync(
            new CreateSiloRequest(Name: "Silo A", MemberIds: [_manager.Id, _member.Id], ManagerIds: [_manager.Id]),
            _admin.Id)).Value!;
        var siloB = (await _siloService.CreateSiloAsync(
            new CreateSiloRequest(Name: "Silo B", MemberIds: [_manager.Id, _outsider.Id], ManagerIds: [_outsider.Id]),
            _admin.Id)).Value!;

        var chatService = CreateRealChatService();
        var fileAccess = new ChatFileAccessProvider(_chatAuth, _channels);

        // Silo Manager (only Chat.Use) can create channel & category in managed Silo A, but not in unmanaged Silo B
        var catRes = chatService.CreateCategory("Projects A", _manager.Id, siloA.Id);
        Assert.True(catRes.IsSuccess);
        Assert.False(chatService.CreateCategory("Projects B", _manager.Id, siloB.Id).IsSuccess);

        var chA = chatService.CreateChannel(new ChatChannel
        {
            Name = "planning-a",
            ChannelType = ChatChannelType.General,
            SiloId = siloA.Id,
            CategoryId = catRes.Value!.Id,
            CreatedById = _manager.Id
        });
        Assert.Throws<UnauthorizedAccessException>(() =>
        {
            _ = chatService.CreateChannel(new ChatChannel
            {
                Name = "blocked-b",
                ChannelType = ChatChannelType.General,
                SiloId = siloB.Id,
                CreatedById = _manager.Id
            });
        });

        // Archive channel in Silo A -> Silo Manager STILL sees it, can read attachments, can delete its category, can unarchive & delete it
        Assert.True(chatService.ArchiveChannel(chA.Id, archive: true, _manager.Id).IsSuccess);
        Assert.True(_chatAuth.CanUserViewAnyArchivedChannels(_manager));
        Assert.True(_chatAuth.CanUserViewArchivedChannel(chA, _manager));
        Assert.True(_chatAuth.CanUserAccessChannel(chA, _manager));
        Assert.Contains(_chatAuth.GetChannelsForUser(_manager.Id), c => c.Id == chA.Id);
        Assert.True(fileAccess.CanAccess(_manager, chA.Id));

        // Unarchive succeeds
        Assert.True(chatService.ArchiveChannel(chA.Id, archive: false, _manager.Id).IsSuccess);
        Assert.False(_channels.GetById(chA.Id)!.IsArchived);

        // Re-archive -> delete category holding archived channel -> delete archived channel
        Assert.True(chatService.ArchiveChannel(chA.Id, archive: true, _manager.Id).IsSuccess);
        Assert.True(chatService.DeleteCategory(catRes.Value.Id, _manager.Id).IsSuccess);
        Assert.True(chatService.DeleteChannel(chA.Id, _manager.Id).IsSuccess);
        Assert.Null(_channels.GetById(chA.Id));

        // Archived channel in unmanaged Silo B remains hidden and untouchable by _manager
        var chB = chatService.CreateChannel(new ChatChannel
        {
            Name = "secret-b",
            ChannelType = ChatChannelType.General,
            SiloId = siloB.Id,
            CreatedById = _outsider.Id
        });
        Assert.True(chatService.ArchiveChannel(chB.Id, archive: true, _outsider.Id).IsSuccess);
        Assert.False(_chatAuth.CanUserViewArchivedChannel(chB, _manager));
        Assert.False(_chatAuth.CanUserAccessChannel(chB, _manager));
        Assert.DoesNotContain(_chatAuth.GetChannelsForUser(_manager.Id), c => c.Id == chB.Id);
        Assert.False(fileAccess.CanAccess(_manager, chB.Id));
        Assert.False(chatService.ArchiveChannel(chB.Id, archive: false, _manager.Id).IsSuccess);
        Assert.False(chatService.DeleteChannel(chB.Id, _manager.Id).IsSuccess);
    }

    [Fact]
    public async Task SiloManager_TeamChannels_Polls_VoiceLinks_Integrations_AndPrivacyBoundaries()
    {
        var profile = _companyProfile.Get();
        profile.Privacy = new PrivacyConfig
        {
            BaseScope = NetworkScope.ContactsOnly,
            PublicChannels = PublicChannelPolicy.AnnouncementOnly,
            HidePublicChannelMemberList = true,
            AnnouncementReactions = AnnouncementReactionMode.Disabled
        };
        _companyProfile.Save(profile);

        var privacy = new UserPrivacyService(_companyProfile, _employees, _teams, silos: _silos, channels: _channels);
        var authWithPrivacy = new ChatAuthorizationService(_commContext, _hrContext, privacyService: privacy, silos: _silos);
        var chatService = CreateRealChatService(privacy, authWithPrivacy);

        var peerManager = new Employee { Id = "emp-peer-mgr", FirstName = "Jordan", LastName = "Peer", Email = "jordan@northstar.test", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(peerManager);

        var siloA = (await _siloService.CreateSiloAsync(
            new CreateSiloRequest(Name: "Silo Alpha", MemberIds: [_manager.Id, peerManager.Id, _member.Id], ManagerIds: [_manager.Id, peerManager.Id]),
            _admin.Id)).Value!;
        var siloB = (await _siloService.CreateSiloAsync(
            new CreateSiloRequest(Name: "Silo Beta", MemberIds: [_manager.Id, _outsider.Id], ManagerIds: [_outsider.Id]),
            _admin.Id)).Value!;

        var teamA1 = new Team { Id = "team-a1", Name = "Ops A", SiloId = siloA.Id };
        var teamA2 = new Team { Id = "team-a2", Name = "Design A", SiloId = siloA.Id };
        var teamB1 = new Team { Id = "team-b1", Name = "Ops B", SiloId = siloB.Id };
        _teams.Save(teamA1);
        _teams.Save(teamA2);
        _teams.Save(teamB1);

        // Team channel creation & editing in managed Silo A succeeds without Chat.CreateChannels or personal team membership
        var teamChan = chatService.CreateTeamChannel(_manager.Id, [teamA1.Id]);
        Assert.Equal(siloA.Id, teamChan.SiloId);
        Assert.Throws<UnauthorizedAccessException>(() => chatService.CreateTeamChannel(_manager.Id, [teamB1.Id]));

        // UpdateChannel: Silo Manager can add another silo team and a silo member even under ContactsOnly privacy
        var editClone = teamChan.Clone();
        editClone.AllowedTeamIds = [teamA1.Id, teamA2.Id];
        editClone.ParticipantIds = [_member.Id];
        Assert.True(chatService.UpdateChannel(editClone, _manager.Id).IsSuccess);

        // Voice channel invite links, voice room moderation, and webhooks/bots in Silo A vs Silo B
        var voiceA = new ChatChannel { Id = "voice-a", Name = "Lounge A", ChannelType = ChatChannelType.General, SiloId = siloA.Id, IsVoiceChannel = true, IsAnnouncementOnly = true, CreatedById = _admin.Id };
        var voiceB = new ChatChannel { Id = "voice-b", Name = "Lounge B", ChannelType = ChatChannelType.General, SiloId = siloB.Id, IsVoiceChannel = true, IsAnnouncementOnly = true, CreatedById = _outsider.Id };
        var privateGroup = new ChatChannel { Id = "grp-priv", Name = "Private", ChannelType = ChatChannelType.Group, CreatedById = _member.Id, ParticipantIds = [_member.Id, _outsider.Id] };
        _channels.Save(voiceA);
        _channels.Save(voiceB);
        _channels.Save(privateGroup);

        Assert.True(authWithPrivacy.CanUserModerateChannel(voiceA, _manager));
        Assert.True(authWithPrivacy.CanUserCreateVoiceInviteLinks(voiceA, _manager));
        Assert.True(authWithPrivacy.CanUserViewVoiceInviteLinks(voiceA, _manager));
        Assert.True(authWithPrivacy.CanUserRevokeVoiceInviteLinks(voiceA, _manager));
        Assert.True(authWithPrivacy.CanUserManageChannelIntegrations(voiceA, _manager));

        Assert.False(authWithPrivacy.CanUserModerateChannel(voiceB, _manager));
        Assert.False(authWithPrivacy.CanUserCreateVoiceInviteLinks(voiceB, _manager));
        Assert.False(authWithPrivacy.CanUserViewVoiceInviteLinks(voiceB, _manager));
        Assert.False(authWithPrivacy.CanUserRevokeVoiceInviteLinks(voiceB, _manager));
        Assert.False(authWithPrivacy.CanUserManageChannelIntegrations(voiceB, _manager));

        // Strict DM / Private Group isolation
        Assert.False(authWithPrivacy.CanUserModerateChannel(privateGroup, _manager));
        Assert.False(authWithPrivacy.CanUserManageChannelIntegrations(privateGroup, _manager));
        Assert.False(authWithPrivacy.CanUserViewArchivedChannel(privateGroup, _manager));

        // Poll moderation: Silo Manager can moderate regular member's poll in Silo A, but not peer manager's poll or Silo B poll
        var pollService = new PollService(_commContext, _hrContext, authWithPrivacy, new ChatStateService(), new CryptoService(), privacyService: privacy);
        var memberPoll = new ChatPoll { Id = "poll-m", ChannelId = voiceA.Id, CreatorId = _member.Id, Question = "Lunch?" };
        var peerPoll = new ChatPoll { Id = "poll-p", ChannelId = voiceA.Id, CreatorId = peerManager.Id, Question = "Budget?" };
        var siloBPoll = new ChatPoll { Id = "poll-b", ChannelId = voiceB.Id, CreatorId = _outsider.Id, Question = "Other?" };
        Assert.True(pollService.CanUserModifyPoll(memberPoll, _manager));
        Assert.True(pollService.CanUserCrossPostPoll(memberPoll, _manager));
        Assert.False(pollService.CanUserModifyPoll(peerPoll, _manager));
        Assert.False(pollService.CanUserModifyPoll(siloBPoll, _manager));
        Assert.False(pollService.CanUserCrossPostPoll(siloBPoll, _manager));

        // Privacy boundaries: Silo Manager sees member list & can react in Silo A announcements, but AnnouncementOnly public creation stays Admin-only
        Assert.False(privacy.ShouldHideMemberList(voiceA, _manager));
        Assert.True(privacy.ShouldHideMemberList(voiceB, _manager));
        Assert.True(privacy.CanReactInChannel(voiceA, _manager));
        Assert.False(privacy.CanReactInChannel(voiceB, _manager));
        Assert.False(privacy.CanCreatePublicChannels(_manager));
        Assert.True(privacy.CanCreatePublicChannels(_admin));
    }

    [Fact]
    public async Task SilosManageAll_GrantsFullSiloManagerChatAuthorityInJoinedSilosOnly()
    {
        var globalSiloMgr = new Employee
        {
            Id = "emp-silo-all",
            FirstName = "Casey",
            LastName = "Global",
            Email = "casey@northstar.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Silos.ManageAll]
        };
        _employees.Save(globalSiloMgr);

        var joinedSilo = (await _siloService.CreateSiloAsync(
            new CreateSiloRequest(Name: "Joined Silo", MemberIds: [globalSiloMgr.Id, _member.Id], ManagerIds: [_member.Id]),
            _admin.Id)).Value!;
        var unjoinedSilo = (await _siloService.CreateSiloAsync(
            new CreateSiloRequest(Name: "Unjoined Silo", MemberIds: [_outsider.Id], ManagerIds: [_outsider.Id]),
            _admin.Id)).Value!;

        var chatService = CreateRealChatService();
        var chJoined = chatService.CreateChannel(new ChatChannel
        {
            Name = "joined-ch",
            ChannelType = ChatChannelType.General,
            SiloId = joinedSilo.Id,
            CreatedById = globalSiloMgr.Id
        });
        Assert.True(chatService.ArchiveChannel(chJoined.Id, archive: true, globalSiloMgr.Id).IsSuccess);
        Assert.True(_chatAuth.CanUserAccessChannel(chJoined, globalSiloMgr));
        Assert.True(chatService.ArchiveChannel(chJoined.Id, archive: false, globalSiloMgr.Id).IsSuccess);
        Assert.True(_chatAuth.CanUserManageChannelIntegrations(chJoined, globalSiloMgr));

        var chUnjoined = new ChatChannel
        {
            Id = "unjoined-ch",
            Name = "unjoined-ch",
            ChannelType = ChatChannelType.General,
            SiloId = unjoinedSilo.Id,
            CreatedById = _outsider.Id
        };
        _channels.Save(chUnjoined);
        Assert.False(_chatAuth.CanUserAccessChannel(chUnjoined, globalSiloMgr));
        Assert.False(_chatAuth.CanUserManageChannel(chUnjoined, globalSiloMgr));
        Assert.False(_chatAuth.CanUserManageChannelIntegrations(chUnjoined, globalSiloMgr));
    }
}
