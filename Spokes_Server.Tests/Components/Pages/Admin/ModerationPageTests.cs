using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Pages.Admin;
using Spokes_Server.Components.Pages.Admin.ModerationTabs;
using Spokes_Server.Components.Shared;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.UI;

namespace Spokes_Server.Tests.Components.Pages.Admin;

/// <summary>
/// Interactive bUnit tests verifying Moderation Dashboard (/admin/moderation) search bar filtering
/// by reporter display name, reported user display name, reason, snapshot content, and empty-filter state.
/// </summary>
public class ModerationPageTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;

    public ModerationPageTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_ModerationPage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        Services.AddSingleton<IConfiguration>(mockConfig.Object);

        Services.AddSingleton<EncryptionService>();
        Services.AddSpokesDatabase();
        Services.AddSingleton<LicenseValidationService>();
        Services.AddSingleton<SpokesRelayClient>();
        Services.AddSingleton<RelayInviteService>();
        Services.AddSingleton<IHttpClientFactory>(new Mock<IHttpClientFactory>().Object);
        Services.AddSingleton<IChatAuthorizationService>(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new ChatAuthorizationService(db.CommunicationContext, db.HrContext);
        });
        Services.AddSingleton<ChatStateService>();
        Services.AddSingleton<SiloStateService>();
        Services.AddSingleton<ISiloService, SiloService>();
        Services.AddSingleton<Spokes_Server.Core.Modules.ISpokesModuleRegistry, Spokes_Server.Core.Modules.SpokesModuleRegistry>();
        Services.AddSingleton<EmployeeDisplayService>();
        Services.AddSingleton<IUserPrivacyService>(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new UserPrivacyService(
                db.CompanyProfile,
                db.Employees,
                db.Teams,
                sp.GetRequiredService<EmployeeDisplayService>(),
                db.Silos,
                db.ChatChannels);
        });
        Services.AddSingleton<ISiloJoinService>(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new SiloJoinService(
                db.CoreContext,
                db.HrContext,
                sp.GetRequiredService<ISiloService>(),
                sp.GetRequiredService<SiloStateService>(),
                privacyService: sp.GetRequiredService<IUserPrivacyService>());
        });
        Services.AddScoped<AppLabelService>(sp =>
            new AppLabelService());
        Services.AddSingleton<VoiceStateService>();
        Services.AddSingleton<PresenceStateService>(sp =>
            new PresenceStateService(sp.GetRequiredService<VoiceStateService>()));

        var mockChatService = new Mock<IChatService>();
        Services.AddSingleton<IChatService>(mockChatService.Object);
        Services.AddSingleton<ModerationReportService>(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new ModerationReportService(
                db.CommunicationContext,
                db.HrContext,
                sp.GetRequiredService<IChatService>(),
                sp.GetRequiredService<ChatStateService>(),
                chatAuth: sp.GetRequiredService<IChatAuthorizationService>(),
                silos: db.Silos);
        });
        Services.AddSingleton<IModerationReportService>(sp =>
            sp.GetRequiredService<ModerationReportService>());

        const string moderatorId = "emp-moderator";
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, moderatorId),
                new Claim("EmployeeId", moderatorId),
                new Claim("SessionId", "sess-moderator-1")
            ],
            authenticationType: "TestAuth");
        var authState = new AuthenticationState(new ClaimsPrincipal(identity));
        var mockAuthProvider = new Mock<AuthenticationStateProvider>();
        mockAuthProvider
            .Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(authState);

        Services.AddSingleton<AuthenticationStateProvider>(mockAuthProvider.Object);
        Services.AddMemoryCache();
        Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        Services.AddSingleton<FileTokenService>();
        Services.AddScoped<UserCircuitContext>();
        Services.AddScoped<FileUrlSigner>();
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestUserService(Services);

        _db = Services.GetRequiredService<Database>();
        _db.Employees.Save(new Employee
        {
            Id = moderatorId,
            FirstName = "Morgan",
            LastName = "Mod",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Moderator, AppPermissions.Chat.Use]
        });
        _db.ChatChannels.Save(new ChatChannel
        {
            Id = "chan-general",
            Name = "General",
            ChannelType = ChatChannelType.General
        });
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

    private void SeedReports()
    {
        var alice = new Employee { Id = "emp-alice", FirstName = "Alice", LastName = "Wonder", IsActive = true };
        var victor = new Employee { Id = "emp-victor", FirstName = "Victor", LastName = "Target", IsActive = true };
        var bob = new Employee { Id = "emp-bob", FirstName = "Bob", LastName = "Offender", IsActive = true };
        var charlie = new Employee { Id = "emp-charlie", FirstName = "Charlie", LastName = "Sender", IsActive = true };

        _db.Employees.Save(alice);
        _db.Employees.Save(victor);
        _db.Employees.Save(bob);
        _db.Employees.Save(charlie);

        _db.ReportedMessages.Save(new ReportedMessage
        {
            Id = "rep-1",
            MessageId = "msg-1",
            ChannelId = "chan-general",
            ReporterId = alice.Id,
            ReportedUserId = victor.Id,
            Reason = "Spam or Scams",
            SnapshotContent = "First reported payload",
            Status = ReportedMessageStatus.Open,
            ReportedAt = new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc)
        });

        _db.ReportedMessages.Save(new ReportedMessage
        {
            Id = "rep-2",
            MessageId = "msg-2",
            ChannelId = "chan-general",
            ReporterId = charlie.Id,
            ReportedUserId = bob.Id,
            Reason = "Harassment or Bullying",
            SnapshotContent = "Second reported payload",
            Status = ReportedMessageStatus.Open,
            ReportedAt = new DateTime(2026, 10, 30, 12, 5, 0, DateTimeKind.Utc)
        });
    }

    [Fact]
    public async Task SearchBar_FiltersCardsLiveByReporter_ReportedUser_Reason_AndShowsEmptySearchFeedback()
    {
        SeedReports();

        Render<MudPopoverProvider>();
        var cut = Render<Moderation>();

        // Initially both open report cards are displayed
        Assert.Equal(2, cut.FindAll(".moderation-card").Count);

        // Reveal collapsible search bar via the header search button
        cut.Find("button[aria-label='Search']").Click();
        var searchField = cut.FindComponent<MudTextField<string>>();

        // 1. Search by reporter name ("Alice") -> matches only rep-1 (Alice reporting Victor)
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync("Alice"));
        var aliceCards = cut.FindAll(".moderation-card");
        Assert.Single(aliceCards);
        Assert.Contains("First reported payload", aliceCards[0].TextContent);
        Assert.Contains("Alice Wonder", aliceCards[0].TextContent);

        // 2. Search by reported user name ("Victor") -> matches only rep-1
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync("Victor"));
        var victorCards = cut.FindAll(".moderation-card");
        Assert.Single(victorCards);
        Assert.Contains("Victor Target", victorCards[0].TextContent);

        // 3. Search by reported user name ("Bob") -> matches only rep-2
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync("Bob"));
        var bobCards = cut.FindAll(".moderation-card");
        Assert.Single(bobCards);
        Assert.Contains("Second reported payload", bobCards[0].TextContent);
        Assert.Contains("Bob Offender", bobCards[0].TextContent);

        // 4. Search by reason ("Harassment") -> matches only rep-2
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync("Harassment"));
        Assert.Single(cut.FindAll(".moderation-card"));

        // 5. Non-matching search shows empty-filter notice (NOT "All Clear!")
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync("NobodyWithThisName"));
        Assert.Empty(cut.FindAll(".moderation-card"));
        Assert.Contains("No matching reports", cut.Markup);
        Assert.DoesNotContain("All Clear!", cut.Markup);

        // 6. Clearing search restores all cards
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync(""));
        Assert.Equal(2, cut.FindAll(".moderation-card").Count);
    }

    [Fact]
    public async Task SearchBar_MatchesSystemDeletedUser_AndHidesSuspendBanControlsForSystemAccount()
    {
        SeedReports();

        var deletedUser = new Employee
        {
            Id = "system-deleted-user",
            FirstName = "Deleted",
            LastName = "User",
            IsActive = false,
            IsSystem = true
        };
        _db.Employees.Save(deletedUser);

        _db.ReportedMessages.Save(new ReportedMessage
        {
            Id = "rep-deleted",
            MessageId = "msg-deleted",
            ChannelId = "chan-general",
            ReporterId = "emp-alice",
            ReportedUserId = deletedUser.Id,
            Reason = "Other",
            SnapshotContent = "Legacy deleted author message",
            Status = ReportedMessageStatus.Open,
            ReportedAt = new DateTime(2026, 10, 30, 12, 10, 0, DateTimeKind.Utc)
        });

        Render<MudPopoverProvider>();
        var cut = Render<Moderation>();

        cut.Find("button[aria-label='Search']").Click();
        var searchField = cut.FindComponent<MudTextField<string>>();
        await cut.InvokeAsync(() => searchField.Instance.ValueChanged.InvokeAsync("Deleted User"));

        var cards = cut.FindAll(".moderation-card");
        Assert.Single(cards);
        Assert.Contains("Deleted User", cards[0].TextContent);
        Assert.DoesNotContain("Suspend User", cards[0].TextContent);
        Assert.DoesNotContain("Ban User", cards[0].TextContent);
    }

    [Fact]
    public async Task SiloJoinRequestsTab_PreSelectsDefaultSilo_AllowsZeroOrMultiSiloApproval_AndScopesManagers()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var joinService = Services.GetRequiredService<ISiloJoinService>();

        var admin = new Employee
        {
            Id = "emp-admin-req",
            FirstName = "Alex",
            LastName = "Admin",
            Email = "admin@acme.test",
            IsActive = true,
            IsAdmin = true
        };
        var manager = new Employee
        {
            Id = "emp-mgr-req",
            FirstName = "Morgan",
            LastName = "Manager",
            Email = "morgan@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(admin);
        _db.Employees.Save(manager);

        siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = siloService.GetDefaultSilo();
        var familySilo = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            ManagerIds: [manager.Id]), admin.Id)).Value!;
        var gamingSilo = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Gaming",
            ManagerIds: []), admin.Id)).Value!;

        var googleAcct = new OpenIdAccount
        {
            Id = "oidc-ui-1",
            Sub = "relay:google:ui-1",
            Provider = "google",
            Name = "Jamie Visitor",
            Email = "jamie@acme.test"
        };
        _db.OpenIdAccounts.Save(googleAcct);
        var serverWideReq = (await joinService.SubmitForOpenIdAccountAsync(null, googleAcct, "google")).Value!;

        Render<MudPopoverProvider>();
        var cut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, admin)
            .Add(p => p.SelectedSiloId, (string?)null)
            .Add(p => p.IncludeServerWide, true)
            .Add(p => p.ForcedSubTab, "pending"));

        // Admin sees all 3 silos and the configured default silo is pre-selected
        var picker = cut.FindComponent<SiloMultiSelect>();
        Assert.Equal(3, picker.Instance.AvailableSilos.Count);
        Assert.Equal([defaultSilo.Id], picker.Instance.SelectedSiloIds.ToList());

        // Admin clears all silos and clicks Approve & Create User -> new user has 0 silos (no Default Silo leak!)
        await cut.InvokeAsync(() => picker.Instance.SelectedSiloIdsChanged.InvokeAsync(Array.Empty<string>()));
        var approveBtn = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        await cut.InvokeAsync(() => approveBtn.Click());

        var approvedReq = _db.SiloJoinRequests.GetById(serverWideReq.Id)!;
        Assert.Equal(SiloJoinRequestStatus.Approved, approvedReq.Status);
        Assert.NotNull(approvedReq.AssignedSiloIds);
        Assert.Empty(approvedReq.AssignedSiloIds!);
        Assert.Empty(siloService.GetUserSilos(approvedReq.EmployeeId!));

        // Now test Silo Manager viewing a Family invite request: can ONLY see Family (not Default or Gaming)
        var invite = joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(SiloId: familySilo.Id, RequireApproval: true), manager.Id).Value!;
        var acct2 = new OpenIdAccount
        {
            Id = "oidc-ui-2",
            Sub = "relay:google:ui-2",
            Provider = "google",
            Name = "Taylor Friend",
            Email = "taylor@acme.test"
        };
        _db.OpenIdAccounts.Save(acct2);
        await joinService.SubmitForOpenIdAccountAsync(invite.RawToken, acct2, "google");

        var mgrCut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, manager)
            .Add(p => p.SelectedSiloId, familySilo.Id)
            .Add(p => p.IncludeServerWide, false)
            .Add(p => p.ForcedSubTab, "pending"));

        var mgrPicker = mgrCut.FindComponent<SiloMultiSelect>();
        var onlySilo = Assert.Single(mgrPicker.Instance.AvailableSilos);
        Assert.Equal(familySilo.Id, onlySilo.Id);
        Assert.DoesNotContain(mgrPicker.Instance.AvailableSilos, s => s.Id == gamingSilo.Id);
        Assert.Equal([familySilo.Id], mgrPicker.Instance.SelectedSiloIds.ToList());

        // Regression test: manager clears Family silo and approves -> History must show "No Silos Assigned", NOT "Family"
        await mgrCut.InvokeAsync(() => mgrPicker.Instance.SelectedSiloIdsChanged.InvokeAsync(Array.Empty<string>()));
        var mgrApproveBtn = mgrCut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        await mgrCut.InvokeAsync(() => mgrApproveBtn.Click());

        var historyCut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, manager)
            .Add(p => p.SelectedSiloId, familySilo.Id)
            .Add(p => p.IncludeServerWide, false)
            .Add(p => p.ForcedSubTab, "history"));

        Assert.Contains("Taylor Friend", historyCut.Markup);
        Assert.Contains("No Silos Assigned", historyCut.Markup);
        Assert.Empty(historyCut.FindAll(".spokes-silo-chip"));
    }

    [Fact]
    public async Task AcceptingLastJoinRequest_ImmediatelyClearsInboxTabBadge_AndUpdatesOnLiveCreate()
    {
        // Promote test user to Admin so both Silos & server-wide Join Requests render in Moderation.razor
        var admin = _db.Employees.GetById("emp-moderator")!;
        admin.IsAdmin = true;
        _db.Employees.Save(admin);

        var siloService = Services.GetRequiredService<ISiloService>();
        var joinService = Services.GetRequiredService<ISiloJoinService>();
        siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = siloService.GetDefaultSilo();
        var secondSilo = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "InLaws",
            MemberIds: [admin.Id],
            ManagerIds: [admin.Id]), admin.Id)).Value!;

        var acct = new OpenIdAccount
        {
            Id = "oidc-badge-1",
            Sub = "relay:google:badge-1",
            Provider = "google",
            Name = "Mats Guest",
            Email = "mats.guest@acme.test"
        };
        _db.OpenIdAccounts.Save(acct);
        var pendingReq = (await joinService.SubmitForOpenIdAccountAsync(null, acct, "google")).Value!;

        Render<MudPopoverProvider>();
        var cut = Render<Moderation>();

        // Initially Inbox tab inline badge shows "1"
        var initialBadges = cut.FindAll(".spokes-tab-inline-badge");
        Assert.Equal("1", Assert.Single(initialBadges).TextContent.Trim());

        // Selecting a silo pill with 0 silo-specific requests should show the unfiltered global count (1) on "All My Silos"
        var inLawsPill = cut.FindAll(".spokes-silo-pill").Single(p => p.TextContent.Contains("InLaws"));
        await cut.InvokeAsync(() => inLawsPill.Click());
        var allSilosPill = cut.FindAll(".spokes-silo-pill").Single(p => p.TextContent.Contains("All My Silos"));
        Assert.Contains("1", allSilosPill.TextContent);

        // Return to All My Silos and approve the single pending join request
        await cut.InvokeAsync(() => allSilosPill.Click());
        var approveBtn = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        await cut.InvokeAsync(() => approveBtn.Click());

        // Immediately after approval (same render cycle, no extra click): Inbox tab badge must be gone and All Caught Up shown
        Assert.Contains("All Caught Up", cut.Markup);
        Assert.Empty(cut.FindAll(".spokes-tab-inline-badge"));
        Assert.Equal(SiloJoinRequestStatus.Approved, _db.SiloJoinRequests.GetById(pendingReq.Id)!.Status);

        // Submitting a new request live via SiloState must immediately raise the Inbox tab badge back to "1"
        var acct2 = new OpenIdAccount
        {
            Id = "oidc-badge-2",
            Sub = "relay:google:badge-2",
            Provider = "google",
            Name = "Riley Live",
            Email = "riley.live@acme.test"
        };
        _db.OpenIdAccounts.Save(acct2);
        await joinService.SubmitForOpenIdAccountAsync(null, acct2, "google");

        cut.WaitForAssertion(() =>
        {
            var liveBadge = Assert.Single(cut.FindAll(".spokes-tab-inline-badge"));
            Assert.Equal("1", liveBadge.TextContent.Trim());
        });
        Assert.NotNull(defaultSilo);
        Assert.NotNull(secondSilo);
    }

    [Fact]
    public async Task SiloJoinRequestsTab_EmailMatch_AdminCanOneClickSelectToLink_AndSiloManagerIsBlockedFromDuplicate()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var joinService = Services.GetRequiredService<ISiloJoinService>();

        var admin = new Employee
        {
            Id = "emp-admin-em",
            FirstName = "Alex",
            LastName = "Admin",
            Email = "admin@acme.test",
            IsActive = true,
            IsAdmin = true
        };
        var manager = new Employee
        {
            Id = "emp-mgr-em",
            FirstName = "Morgan",
            LastName = "Manager",
            Email = "morgan@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var existingMember = new Employee
        {
            Id = "emp-existing-em",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(admin);
        _db.Employees.Save(manager);
        _db.Employees.Save(existingMember);

        siloService.EnsureDefaultSiloAndMigrate();
        var teamSilo = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Friends",
            MemberIds: [manager.Id, existingMember.Id],
            ManagerIds: [manager.Id]), admin.Id)).Value!;
        var invite = joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(SiloId: teamSilo.Id, RequireApproval: true), manager.Id).Value!;

        var oidcAcct = new OpenIdAccount
        {
            Id = "oidc-em-1",
            Sub = "relay:discord:em-1",
            Provider = "discord",
            Name = "Sophie Discord",
            Email = "SOPHIE@acme.test"
        };
        _db.OpenIdAccounts.Save(oidcAcct);
        var req = (await joinService.SubmitForOpenIdAccountAsync(invite.RawToken, oidcAcct, "discord")).Value!;

        Render<MudPopoverProvider>();

        // 1. Non-admin Silo Manager sees email-match warning and Approve button is disabled
        var mgrCut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, manager)
            .Add(p => p.SelectedSiloId, teamSilo.Id)
            .Add(p => p.IncludeServerWide, false)
            .Add(p => p.ForcedSubTab, "pending"));

        var mgrAlert = mgrCut.Find(".email-match-alert");
        Assert.Contains("Sophie Martin", mgrAlert.TextContent);
        var mgrApproveBtn = mgrCut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        Assert.True(mgrApproveBtn.HasAttribute("disabled"));

        // 2. Server Admin sees warning + one-click "Select Sophie Martin to link" button (NOT auto-selected)
        var adminCut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, admin)
            .Add(p => p.SelectedSiloId, (string?)null)
            .Add(p => p.IncludeServerWide, true)
            .Add(p => p.ForcedSubTab, "pending"));

        var adminAlert = adminCut.Find(".email-match-alert");
        Assert.Contains("Sophie Martin", adminAlert.TextContent);
        Assert.Contains(adminCut.FindAll("button"), b => b.TextContent.Contains("Approve & Create User"));

        // One-click select sets link target, switches alert to confirmation, and updates primary button to "Approve & Link"
        var selectLinkBtn = adminCut.FindAll("button").Single(b => b.TextContent.Contains("Select Sophie Martin to link"));
        await adminCut.InvokeAsync(() => selectLinkBtn.Click());

        Assert.Contains("This sign-in will be linked to existing account Sophie Martin", adminCut.Find(".email-match-alert").TextContent);
        var linkApproveBtn = adminCut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Link"));
        await adminCut.InvokeAsync(() => linkApproveBtn.Click());

        var approved = _db.SiloJoinRequests.GetById(req.Id)!;
        Assert.Equal(SiloJoinRequestStatus.Approved, approved.Status);
        Assert.Equal(SiloJoinResolutionKind.LinkedExistingEmployee, approved.ResolutionKind);
        Assert.Equal(existingMember.Id, _db.OpenIdAccounts.GetById(oidcAcct.Id)!.LinkedEmployeeId);
    }

    [Fact]
    public async Task SiloJoinRequestsTab_AdminCreatingDuplicateOnEmailMatch_PromptsForConfirmation()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var joinService = Services.GetRequiredService<ISiloJoinService>();

        var admin = new Employee
        {
            Id = "emp-admin-dup",
            FirstName = "Alex",
            LastName = "Admin",
            Email = "admin.dup@acme.test",
            IsActive = true,
            IsAdmin = true
        };
        var existing = new Employee
        {
            Id = "emp-existing-dup",
            FirstName = "Jordan",
            LastName = "Lee",
            Email = "jordan@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(admin);
        _db.Employees.Save(existing);
        siloService.EnsureDefaultSiloAndMigrate();

        var oidcAcct = new OpenIdAccount
        {
            Id = "oidc-dup-confirm",
            Sub = "relay:google:dup-confirm",
            Provider = "google",
            Name = "Jordan Alt",
            Email = "jordan@acme.test"
        };
        _db.OpenIdAccounts.Save(oidcAcct);
        var req = (await joinService.SubmitForOpenIdAccountAsync(null, oidcAcct, "google")).Value!;

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var cut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, admin)
            .Add(p => p.SelectedSiloId, (string?)null)
            .Add(p => p.IncludeServerWide, true)
            .Add(p => p.ForcedSubTab, "pending"));

        // Clicking Approve & Create User without selecting a link target opens confirmation dialog
        var approveBtn = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        await cut.InvokeAsync(() => approveBtn.Click());

        dialogProvider.WaitForAssertion(() =>
        {
            Assert.Contains("Existing Account With Same Email", dialogProvider.Markup);
            Assert.Contains("Jordan Lee", dialogProvider.Markup);
        });

        // Cancelling keeps the request pending and creates no duplicate employee
        var cancelBtn = dialogProvider.FindAll("button").Single(b => b.TextContent.Contains("Cancel"));
        await dialogProvider.InvokeAsync(() => cancelBtn.Click());
        Assert.Equal(SiloJoinRequestStatus.Pending, _db.SiloJoinRequests.GetById(req.Id)!.Status);

        // Clicking again and confirming "Create Duplicate Account" approves and creates the separate employee
        approveBtn = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        await cut.InvokeAsync(() => approveBtn.Click());
        dialogProvider.WaitForAssertion(() =>
            Assert.Contains("Create Duplicate Account", dialogProvider.Markup));
        var confirmBtn = dialogProvider.FindAll("button").Single(b => b.TextContent.Contains("Create Duplicate Account"));
        await dialogProvider.InvokeAsync(() => confirmBtn.Click());

        var resolved = _db.SiloJoinRequests.GetById(req.Id)!;
        Assert.Equal(SiloJoinRequestStatus.Approved, resolved.Status);
        Assert.Equal(SiloJoinResolutionKind.CreatedNewEmployee, resolved.ResolutionKind);
        Assert.NotEqual(existing.Id, resolved.EmployeeId);
    }

    [Fact]
    public async Task SiloJoinRequestsTab_DefaultsToCreateNewAccount_LinkModeShowsUserSelectAndRequiresSelection()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var joinService = Services.GetRequiredService<ISiloJoinService>();

        var admin = new Employee
        {
            Id = "emp-admin-split",
            FirstName = "Alex",
            LastName = "Admin",
            Email = "admin.split@acme.test",
            IsActive = true,
            IsAdmin = true
        };
        var targetMember = new Employee
        {
            Id = "emp-target-split",
            FirstName = "Claire",
            LastName = "Roy",
            Email = "claire.roy@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(admin);
        _db.Employees.Save(targetMember);
        siloService.EnsureDefaultSiloAndMigrate();

        var oidcAcct = new OpenIdAccount
        {
            Id = "oidc-split-1",
            Sub = "relay:google:split-1",
            Provider = "google",
            Name = "Claire Personal",
            Email = "claire.personal@example.test"
        };
        _db.OpenIdAccounts.Save(oidcAcct);
        var req = (await joinService.SubmitForOpenIdAccountAsync(null, oidcAcct, "google")).Value!;

        Render<MudPopoverProvider>();
        var cut = Render<SiloJoinRequestsTab>(parameters => parameters
            .Add(p => p.CurrentUser, admin)
            .Add(p => p.SelectedSiloId, (string?)null)
            .Add(p => p.IncludeServerWide, true)
            .Add(p => p.ForcedSubTab, "pending"));

        // 1. Default mode is "Create new account": UserSelect is hidden and "Approve & Create User" is enabled
        Assert.Empty(cut.FindComponents<UserSelect>());
        var createBtn = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Create User"));
        Assert.False(createBtn.HasAttribute("disabled"));

        // 2. Switching to "Link to existing account" reveals UserSelect and disables "Approve & Link" until a user is picked
        var linkRadioLabel = cut.FindAll("label").Single(l => l.TextContent.Contains("Link to existing account"));
        var linkRadioInput = linkRadioLabel.QuerySelector("input[type='radio']")!;
        await cut.InvokeAsync(() => linkRadioInput.Click());

        var userSelect = cut.FindComponent<UserSelect>();
        var linkBtnDisabled = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Link"));
        Assert.True(linkBtnDisabled.HasAttribute("disabled"));

        // 3. Selecting Claire Roy via UserSelect enables "Approve & Link" and persists the linked account on approval
        await cut.InvokeAsync(() => userSelect.Instance.ValueIdChanged.InvokeAsync(targetMember.Id));

        var linkBtnEnabled = cut.FindAll("button").Single(b => b.TextContent.Contains("Approve & Link"));
        Assert.False(linkBtnEnabled.HasAttribute("disabled"));
        await cut.InvokeAsync(() => linkBtnEnabled.Click());

        var approved = _db.SiloJoinRequests.GetById(req.Id)!;
        Assert.Equal(SiloJoinRequestStatus.Approved, approved.Status);
        Assert.Equal(SiloJoinResolutionKind.LinkedExistingEmployee, approved.ResolutionKind);
        Assert.Equal(targetMember.Id, _db.OpenIdAccounts.GetById(oidcAcct.Id)!.LinkedEmployeeId);
    }

    [Fact]
    public async Task SiloManager_ReportCard_ShowsDismiss_DeleteMessage_UserOverflowMenu_AndHistoryReinstate()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var siloMgr = new Employee
        {
            Id = "emp-silo-mgr-ui",
            FirstName = "Sam",
            LastName = "Manager",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var member = new Employee
        {
            Id = "emp-silo-member-ui",
            FirstName = "Alex",
            LastName = "Member",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var reporter = new Employee
        {
            Id = "emp-silo-reporter-ui",
            FirstName = "Jamie",
            LastName = "Reporter",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var admin = new Employee
        {
            Id = "emp-admin-setup",
            FirstName = "Ada",
            LastName = "Admin",
            IsActive = true,
            IsAdmin = true
        };
        _db.Employees.Save(siloMgr);
        _db.Employees.Save(member);
        _db.Employees.Save(reporter);
        _db.Employees.Save(admin);

        siloService.EnsureDefaultSiloAndMigrate();
        var silo = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Book Club",
            MemberIds: [siloMgr.Id, member.Id, reporter.Id],
            ManagerIds: [siloMgr.Id],
            CreateDefaultChannel: true), admin.Id)).Value!;
        var siloChannel = _db.ChatChannels.GetAll().First(c => c.SiloId == silo.Id);

        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-open-ui",
            ChannelId = siloChannel.Id,
            ChannelType = ChatChannelType.General,
            SenderId = member.Id,
            Content = "Open reported message"
        });
        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-deleted-ui",
            ChannelId = siloChannel.Id,
            ChannelType = ChatChannelType.General,
            SenderId = member.Id,
            Content = "Soft deleted message",
            IsDeleted = true,
            IsModerationDeleted = true,
            ModeratedDeletedById = siloMgr.Id,
            ModeratedDeletedByRole = ModerationActorRole.SiloManager
        });

        _db.ReportedMessages.Save(new ReportedMessage
        {
            Id = "rep-silo-ui-open",
            MessageId = "msg-open-ui",
            ChannelId = siloChannel.Id,
            ReporterId = reporter.Id,
            ReportedUserId = member.Id,
            Reason = "Spam or Scams",
            SnapshotContent = "Open reported message",
            Status = ReportedMessageStatus.Open
        });
        _db.ReportedMessages.Save(new ReportedMessage
        {
            Id = "rep-silo-ui-hist",
            MessageId = "msg-deleted-ui",
            ChannelId = siloChannel.Id,
            ReporterId = siloMgr.Id,
            ReportedUserId = member.Id,
            Reason = ReportedMessageResolution.DirectSiloManagerDeletionReason,
            SnapshotContent = "Soft deleted message",
            Status = ReportedMessageStatus.Resolved,
            ResolutionAction = ReportedMessageResolution.DeletedMessage,
            ResolvedBy = "Sam Manager",
            ResolvedByEmployeeId = siloMgr.Id,
            ResolvedAt = DateTime.UtcNow,
            IsDirectModerationAction = true
        });

        // Re-register ModerationReportService with SiloRepository + real ChatAuthorizationService
        var chatAuthWithSilos = new ChatAuthorizationService(_db.CommunicationContext, _db.HrContext, silos: _db.Silos);
        var modSvcWithSilos = new ModerationReportService(
            _db.CommunicationContext,
            _db.HrContext,
            Services.GetRequiredService<IChatService>(),
            Services.GetRequiredService<ChatStateService>(),
            chatAuth: chatAuthWithSilos,
            silos: _db.Silos);

        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddMudServices();
        ctx.Services.AddLocalization();
        ctx.Services.AddLogging();
        ctx.Services.AddSingleton(_db);
        ctx.Services.AddSingleton<IModerationReportService>(modSvcWithSilos);
        ctx.Services.AddSingleton(siloService);
        ctx.Services.AddSingleton(Services.GetRequiredService<UserService>());
        ctx.Services.AddSingleton(Services.GetRequiredService<FileUrlSigner>());
        ctx.Services.AddSingleton(Services.GetRequiredService<PresenceStateService>());

        ctx.Render<MudPopoverProvider>();
        var openCut = ctx.Render<ModerationReportsTab>(parameters => parameters
            .Add(p => p.CurrentUser, siloMgr)
            .Add(p => p.SelectedSiloId, silo.Id)
            .Add(p => p.ForcedSubTab, "open"));

        Assert.Contains("Dismiss", openCut.Markup);
        Assert.Contains("Delete Message", openCut.Markup);
        Assert.Contains("More user actions", openCut.Markup);
        // Remove from Silo / Suspend in Silo are tucked into the dropdown menu, not flat buttons
        Assert.DoesNotContain(">Remove from Silo<", openCut.Markup);

        var histCut = ctx.Render<ModerationReportsTab>(parameters => parameters
            .Add(p => p.CurrentUser, siloMgr)
            .Add(p => p.SelectedSiloId, silo.Id)
            .Add(p => p.ForcedSubTab, "history"));

        Assert.Contains("Reinstate Message", histCut.Markup);
        Assert.Contains("Direct Action", histCut.Markup);
        Assert.Contains("Soft deleted message", histCut.Markup);
    }

    [Theory]
    [InlineData(false, SocialAuthGateMode.Open)]
    [InlineData(true, SocialAuthGateMode.CodeRequired)]
    [InlineData(true, SocialAuthGateMode.InviteLinkOrCode)]
    public void SiloInvitesTab_OmitsRemovedOptionalUnlockCodeFieldAcrossGateModes(
        bool socialEnabled,
        SocialAuthGateMode gateMode)
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var manager = new Employee
        {
            Id = "emp-silo-invite-mgr",
            FirstName = "Sophie",
            LastName = "Martin",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(manager);

        var silo = new Silo
        {
            Id = "silo-invite-test",
            Name = "Family Circle",
            ManagerIds = [manager.Id],
            MemberIds = [manager.Id]
        };
        _db.Silos.Save(silo);

        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = socialEnabled;
        profile.Auth.SocialAuth.GateMode = gateMode;
        _db.CompanyProfile.Save(profile);

        var cut = Render<SiloInvitesTab>(parameters => parameters
            .Add(p => p.CurrentUser, manager)
            .Add(p => p.TargetSilo, silo));

        var creator = cut.FindComponent<InviteLinkCreatorCard>();
        var fields = creator.FindComponents<MudTextField<string>>();
        Assert.Single(fields, tf => string.Equals(tf.Instance.Label, "Label (optional)", StringComparison.Ordinal));
        Assert.DoesNotContain(fields, tf => string.Equals(tf.Instance.Label, "Optional Unlock Code", StringComparison.Ordinal));
    }
}
