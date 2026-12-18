using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.HR;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Silos;

public sealed class SiloServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;
    private readonly IConfiguration _config;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly CalendarEventRepository _calendarEvents;
    private readonly SiloRepository _silos;
    private readonly SiloInviteLinkRepository _inviteLinks;
    private readonly SiloJoinRequestRepository _joinRequests;
    private readonly SiloCreationRequestRepository _creationRequests;
    private readonly OpenIdAccountRepository _openIdAccounts;
    private readonly ChatChannelRepository _channels;
    private readonly ChatCategoryRepository _categories;
    private readonly ChatMessageRepository _messages;
    private readonly ChatReadStateRepository _readStates;
    private readonly ChatPollRepository _polls;
    private readonly ReportedMessageRepository _reportedMessages;
    private readonly CoreContext _coreContext;
    private readonly HrContext _hrContext;
    private readonly CommunicationContext _commContext;
    private readonly UserPrivacyService _privacy;
    private readonly SiloService _siloService;

    private readonly Employee _admin;
    private readonly Employee _alice;
    private readonly Employee _bob;
    private readonly Employee _carol;

    public SiloServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_SiloTests_{Guid.NewGuid():N}");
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
        _calendarEvents = new CalendarEventRepository(_disk, _config);
        _silos = new SiloRepository(_disk, _config);
        _inviteLinks = new SiloInviteLinkRepository(_disk, _config);
        _joinRequests = new SiloJoinRequestRepository(_disk, _config);
        _creationRequests = new SiloCreationRequestRepository(_disk, _config);
        _openIdAccounts = new OpenIdAccountRepository(_disk, _config);
        _channels = new ChatChannelRepository(_disk, _config);
        _categories = new ChatCategoryRepository(_disk, _config);
        _messages = new ChatMessageRepository(_disk, _config, _companyProfile);
        _readStates = new ChatReadStateRepository(_disk, _config, _companyProfile);
        _polls = new ChatPollRepository(_disk, _config);
        _reportedMessages = new ReportedMessageRepository(_disk, _config);

        _companyProfile.Save(new CompanyProfile { CompanyName = "Acme Demo Server", Edition = "Family" });
        _categories.EnsureDefaultCategories();
        _channels.GetOrCreateDefaultGeneral();

        _admin = new Employee { Id = "emp-admin", FirstName = "Alex", LastName = "Owner", Email = "alex@acme.test", IsActive = true, IsAdmin = true };
        _alice = new Employee { Id = "emp-alice", FirstName = "Alice", LastName = "Friend", Email = "alice@acme.test", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _bob = new Employee { Id = "emp-bob", FirstName = "Bob", LastName = "Family", Email = "bob@acme.test", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _carol = new Employee { Id = "emp-carol", FirstName = "Carol", LastName = "Bridge", Email = "carol@acme.test", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _employees.Save(_admin);
        _employees.Save(_alice);
        _employees.Save(_bob);
        _employees.Save(_carol);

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

        _hrContext = new HrContext(_employees, _teams, _calendarEvents);
        _commContext = new CommunicationContext(
            _channels,
            _categories,
            _messages,
            _readStates,
            _reportedMessages,
            new AlbumRepository(_disk, _config),
            _companyProfile,
            new PhysicalVoiceRoomRepository(_disk, _config),
            _polls,
            new ArrivalCheckInRepository(_disk, _config),
            new MeetingRoomRepository(_disk, _config));

        _privacy = new UserPrivacyService(_companyProfile, _employees, _teams, null, _silos, _channels);
        _siloService = new SiloService(_coreContext, _hrContext, _commContext, new SiloStateService(), new ChatStateService(), _privacy);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task EnsureDefaultSiloAndMigrate_BackfillsLegacyDataAndPersistsAcrossReload()
    {
        var legacyTeam = new Team { Id = "team-legacy", Name = "Gaming", LeaderId = _alice.Id };
        _teams.Save(legacyTeam);
        _alice.TeamId = legacyTeam.Id;
        _employees.Save(_alice);

        var customCat = new ChatCategory { Id = "cat-custom", Name = "Hobbies", DisplayOrder = -590 };
        _categories.Save(customCat);

        _siloService.EnsureDefaultSiloAndMigrate();
        await _disk.FlushAllAsync();

        // Reload fresh repositories from disk to verify persistence
        var reloadedSilos = new SiloRepository(_disk, _config);
        reloadedSilos.LoadFromDisk();
        var defaultSilo = reloadedSilos.GetDefaultSilo();

        Assert.NotNull(defaultSilo);
        Assert.True(defaultSilo!.IsDefault);
        Assert.Equal("Acme Demo Server", defaultSilo.Name);
        Assert.Contains(_alice.Id, defaultSilo.MemberIds);
        Assert.Contains(_bob.Id, defaultSilo.MemberIds);

        var reloadedChannels = new ChatChannelRepository(_disk, _config);
        reloadedChannels.LoadFromDisk();
        Assert.Equal(SiloConstants.DefaultSiloId, reloadedChannels.GetById("general")!.SiloId);

        var reloadedTeams = new TeamRepository(_disk, _config);
        reloadedTeams.LoadFromDisk();
        var persistedTeam = reloadedTeams.GetById("team-legacy")!;
        Assert.Equal(SiloConstants.DefaultSiloId, persistedTeam.SiloId);
        Assert.Contains(_alice.Id, persistedTeam.MemberIds);

        var reloadedCats = new ChatCategoryRepository(_disk, _config);
        reloadedCats.LoadFromDisk();
        Assert.Equal(SiloConstants.DefaultSiloId, reloadedCats.GetById("sys_public")!.SiloId);
        Assert.Equal(SiloConstants.DefaultSiloId, reloadedCats.GetById("cat-custom")!.SiloId);
    }

    [Fact]
    public async Task CreateSilo_StartsWithoutChannelsByDefault_AndEnforcesManagerIsMember()
    {
        _siloService.EnsureDefaultSiloAndMigrate();

        var result = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            Description: "Immediate family",
            Color: "#43A047",
            MemberIds: [_bob.Id],
            ManagerIds: [_carol.Id]), _admin.Id);

        Assert.True(result.IsSuccess);
        var family = result.Value!;
        Assert.Contains(_bob.Id, family.MemberIds);
        Assert.Contains(_carol.Id, family.MemberIds); // Manager automatically added to MemberIds
        Assert.Contains(_carol.Id, family.ManagerIds);

        var defaultCat = _categories.GetById(family.DefaultCategoryId);
        Assert.NotNull(defaultCat);
        Assert.Equal(family.Id, defaultCat!.SiloId);
        Assert.True(defaultCat.IsSiloDefault);

        // Subsequent silos start empty (DM-only friendly) unless CreateDefaultChannel is opted in
        var familyChannels = _channels.GetAll().Where(c => c.SiloId == family.Id).ToList();
        Assert.Empty(familyChannels);
    }

    [Fact]
    public async Task CreateSilo_WithCreateDefaultChannelTrue_AutoCreatesGeneralChannel()
    {
        _siloService.EnsureDefaultSiloAndMigrate();

        var result = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Book Club",
            MemberIds: [_bob.Id],
            ManagerIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id);

        Assert.True(result.IsSuccess);
        var silo = result.Value!;
        var defaultCat = _categories.GetById(silo.DefaultCategoryId);
        Assert.NotNull(defaultCat);

        var siloChannels = _channels.GetAll().Where(c => c.SiloId == silo.Id).ToList();
        Assert.Single(siloChannels);
        Assert.Equal("General", siloChannels[0].Name);
        Assert.Equal(defaultCat!.Id, siloChannels[0].CategoryId);
        Assert.False(siloChannels[0].IsDefaultGeneral);
    }

    [Fact]
    public async Task RemoveMember_CascadesOutOfSiloGroupsAndChannelParticipants()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var familyRes = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_bob.Id, _carol.Id],
            ManagerIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id);
        var family = familyRes.Value!;

        var familyGroup = new Team { Id = "grp-parents", Name = "Parents", SiloId = family.Id, LeaderId = _bob.Id, MemberIds = [_bob.Id, _carol.Id] };
        _teams.Save(familyGroup);
        _bob.TeamId = familyGroup.Id;
        _employees.Save(_bob);

        var privateFamilyChannel = new ChatChannel
        {
            Id = "ch-family-priv",
            Name = "Surprise Party",
            ChannelType = ChatChannelType.General,
            SiloId = family.Id,
            ParticipantIds = [_bob.Id, _carol.Id],
            CreatedById = _carol.Id
        };
        _channels.Save(privateFamilyChannel);

        var removeRes = _siloService.RemoveMember(family.Id, _bob.Id, _carol.Id);
        Assert.True(removeRes.IsSuccess);

        Assert.False(family.IsMember(_bob.Id));
        Assert.DoesNotContain(_bob.Id, _teams.GetById("grp-parents")!.MemberIds);
        Assert.Equal(string.Empty, _teams.GetById("grp-parents")!.LeaderId);
        Assert.Equal(string.Empty, _employees.GetById(_bob.Id)!.TeamId);
        Assert.DoesNotContain(_bob.Id, _channels.GetById("ch-family-priv")!.ParticipantIds);
    }

    [Fact]
    public async Task PrivacyAndChatAuth_DefaultCrossSiloEverythingKeepsChannelsIsolated_AndSiloIsolatedBlocksCrossDm()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        // Put Alice only in Default ("Friends"), Bob only in Family, Carol in both
        _siloService.RemoveMember(SiloConstants.DefaultSiloId, _bob.Id, _admin.Id);
        var familyRes = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_bob.Id, _carol.Id],
            ManagerIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id);
        var family = familyRes.Value!;

        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext, _privacy, null, _silos);
        var friendsGeneral = _channels.GetById("general")!;
        var familyGeneral = _channels.GetAll().First(c => c.SiloId == family.Id);

        // Default preset is Cross-Silo Everything (Open): Alice & Bob can discover/DM, but channels remain strictly isolated per Silo!
        Assert.True(_privacy.CanDiscoverUser(_alice, _bob));
        Assert.True(chatAuth.CanUserAccessChannel(friendsGeneral, _alice));
        Assert.False(chatAuth.CanUserAccessChannel(familyGeneral, _alice));
        Assert.False(chatAuth.CanUserAccessChannel(friendsGeneral, _bob));
        Assert.True(chatAuth.CanUserAccessChannel(familyGeneral, _bob));
        Assert.True(chatAuth.CanUserAccessChannel(friendsGeneral, _carol));
        Assert.True(chatAuth.CanUserAccessChannel(familyGeneral, _carol));
        Assert.False(chatAuth.CanUserAccessChannel(familyGeneral, _admin)); // Admin not joined to Family

        // Admin joins Family -> now sees Family channels
        Assert.True(_siloService.SetAdminSelfMembership(family.Id, _admin.Id, join: true).IsSuccess);
        Assert.True(chatAuth.CanUserAccessChannel(familyGeneral, _admin));

        // Switch privacy to Isolated Silos -> Alice & Bob can no longer discover/DM across Silos
        var profile = _companyProfile.Get()!;
        profile.Privacy.ApplyPreset(PrivacyPreset.SiloIsolated);
        _companyProfile.Save(profile);

        Assert.False(_privacy.CanDiscoverUser(_alice, _bob));
        Assert.True(_privacy.CanDiscoverUser(_alice, _carol));
        Assert.True(_privacy.CanDiscoverUser(_bob, _carol));
        Assert.False(chatAuth.CanUserAccessChannel(familyGeneral, _alice));
    }

    [Fact]
    public async Task CrossSiloSharedContent_BlocksOrAllowsPollEventAndAlbumCrossPosting()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        _siloService.RemoveMember(SiloConstants.DefaultSiloId, _bob.Id, _admin.Id);
        _carol.Permissions.Add(AppPermissions.Albums.View);
        _employees.Save(_carol);

        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_bob.Id, _carol.Id],
            ManagerIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;

        var friendsGeneral = _channels.GetById("general")!;
        var friendsGames = new ChatChannel
        {
            Id = "ch-friends-games",
            Name = "Games",
            ChannelType = ChatChannelType.General,
            SiloId = SiloConstants.DefaultSiloId,
            CreatedById = _carol.Id
        };
        _channels.Save(friendsGames);
        var familyGeneral = _channels.GetAll().First(c => c.SiloId == family.Id);

        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext, _privacy, null, _silos);
        var pollService = new PollService(_commContext, _hrContext, chatAuth, new ChatStateService(), privacyService: _privacy);
        var calendarService = new CalendarService(_hrContext, _coreContext, new ChatStateService(), null, chatAuth, _privacy);
        var crypto = new CryptoService();
        var escrow = new ServerEscrowService(_companyProfile, _coreContext.ServerConfigs, crypto, NullLogger<ServerEscrowService>.Instance, _config);
        var albumService = new AlbumService(_commContext, _hrContext, crypto, escrow, chatAuth, privacyService: _privacy);

        // 1. Switch to Isolated Silos (AllowCrossSiloSharedContent = false)
        var profile = _companyProfile.Get()!;
        profile.Privacy.ApplyPreset(PrivacyPreset.SiloIsolated);
        _companyProfile.Save(profile);

        var poll = new ChatPoll
        {
            Id = "poll-friends-1",
            ChannelId = friendsGeneral.Id,
            CreatorId = _carol.Id,
            Question = "Friday Movie?",
            Options = [new ChatPollOption { Id = "o1", Text = "Sci-Fi" }, new ChatPollOption { Id = "o2", Text = "Comedy" }]
        };
        _polls.Save(poll);

        // Same-silo cross-post is allowed
        Assert.True(pollService.SharePollWithChannel(poll.Id, _carol.Id, friendsGames.Id).IsSuccess);
        // Cross-silo poll share is blocked & hidden from mention picker in Family channel
        var blockedPoll = pollService.SharePollWithChannel(poll.Id, _carol.Id, familyGeneral.Id);
        Assert.False(blockedPoll.IsSuccess);
        Assert.Equal("FORBIDDEN", blockedPoll.Code);
        Assert.DoesNotContain(pollService.GetActiveMentionablePollsForUser(familyGeneral.Id, _carol.Id), s => s.Poll.Id == poll.Id);

        // Cross-silo event share is blocked
        var familyEvent = new CalendarEvent
        {
            Id = "evt-family-bbq",
            Title = "Family BBQ",
            EmployeeId = _carol.Id,
            IsCompanyWide = true,
            SiloId = family.Id,
            Start = DateTime.UtcNow.AddDays(2),
            End = DateTime.UtcNow.AddDays(2).AddHours(3)
        };
        calendarService.SaveEvent(familyEvent, _carol.Id);
        var blockedEvent = calendarService.ShareEventWithChannel(familyEvent.Id, _carol.Id, friendsGeneral.Id);
        Assert.False(blockedEvent.IsSuccess);
        Assert.Equal("FORBIDDEN", blockedEvent.Code);

        // Cross-silo album share is blocked once album is bound to Friends silo
        var album = new Album
        {
            Id = "alb-friends-trip",
            Title = "Friends Roadtrip",
            OwnerId = _carol.Id,
            SharedWithChannelIds = [friendsGeneral.Id]
        };
        _commContext.Albums!.Save(album);
        var blockedAlbum = albumService.ShareAlbumWithChannel(album.Id, _carol.Id, familyGeneral.Id, null);
        Assert.False(blockedAlbum.IsSuccess);
        Assert.Equal("FORBIDDEN", blockedAlbum.Code);

        // 2. Switch to Cross-Silo Everything (AllowCrossSiloSharedContent = true) -> all 3 succeed!
        profile.Privacy.ApplyPreset(PrivacyPreset.Open);
        _companyProfile.Save(profile);

        Assert.True(pollService.SharePollWithChannel(poll.Id, _carol.Id, familyGeneral.Id).IsSuccess);
        Assert.Contains(pollService.GetActiveMentionablePollsForUser(familyGeneral.Id, _carol.Id), s => s.Poll.Id == poll.Id);
        Assert.True(calendarService.ShareEventWithChannel(familyEvent.Id, _carol.Id, friendsGeneral.Id).IsSuccess);
        Assert.True(albumService.ShareAlbumWithChannel(album.Id, _carol.Id, familyGeneral.Id, null).IsSuccess);
    }

    [Fact]
    public async Task CalendarService_ScopesAllMemberEventsToSilo()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        _siloService.RemoveMember(SiloConstants.DefaultSiloId, _bob.Id, _admin.Id);
        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_bob.Id, _carol.Id]), _admin.Id)).Value!;

        var calendar = new CalendarService(_hrContext, _coreContext);
        var familyDinner = new CalendarEvent
        {
            Id = "evt-family",
            Title = "Sunday Dinner",
            EmployeeId = _bob.Id,
            IsCompanyWide = true,
            SiloId = family.Id,
            Start = DateTime.UtcNow.AddDays(1),
            End = DateTime.UtcNow.AddDays(1).AddHours(2)
        };
        calendar.SaveEvent(familyDinner, _bob.Id);

        Assert.True(calendar.CanUserViewEvent(familyDinner, _bob));
        Assert.True(calendar.CanUserViewEvent(familyDinner, _carol));
        Assert.False(calendar.CanUserViewEvent(familyDinner, _alice));
    }

    [Fact]
    public async Task CreateAndUpdateSilo_EnforcesUniqueColorAndIconAndAutoAssignsUnusedDefaults()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = _siloService.GetDefaultSilo();

        // Creating a second silo with omitted color/icon auto-assigns unused unique values
        var secondRes = await _siloService.CreateSiloAsync(new CreateSiloRequest(Name: "Friends"), _admin.Id);
        Assert.True(secondRes.IsSuccess);
        var second = secondRes.Value!;
        Assert.NotEqual(SiloConstants.ResolveColor(defaultSilo.Color), SiloConstants.ResolveColor(second.Color), StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(SiloConstants.ResolveIcon(defaultSilo.Icon), SiloConstants.ResolveIcon(second.Icon), StringComparer.Ordinal);

        // Creating a silo with an already-taken color fails with DUPLICATE_COLOR
        var dupColor = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Gaming",
            Color: second.Color,
            Icon: MudBlazor.Icons.Material.Filled.SportsEsports), _admin.Id);
        Assert.False(dupColor.IsSuccess);
        Assert.Equal("DUPLICATE_COLOR", dupColor.Code);

        // Creating a silo with an already-taken icon fails with DUPLICATE_ICON
        var dupIcon = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Gaming",
            Color: "#D81B60",
            Icon: second.Icon), _admin.Id);
        Assert.False(dupIcon.IsSuccess);
        Assert.Equal("DUPLICATE_ICON", dupIcon.Code);

        // Updating a silo to another silo's color or icon fails, while renaming with its own color/icon succeeds
        var badColorUpdate = _siloService.UpdateSilo(second.Id, new UpdateSiloRequest(
            Name: "Friends",
            Color: defaultSilo.Color,
            Icon: second.Icon), _admin.Id);
        Assert.False(badColorUpdate.IsSuccess);
        Assert.Equal("DUPLICATE_COLOR", badColorUpdate.Code);

        var badIconUpdate = _siloService.UpdateSilo(second.Id, new UpdateSiloRequest(
            Name: "Friends",
            Color: second.Color,
            Icon: SiloConstants.ResolveIcon(defaultSilo.Icon)), _admin.Id);
        Assert.False(badIconUpdate.IsSuccess);
        Assert.Equal("DUPLICATE_ICON", badIconUpdate.Code);

        var okUpdate = _siloService.UpdateSilo(second.Id, new UpdateSiloRequest(
            Name: "Close Friends",
            Color: "#D81B60",
            Icon: MudBlazor.Icons.Material.Filled.Favorite), _admin.Id);
        Assert.True(okUpdate.IsSuccess);
        Assert.Equal("Close Friends", okUpdate.Value!.Name);
        Assert.Equal("#D81B60", okUpdate.Value.Color);
        Assert.Equal(MudBlazor.Icons.Material.Filled.Favorite, okUpdate.Value.Icon);
    }

    [Fact]
    public void MaterialIconCatalogService_BuildsCachedJsonWithSuggestedFilledAndOutlined()
    {
        var catalog = new Spokes_Server.Core.Services.UI.MaterialIconCatalogService();
        var bytes1 = catalog.GetCatalogJsonBytes();
        var bytes2 = catalog.GetCatalogJsonBytes();

        Assert.Same(bytes1, bytes2);
        Assert.True(catalog.TotalCount > 1000);
        Assert.False(string.IsNullOrWhiteSpace(catalog.GetETag()));

        using var doc = System.Text.Json.JsonDocument.Parse(bytes1);
        Assert.True(doc.RootElement.GetProperty("suggested").GetArrayLength() >= 40);
        Assert.True(doc.RootElement.GetProperty("filled").GetArrayLength() > 500);
        Assert.True(doc.RootElement.GetProperty("outlined").GetArrayLength() > 500);
    }

    [Fact]
    public async Task SiloPermissions_CreateAppearanceAndCreationRequestWorkflow_PersistsCorrectly()
    {
        _siloService.EnsureDefaultSiloAndMigrate();

        // 1. User with Silos.Create creates a silo -> automatically becomes manager + member
        _alice.Permissions.Add(AppPermissions.Silos.Create);
        _employees.Save(_alice);

        var createRes = await _siloService.CreateSiloAsync(new CreateSiloRequest(Name: "Book Club"), _alice.Id);
        Assert.True(createRes.IsSuccess);
        var bookClub = createRes.Value!;
        Assert.True(bookClub.IsManager(_alice.Id));
        Assert.True(bookClub.IsMember(_alice.Id));

        // 2. Silo Manager can update appearance (name/color/icon), non-manager cannot, and manager cannot delete
        var renameRes = _siloService.UpdateSiloAppearance(bookClub.Id, new UpdateSiloAppearanceRequest(
            Name: "Weekend Readers",
            Description: "Monthly picks",
            Color: "#00897B",
            Icon: MudBlazor.Icons.Material.Filled.MenuBook), _alice.Id);
        Assert.True(renameRes.IsSuccess);
        Assert.Equal("Weekend Readers", _silos.GetById(bookClub.Id)!.Name);

        var nonMgrRes = _siloService.UpdateSiloAppearance(bookClub.Id, new UpdateSiloAppearanceRequest("Hijack"), _bob.Id);
        Assert.False(nonMgrRes.IsSuccess);
        Assert.Equal("ACCESS_DENIED", nonMgrRes.Code);

        var mgrDeleteRes = await _siloService.DeleteSiloAsync(bookClub.Id, _alice.Id);
        Assert.False(mgrDeleteRes.IsSuccess);
        Assert.Equal("ACCESS_DENIED", mgrDeleteRes.Code);

        // 3. Member with Silos.Request submits SiloCreationRequest -> Silos.ManageAll approves -> creates silo with requester as manager
        _bob.Permissions.Add(AppPermissions.Silos.Request);
        _employees.Save(_bob);
        _carol.Permissions.Add(AppPermissions.Silos.ManageAll);
        _employees.Save(_carol);

        var joinService = new SiloJoinService(_coreContext, _hrContext, _siloService, new SiloStateService());
        var submitRes = await joinService.SubmitSiloCreationRequestAsync(
            new SubmitSiloCreationRequestInput("Cycling Crew", "Sunday rides", "#FB8C00", MudBlazor.Icons.Material.Filled.DirectionsBike),
            _bob.Id);
        Assert.True(submitRes.IsSuccess);
        Assert.Equal(1, joinService.GetPendingSiloCreationRequestCountForUser(_carol));
        Assert.Equal(0, joinService.GetPendingSiloCreationRequestCountForUser(_bob));

        var approveRes = await joinService.ApproveSiloCreationRequestAsync(submitRes.Value!.Id, _carol.Id);
        Assert.True(approveRes.IsSuccess);
        Assert.Equal(SiloCreationRequestStatus.Approved, approveRes.Value.Request.Status);
        Assert.True(approveRes.Value.CreatedSilo.IsManager(_bob.Id));
        Assert.Equal(0, joinService.GetPendingSiloCreationRequestCountForUser(_carol));

        // 4. Decline workflow persists cleanly
        var secondReq = await joinService.SubmitSiloCreationRequestAsync(
            new SubmitSiloCreationRequestInput("Temp Silo"),
            _bob.Id);
        Assert.True(secondReq.IsSuccess);
        var declineRes = joinService.DeclineSiloCreationRequest(secondReq.Value!.Id, _carol.Id, "Not needed");
        Assert.True(declineRes.IsSuccess);
        Assert.Equal(SiloCreationRequestStatus.Declined, _creationRequests.GetById(secondReq.Value.Id)!.Status);
    }

    [Fact]
    public async Task CalendarService_DefaultOpenPresetBlocksNonAdminServerWideEvents_AndSupportsMultiSiloSharing()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = _siloService.GetDefaultSilo();
        _siloService.RemoveMember(defaultSilo.Id, _bob.Id, _admin.Id);
        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_bob.Id, _carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;
        var hobby = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Hobby",
            MemberIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;

        // Default Open preset should NOT allow regular multi-silo users to create server-wide all-silo events
        var privacy = _companyProfile.Get().Privacy;
        Assert.False(privacy.AllowCrossSiloCalendarAllMembers);
        Assert.Equal(PrivacyPreset.Open, privacy.DetectMatchingPreset());

        var calendar = new CalendarService(_hrContext, _coreContext);
        var serverWideAttempt = new CalendarEvent
        {
            Id = "evt-server-wide-blocked",
            Title = "Broadcast",
            EmployeeId = _carol.Id,
            IsCompanyWide = true,
            Start = DateTime.UtcNow.AddDays(1),
            End = DateTime.UtcNow.AddDays(1).AddHours(1)
        };
        Assert.Throws<UnauthorizedAccessException>(() => calendar.SaveEvent(serverWideAttempt, _carol.Id));

        // Carol (member of default, Family, Hobby) can share directly with Family + Hobby silos
        var multiSiloEvent = new CalendarEvent
        {
            Id = "evt-multi-silo",
            Title = "Combined Picnic",
            EmployeeId = _carol.Id,
            SharedSiloIds = [family.Id, hobby.Id],
            Start = DateTime.UtcNow.AddDays(2),
            End = DateTime.UtcNow.AddDays(2).AddHours(2)
        };
        calendar.SaveEvent(multiSiloEvent, _carol.Id);

        Assert.True(calendar.CanUserViewEvent(multiSiloEvent, _bob));   // in Family
        Assert.True(calendar.CanUserViewEvent(multiSiloEvent, _carol)); // creator + in both
        Assert.False(calendar.CanUserViewEvent(multiSiloEvent, _alice)); // only in Default

        // Bob (not in Default silo) cannot share an event to Default silo
        var unauthorizedSiloEvent = new CalendarEvent
        {
            Id = "evt-unauth-silo",
            Title = "Sneaky",
            EmployeeId = _bob.Id,
            SharedSiloIds = [defaultSilo.Id],
            Start = DateTime.UtcNow.AddDays(3),
            End = DateTime.UtcNow.AddDays(3).AddHours(1)
        };
        Assert.Throws<UnauthorizedAccessException>(() => calendar.SaveEvent(unauthorizedSiloEvent, _bob.Id));
    }

    [Fact]
    public async Task CalendarEventChannelSharing_RespectsMultiSiloPrivacyAndSameSiloNonOwnerMentions()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = _siloService.GetDefaultSilo();
        _siloService.RemoveMember(defaultSilo.Id, _bob.Id, _admin.Id);
        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Family",
            MemberIds: [_bob.Id, _carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;
        var hobby = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Hobby",
            MemberIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;

        var profile = _companyProfile.Get();
        profile.Privacy.AllowCrossSiloSharedContent = false;
        _companyProfile.Save(profile);

        var defaultGeneral = _channels.GetAll().First(c => c.ChannelType == ChatChannelType.General && c.SiloId == defaultSilo.Id);
        var familyGeneral = _channels.GetAll().First(c => c.ChannelType == ChatChannelType.General && c.SiloId == family.Id);
        var hobbyGeneral = _channels.GetAll().First(c => c.ChannelType == ChatChannelType.General && c.SiloId == hobby.Id);

        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext, _privacy, null, _silos);
        var calendar = new CalendarService(_hrContext, _coreContext, new ChatStateService(), null, chatAuth, _privacy);

        // 1. Multi-silo event (Family + Hobby, SiloId == null)
        var multiSiloEvent = new CalendarEvent
        {
            Id = "evt-multi-share-1",
            Title = "Joint Gathering",
            EmployeeId = _carol.Id,
            SharedSiloIds = [family.Id, hobby.Id],
            Start = DateTime.UtcNow.AddDays(2),
            End = DateTime.UtcNow.AddDays(2).AddHours(2)
        };
        calendar.SaveEvent(multiSiloEvent, _carol.Id);
        var persistedMulti = calendar.GetEventById(multiSiloEvent.Id)!;
        Assert.Null(persistedMulti.SiloId);

        // Allowed in Family and Hobby channels, blocked in Default channel (outside SharedSiloIds)
        Assert.True(calendar.CanUserShareEventToChannel(persistedMulti, _carol, familyGeneral.Id));
        Assert.True(calendar.CanUserShareEventToChannel(persistedMulti, _carol, hobbyGeneral.Id));
        Assert.False(calendar.CanUserShareEventToChannel(persistedMulti, _carol, defaultGeneral.Id));
        Assert.False(calendar.ShareEventWithChannel(persistedMulti.Id, _carol.Id, defaultGeneral.Id).IsSuccess);

        // Non-owner Bob (member of Family) can mention the Family-scoped event inside Family's channel
        Assert.True(calendar.CanUserShareEventToChannel(persistedMulti, _bob, familyGeneral.Id));
        Assert.True(calendar.ShareEventWithChannel(persistedMulti.Id, _bob.Id, familyGeneral.Id).IsSuccess);

        // 2. Legacy single-silo IsCompanyWide event (IsCompanyWide = true, SiloId = family.Id)
        var legacySingleSilo = new CalendarEvent
        {
            Id = "evt-legacy-silo-wide",
            Title = "Legacy Family Night",
            EmployeeId = _bob.Id,
            IsCompanyWide = true,
            SiloId = family.Id,
            Start = DateTime.UtcNow.AddDays(3),
            End = DateTime.UtcNow.AddDays(3).AddHours(2)
        };
        _hrContext.CalendarEvents.Save(legacySingleSilo);

        // Non-owner Carol (in Family + Default) MUST NOT bypass cross-silo privacy to post it in Default
        Assert.False(calendar.CanUserShareEventToChannel(legacySingleSilo, _carol, defaultGeneral.Id));
        var legacyCrossAttempt = calendar.ShareEventWithChannel(legacySingleSilo.Id, _carol.Id, defaultGeneral.Id);
        Assert.False(legacyCrossAttempt.IsSuccess);
        Assert.Equal("FORBIDDEN", legacyCrossAttempt.Code);

        // Non-owner Carol CAN mention it inside Family's channel
        Assert.True(calendar.CanUserShareEventToChannel(legacySingleSilo, _carol, familyGeneral.Id));
        Assert.True(calendar.ShareEventWithChannel(legacySingleSilo.Id, _carol.Id, familyGeneral.Id).IsSuccess);
    }

    [Fact]
    public async Task SetDefaultNewUserSilo_SwitchesOrClearsDefault_PersistsAcrossReload_AndPreservesSysPublicOwnership()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var originalDefault = _siloService.GetDefaultSilo();
        Assert.Equal(originalDefault.Id, _siloService.GetDefaultNewUserSilo()?.Id);

        var family = (await _siloService.CreateSiloAsync(new CreateSiloRequest(Name: "Family"), _admin.Id)).Value!;

        // Non-admin cannot change default silo
        var denied = _siloService.SetDefaultNewUserSilo(family.Id, _alice.Id);
        Assert.False(denied.IsSuccess);
        Assert.Equal("ACCESS_DENIED", denied.Code);

        // Switch default silo to Family
        var setFamily = _siloService.SetDefaultNewUserSilo(family.Id, _admin.Id);
        Assert.True(setFamily.IsSuccess);
        Assert.Equal(family.Id, _siloService.GetDefaultNewUserSilo()?.Id);
        Assert.True(_silos.GetById(family.Id)!.IsDefault);
        Assert.False(_silos.GetById(originalDefault.Id)!.IsDefault);

        // EnsureDefaultSiloAndMigrate must NOT re-parent sys_public away from "default"
        _siloService.EnsureDefaultSiloAndMigrate();
        Assert.Equal(SiloConstants.DefaultSiloId, _categories.GetById(SiloConstants.DefaultSiloCategoryId)!.SiloId);

        // Clear default silo to None ("")
        var setNone = _siloService.SetDefaultNewUserSilo(string.Empty, _admin.Id);
        Assert.True(setNone.IsSuccess);
        Assert.Null(_siloService.GetDefaultNewUserSilo());
        Assert.All(_silos.GetAll(), s => Assert.False(s.IsDefault));

        // Verify persistence across disk reload
        await _disk.FlushAllAsync();
        var reloadedProfile = new CompanyProfileRepository(_disk, _config);
        var reloadedSilos = new SiloRepository(_disk, _config);
        reloadedSilos.LoadFromDisk();
        Assert.Equal(string.Empty, reloadedProfile.Get().DefaultSiloId);
        Assert.All(reloadedSilos.GetAll(), s => Assert.False(s.IsDefault));

        // Original bootstrap silo can now be deleted because it is no longer default and 2+ silos exist
        var deleteOriginal = await _siloService.DeleteSiloAsync(originalDefault.Id, _admin.Id);
        Assert.True(deleteOriginal.IsSuccess);
        Assert.Single(_silos.GetAll());

        // Re-running startup migration does NOT resurrect the deleted bootstrap silo
        _siloService.EnsureDefaultSiloAndMigrate();
        Assert.Single(_silos.GetAll());
        Assert.Null(_silos.GetById(SiloConstants.DefaultSiloId));
    }

    [Fact]
    public async Task SetUserSilos_ScopesManagersToManagedSilos_PreservesUnmanagedMemberships_AndCascadesRemovals()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var managedA = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Managed A",
            MemberIds: [_bob.Id],
            ManagerIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;
        var managedB = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Managed B",
            MemberIds: [],
            ManagerIds: [_carol.Id]), _admin.Id)).Value!;
        var unmanagedC = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Unmanaged C",
            MemberIds: [_bob.Id]), _admin.Id)).Value!;

        // Admin sees all silos as assignable; Carol only sees Managed A & Managed B
        Assert.Equal(4, _siloService.GetAssignableSilos(_admin).Count);
        var carolAssignable = _siloService.GetAssignableSilos(_carol).Select(s => s.Id).ToHashSet();
        Assert.Equal(new HashSet<string> { managedA.Id, managedB.Id }, carolAssignable);

        // Carol attempts to grant Alice access to Unmanaged C -> rejected
        var unauthorized = _siloService.SetUserSilos(_alice.Id, [managedA.Id, unmanagedC.Id], _carol.Id);
        Assert.False(unauthorized.IsSuccess);
        Assert.Equal("ACCESS_DENIED", unauthorized.Code);
        Assert.False(_siloService.IsMember(managedA.Id, _alice.Id));
        Assert.False(_siloService.IsMember(unmanagedC.Id, _alice.Id));

        // Carol moves Bob from Managed A to Managed B; Bob's membership in Default & Unmanaged C must stay untouched
        var moveRes = _siloService.SetUserSilos(_bob.Id, [managedB.Id], _carol.Id);
        Assert.True(moveRes.IsSuccess);
        Assert.False(_siloService.IsMember(managedA.Id, _bob.Id));
        Assert.True(_siloService.IsMember(managedB.Id, _bob.Id));
        Assert.True(_siloService.IsMember(unmanagedC.Id, _bob.Id));
        Assert.True(_siloService.IsMember(SiloConstants.DefaultSiloId, _bob.Id));

        // Admin can clear all silos from Bob cleanly
        var clearRes = _siloService.SetUserSilos(_bob.Id, [], _admin.Id);
        Assert.True(clearRes.IsSuccess);
        Assert.Empty(_siloService.GetUserSilos(_bob.Id));

        // Restart migration must NEVER sweep intentionally silo-less Bob back into Default Silo
        _siloService.EnsureDefaultSiloAndMigrate();
        Assert.Empty(_siloService.GetUserSilos(_bob.Id));
    }

    [Fact]
    public async Task UpdateSiloOrders_PersistsAcrossReloadSyncsCategoryBlocksAndEnforcesAdminAuth()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var siloB = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Gaming",
            MemberIds: [_admin.Id, _alice.Id],
            ManagerIds: [_alice.Id]), _admin.Id)).Value!;
        var siloC = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Book Club",
            MemberIds: [_admin.Id, _alice.Id]), _admin.Id)).Value!;

        // Non-admin Silo Manager cannot reorder global default silos
        var denied = _siloService.UpdateSiloOrders(
            new Dictionary<string, int> { [siloB.Id] = 0, [SiloConstants.DefaultSiloId] = 1 },
            _alice.Id);
        Assert.False(denied.IsSuccess);
        Assert.Equal("ACCESS_DENIED", denied.Code);

        // Admin reorders: Book Club -> Gaming -> Default
        var ok = _siloService.UpdateSiloOrders(
            new Dictionary<string, int>
            {
                [siloC.Id] = 0,
                [siloB.Id] = 1,
                [SiloConstants.DefaultSiloId] = 2
            },
            _admin.Id,
            syncCategoryBlocks: true);
        Assert.True(ok.IsSuccess);

        // Verify disk persistence after reloading repository from disk
        await _disk.FlushAllAsync();
        var reloadedSilos = new SiloRepository(_disk, _config);
        Assert.Equal([siloC.Id, siloB.Id, SiloConstants.DefaultSiloId], reloadedSilos.GetOrdered().Select(s => s.Id));

        // Verify ChatCategory.DisplayOrder blocks stayed synchronized with the new default silo order
        var reloadedCats = new ChatCategoryRepository(_disk, _config).GetAll().OrderBy(c => c.DisplayOrder).ToList();
        var idxC = reloadedCats.FindIndex(c => c.Id == siloC.DefaultCategoryId);
        var idxB = reloadedCats.FindIndex(c => c.Id == siloB.DefaultCategoryId);
        var idxDef = reloadedCats.FindIndex(c => c.Id == SiloConstants.DefaultSiloCategoryId);
        Assert.True(idxC < idxB && idxB < idxDef);

        // Personal CustomSiloOrder overrides server default in GetUserSilos & GetManagedSilos
        _alice.CustomSiloOrder = new Dictionary<string, int>
        {
            [SiloConstants.DefaultSiloId] = 0,
            [siloB.Id] = 1
        };
        _employees.Save(_alice);
        Assert.Equal([SiloConstants.DefaultSiloId, siloB.Id, siloC.Id], _siloService.GetUserSilos(_alice.Id).Select(s => s.Id));
    }

    [Fact]
    public async Task DelegatedSiloManager_CannotEvictGlobalAdminViaUpdateOrRemoveMember()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var delegateAdmin = new Employee
        {
            Id = "emp-silo-delegate",
            FirstName = "Delegate",
            LastName = "Settings",
            IsActive = true,
            IsAdmin = false,
            Permissions = [AppPermissions.Admin.ManageSettings, AppPermissions.Silos.ManageAll]
        };
        _employees.Save(delegateAdmin);

        var silo = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Operations",
            MemberIds: [_admin.Id, delegateAdmin.Id, _alice.Id],
            ManagerIds: [delegateAdmin.Id]), _admin.Id)).Value!;

        var removeRes = _siloService.RemoveMember(silo.Id, _admin.Id, delegateAdmin.Id);
        Assert.False(removeRes.IsSuccess);
        Assert.Equal("FORBIDDEN", removeRes.Code);
        Assert.True(_siloService.IsMember(silo.Id, _admin.Id));

        var updateRes = _siloService.UpdateSilo(silo.Id, new UpdateSiloRequest(
            Name: "Operations",
            MemberIds: [delegateAdmin.Id, _alice.Id],
            ManagerIds: [delegateAdmin.Id]), delegateAdmin.Id);
        Assert.False(updateRes.IsSuccess);
        Assert.Equal("FORBIDDEN", updateRes.Code);
        Assert.True(_siloService.IsMember(silo.Id, _admin.Id));
    }

    [Fact]
    public async Task ToggleSiloMemberSuspension_EnforcesSiloScopedReadOnly_PersistsAcrossReload_AndProtectsManagersAndAdmins()
    {
        _siloService.EnsureDefaultSiloAndMigrate();
        var siloA = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Community A",
            MemberIds: [_admin.Id, _alice.Id, _bob.Id, _carol.Id],
            ManagerIds: [_alice.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;
        var siloB = (await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Community B",
            MemberIds: [_bob.Id, _carol.Id],
            ManagerIds: [_carol.Id],
            CreateDefaultChannel: true), _admin.Id)).Value!;

        var channelA = _channels.GetAll().First(c => c.ChannelType == ChatChannelType.General && c.SiloId == siloA.Id);
        var channelB = _channels.GetAll().First(c => c.ChannelType == ChatChannelType.General && c.SiloId == siloB.Id);
        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext, _privacy, null, _silos);

        // Silo Manager Alice cannot suspend herself, Global Admin, or unmanaged Silo B member
        Assert.False(_siloService.ToggleSiloMemberSuspension(siloA.Id, _alice.Id, _alice.Id).IsSuccess);
        Assert.False(_siloService.ToggleSiloMemberSuspension(siloA.Id, _admin.Id, _alice.Id).IsSuccess);
        Assert.False(_siloService.ToggleSiloMemberSuspension(siloB.Id, _bob.Id, _alice.Id).IsSuccess);

        // Suspend Bob inside Silo A
        var suspendRes = _siloService.ToggleSiloMemberSuspension(siloA.Id, _bob.Id, _alice.Id);
        Assert.True(suspendRes.IsSuccess);
        Assert.True(suspendRes.Value);
        Assert.True(_siloService.IsUserSuspendedInSilo(siloA.Id, _bob.Id));
        Assert.False(_siloService.IsUserSuspendedInSilo(siloB.Id, _bob.Id));

        // Bob is read-only in Silo A (can read, cannot post/react/edit/delete), but fully writable in Silo B
        var bobMsgA = new ChatMessage { Id = "m-a", ChannelId = channelA.Id, SenderId = _bob.Id, Content = "Hi A" };
        var bobMsgB = new ChatMessage { Id = "m-b", ChannelId = channelB.Id, SenderId = _bob.Id, Content = "Hi B" };
        Assert.True(chatAuth.CanUserAccessChannel(channelA, _bob));
        Assert.False(chatAuth.CanUserPostToChannel(channelA, _bob));
        Assert.False(chatAuth.CanUserModifyMessage(bobMsgA, channelA, _bob));
        Assert.False(chatAuth.CanUserDeleteMessage(bobMsgA, channelA, _bob));
        Assert.False(_privacy.CanReactInChannel(channelA, _bob));

        Assert.True(chatAuth.CanUserPostToChannel(channelB, _bob));
        Assert.True(chatAuth.CanUserModifyMessage(bobMsgB, channelB, _bob));
        Assert.True(chatAuth.CanUserDeleteMessage(bobMsgB, channelB, _bob));
        Assert.True(_privacy.CanReactInChannel(channelB, _bob));

        // Persistence across reload
        await _disk.FlushAllAsync();
        var reloadedSilos = new SiloRepository(_disk, _config);
        reloadedSilos.LoadFromDisk();
        Assert.True(reloadedSilos.IsUserSuspendedInSilo(siloA.Id, _bob.Id));

        // Unsuspend restores full access in Silo A
        var unsuspendRes = _siloService.ToggleSiloMemberSuspension(siloA.Id, _bob.Id, _alice.Id);
        Assert.True(unsuspendRes.IsSuccess);
        Assert.False(unsuspendRes.Value);
        Assert.True(chatAuth.CanUserPostToChannel(channelA, _bob));
        Assert.True(_privacy.CanReactInChannel(channelA, _bob));
    }

    [Fact]
    public async Task EnsureDefaultSiloAndMigrate_LegacyTeamSiloIsolation_PromotesTeamsToDedicatedSilosAndPreservesIsolation()
    {
        // Simulate a legacy v2026.12.0 company.json saved with TeamSilo (Preset = 1, BaseScope = SameTeam = 1)
        // where AllowCrossSiloSharedContent was absent on disk (so it deserialized with default true).
        var profile = _companyProfile.Get()!;
        profile.Privacy = new PrivacyConfig
        {
            Preset = PrivacyPreset.SiloIsolated,
            BaseScope = NetworkScope.SameSilo,
            DiscoveryMethod = UserDiscoveryMethod.None,
            AllowCrossSiloSharedContent = true
        };
        _companyProfile.Save(profile);

        // Two isolated teams: Alpha (Alice via Team.MemberIds) and Beta (Bob via legacy Employee.TeamId);
        // Carol belongs to no team; Dave is temporarily deactivated in Beta; Eve is banned.
        var teamAlpha = new Team { Id = "team-alpha", Name = "Alpha Family", MemberIds = [_alice.Id] };
        var teamBeta = new Team { Id = "team-beta", Name = "Beta Friends", MemberIds = [] };
        _teams.Save(teamAlpha);
        _teams.Save(teamBeta);

        _bob.TeamId = teamBeta.Id;
        _employees.Save(_bob);

        var deactivatedDave = new Employee
        {
            Id = "emp-dave-inactive",
            FirstName = "Dave",
            LastName = "Inactive",
            Email = "dave@acme.test",
            IsActive = false,
            TeamId = teamBeta.Id
        };
        var bannedEve = new Employee
        {
            Id = "emp-eve-banned",
            FirstName = "Eve",
            LastName = "Banned",
            Email = "eve@acme.test",
            IsActive = true,
            IsBanned = true,
            TeamId = teamAlpha.Id
        };
        _employees.Save(deactivatedDave);
        _employees.Save(bannedEve);

        var alphaChannel = new ChatChannel { Id = "ch-alpha", Name = "Alpha Chat", ChannelType = ChatChannelType.Team, LinkedEntityId = teamAlpha.Id };
        var betaChannel = new ChatChannel { Id = "ch-beta", Name = "Beta Chat", ChannelType = ChatChannelType.Team, LinkedEntityId = teamBeta.Id };
        _channels.Save(alphaChannel);
        _channels.Save(betaChannel);

        // First boot migration
        _siloService.EnsureDefaultSiloAndMigrate();

        // Reload from disk to verify persistence
        await _disk.FlushAllAsync();
        var reloadedProfile = new CompanyProfileRepository(_disk, _config);
        reloadedProfile.LoadFromDisk();
        var reloadedSilos = new SiloRepository(_disk, _config);
        reloadedSilos.LoadFromDisk();
        var reloadedTeams = new TeamRepository(_disk, _config);
        reloadedTeams.LoadFromDisk();
        var reloadedChannels = new ChatChannelRepository(_disk, _config);
        reloadedChannels.LoadFromDisk();

        // Legacy isolated preset normalized AllowCrossSiloSharedContent = false
        Assert.False(reloadedProfile.Get()!.Privacy.AllowCrossSiloSharedContent);
        Assert.Equal(PrivacyPreset.SiloIsolated, reloadedProfile.Get()!.Privacy.DetectMatchingPreset());

        // 3 silos exist: default + Alpha + Beta
        Assert.Equal(3, reloadedSilos.GetAll().Count);
        var defaultSilo = reloadedSilos.GetById(SiloConstants.DefaultSiloId)!;
        var alphaSilo = reloadedSilos.GetById("silo_team_team-alpha")!;
        var betaSilo = reloadedSilos.GetById("silo_team_team-beta")!;
        Assert.NotNull(alphaSilo);
        Assert.NotNull(betaSilo);
        Assert.NotEqual(SiloConstants.DefaultIcon, SiloConstants.ResolveIcon(alphaSilo.Icon));
        Assert.NotEqual(SiloConstants.DefaultIcon, SiloConstants.ResolveIcon(betaSilo.Icon));
        Assert.NotEqual(alphaSilo.Icon, betaSilo.Icon);

        // Cross-team isolation preserved: Alice only in Alpha, Bob & deactivated Dave only in Beta, Carol in default, banned Eve in none
        Assert.Contains(_alice.Id, alphaSilo.MemberIds);
        Assert.DoesNotContain(_bob.Id, alphaSilo.MemberIds);
        Assert.DoesNotContain(bannedEve.Id, alphaSilo.MemberIds);

        Assert.Contains(_bob.Id, betaSilo.MemberIds);
        Assert.Contains(deactivatedDave.Id, betaSilo.MemberIds);
        Assert.DoesNotContain(_alice.Id, betaSilo.MemberIds);

        Assert.Contains(_carol.Id, defaultSilo.MemberIds);
        Assert.DoesNotContain(_alice.Id, defaultSilo.MemberIds);
        Assert.DoesNotContain(_bob.Id, defaultSilo.MemberIds);

        // Team & channel SiloIds mapped to their promoted team silos
        Assert.Equal(alphaSilo.Id, reloadedTeams.GetById(teamAlpha.Id)!.SiloId);
        Assert.Equal(betaSilo.Id, reloadedTeams.GetById(teamBeta.Id)!.SiloId);
        Assert.Equal(alphaSilo.Id, reloadedChannels.GetById(alphaChannel.Id)!.SiloId);
        Assert.Equal(betaSilo.Id, reloadedChannels.GetById(betaChannel.Id)!.SiloId);

        // UserPrivacyService enforces strict isolation between Alpha and Beta
        Assert.False(_privacy.CanDiscoverUser(_alice, _bob));
        Assert.False(_privacy.CanDiscoverUser(_bob, _alice));
        Assert.Single(_privacy.FilterDiscoverableTeams(_alice, _teams.GetAll()));
        Assert.Equal(teamAlpha.Id, _privacy.FilterDiscoverableTeams(_alice, _teams.GetAll())[0].Id);

        // Idempotent on second boot
        _siloService.EnsureDefaultSiloAndMigrate();
        Assert.Equal(3, _silos.GetAll().Count);
    }

    [Fact]
    public void EnsureDefaultSiloAndMigrate_OpenServer_IncludesNonBannedDeactivatedUsersAndExcludesBanned()
    {
        var deactivatedUser = new Employee
        {
            Id = "emp-open-inactive",
            FirstName = "Inactive",
            LastName = "Member",
            Email = "inactive@acme.test",
            IsActive = false,
            IsBanned = false
        };
        var bannedUser = new Employee
        {
            Id = "emp-open-banned",
            FirstName = "Banned",
            LastName = "Member",
            Email = "banned@acme.test",
            IsActive = true,
            IsBanned = true
        };
        _employees.Save(deactivatedUser);
        _employees.Save(bannedUser);

        _siloService.EnsureDefaultSiloAndMigrate();

        var defaultSilo = _silos.GetById(SiloConstants.DefaultSiloId)!;
        Assert.Contains(deactivatedUser.Id, defaultSilo.MemberIds);
        Assert.DoesNotContain(bannedUser.Id, defaultSilo.MemberIds);
    }
}
