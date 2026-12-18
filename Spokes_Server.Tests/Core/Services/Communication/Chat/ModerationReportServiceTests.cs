using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class ModerationReportServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly DiskPersistenceService _persistence;
    private readonly ReportedMessageRepository _reportedMessages;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly Mock<IChatService> _mockChatService;
    private readonly Mock<INotificationRoutingService> _mockNotificationRouting;
    private readonly ChatStateService _chatState;
    private readonly FakeTimeProvider _clock;
    private readonly ModerationReportService _service;

    public ModerationReportServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_ModReports_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDataDir);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } })
            .Build();
        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

        _reportedMessages = new ReportedMessageRepository(_persistence, config);
        _channels = new ChatChannelRepository(_persistence, config);
        _channels.Save(new ChatChannel { Id = "chan-general", Name = "General", ChannelType = ChatChannelType.General });
        _employees = new EmployeeRepository(_persistence, config);
        _chatAuth = new ChatAuthorizationService(
            new CommunicationContext(_channels, null!, null!, null!, _reportedMessages, null!, null!, null!, null!, null!),
            new HrContext(_employees, new TeamRepository(_persistence, config), null!));
        _mockChatService = new Mock<IChatService>();
        _mockNotificationRouting = new Mock<INotificationRoutingService>();
        _chatState = new ChatStateService();
        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));

        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ReportedMessages).Returns(_reportedMessages);
        commContext.Setup(c => c.ChatChannels).Returns(_channels);

        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(_employees);

        _service = new ModerationReportService(
            commContext.Object,
            hrContext.Object,
            _mockChatService.Object,
            _chatState,
            _mockNotificationRouting.Object,
            _clock,
            chatAuth: _chatAuth);
    }

    public void Dispose()
    {
        _persistence.FlushAll();
        _persistence.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
    }

    private (Employee Moderator, Employee Reporter, Employee Offender) SeedUsers()
    {
        var moderator = new Employee
        {
            Id = "emp-mod",
            FirstName = "Morgan",
            LastName = "Mod",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Moderator, AppPermissions.Chat.Use]
        };
        var reporter = new Employee
        {
            Id = "emp-alice",
            FirstName = "Alice",
            LastName = "Reporter",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var offender = new Employee
        {
            Id = "emp-victor",
            FirstName = "Victor",
            LastName = "Offender",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };

        _employees.Save(moderator);
        _employees.Save(reporter);
        _employees.Save(offender);

        return (moderator, reporter, offender);
    }

    [Fact]
    public async Task SubmitReportAsync_PersistsOpenReport_RoutesNotification_AndFiresAlert()
    {
        var (_, reporter, offender) = SeedUsers();
        ReportedMessage? alertedReport = null;
        _chatState.ModerationAlertReceived += r => alertedReport = r;

        var draft = new ReportedMessage
        {
            MessageId = "msg-100",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Spam or Scams",
            SnapshotContent = "Buy free crypto!"
        };

        var result = await _service.SubmitReportAsync(draft, reporter.Id);
        _persistence.FlushAll();

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.Equal(reporter.Id, result.Value!.ReporterId);
        Assert.Equal(ReportedMessageStatus.Open, result.Value.Status);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, result.Value.ReportedAt);
        Assert.Same(result.Value, alertedReport);

        _mockNotificationRouting.Verify(n => n.RouteModerationNotificationAsync(result.Value), Times.Once);

        var persistedPath = Path.Combine(_testDataDir, "Communication", "ReportedMessages", $"{result.Value.Id}.json");
        Assert.True(File.Exists(persistedPath));
    }

    [Fact]
    public async Task SubmitReportAsync_SuspendedOrBannedReporter_IsRejected()
    {
        var (_, reporter, offender) = SeedUsers();
        reporter.IsSuspended = true;
        _employees.Save(reporter);

        var result = await _service.SubmitReportAsync(new ReportedMessage { MessageId = "m1", ReportedUserId = offender.Id }, reporter.Id);

        Assert.False(result.IsSuccess);
        Assert.Equal("ACCESS_DENIED", result.Code);
        Assert.Empty(_reportedMessages.GetAll());
    }

    [Fact]
    public async Task DismissAndResolve_MovesReportsFromOpenToHistory_RestoringZeroOpenQueue()
    {
        var (moderator, reporter, offender) = SeedUsers();
        _mockChatService
            .Setup(c => c.AdminDeleteMessageAsync("msg-2", moderator.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpokesResult.Success());

        var r1 = (await _service.SubmitReportAsync(new ReportedMessage
        {
            Id = "rep-1",
            MessageId = "msg-1",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Spam or Scams",
            SnapshotContent = "Spam link"
        }, reporter.Id)).Value!;

        _clock.Advance(TimeSpan.FromMinutes(1));

        var r2 = (await _service.SubmitReportAsync(new ReportedMessage
        {
            Id = "rep-2",
            MessageId = "msg-2",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Harassment or Bullying",
            SnapshotContent = "Rude text",
            Attachments = [new ChatAttachment { Id = "att-1", FileName = "bad.jpg", FilePath = "/media/bad.jpg" }]
        }, reporter.Id)).Value!;

        Assert.Equal(2, _service.GetCounts(moderator.Id).Open);
        Assert.Equal(0, _service.GetCounts(moderator.Id).History);
        Assert.Equal(2, _service.GetReportItems(ModerationQueueTab.Open, viewerEmployeeId: moderator.Id).Count);

        _clock.Advance(TimeSpan.FromMinutes(5));
        var dismissResult = _service.DismissReport(r1.Id, moderator.Id);
        Assert.True(dismissResult.IsSuccess);

        _clock.Advance(TimeSpan.FromMinutes(2));
        var resolveResult = await _service.ResolveAndDeleteMessageAsync(r2.Id, moderator.Id);
        Assert.True(resolveResult.IsSuccess);
        Assert.Equal(1, resolveResult.Value);

        // Open queue is now completely empty -> Moderation Dashboard displays 'All Clear!'
        var counts = _service.GetCounts(moderator.Id);
        Assert.Equal(0, counts.Open);
        Assert.Equal(1, counts.Resolved);
        Assert.Equal(1, counts.Dismissed);
        Assert.Equal(2, counts.History);
        Assert.Empty(_service.GetReportItems(ModerationQueueTab.Open, viewerEmployeeId: moderator.Id));

        // History contains both items ordered by ResolvedAt descending (rep-2 first, then rep-1)
        var allHistory = _service.GetReportItems(ModerationQueueTab.History, "all", viewerEmployeeId: moderator.Id).Select(i => i.Report).ToList();
        Assert.Equal(2, allHistory.Count);
        Assert.Equal("rep-2", allHistory[0].Id);
        Assert.Equal(ReportedMessageStatus.Resolved, allHistory[0].Status);
        Assert.Equal(ReportedMessageResolution.DeletedMessage, allHistory[0].ResolutionAction);
        Assert.Equal(ReportedMessageResolution.DeletedContentPlaceholder, allHistory[0].SnapshotContent);
        Assert.Empty(allHistory[0].Attachments);
        Assert.NotNull(allHistory[0].ResolvedAt);

        Assert.Equal("rep-1", allHistory[1].Id);
        Assert.Equal(ReportedMessageStatus.Dismissed, allHistory[1].Status);
        Assert.Equal("Morgan Mod", allHistory[1].ResolvedBy);
        Assert.NotNull(allHistory[1].ResolvedAt);

        // Sub-status filtering inside History
        Assert.Single(_service.GetReportItems(ModerationQueueTab.History, ReportedMessageStatus.Resolved, viewerEmployeeId: moderator.Id));
        Assert.Single(_service.GetReportItems(ModerationQueueTab.History, ReportedMessageStatus.Dismissed, viewerEmployeeId: moderator.Id));
    }

    [Fact]
    public async Task GetReportItems_SearchMatchesReporter_ReportedUser_Reason_Snapshot_AndModerator()
    {
        var (moderator, reporter, offender) = SeedUsers();

        await _service.SubmitReportAsync(new ReportedMessage
        {
            Id = "rep-search",
            MessageId = "msg-search",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Harassment or Bullying",
            SnapshotContent = "UniquePayloadToken42"
        }, reporter.Id);

        // Match by reporter name ("Alice")
        Assert.Single(_service.GetReportItems(ModerationQueueTab.Open, searchQuery: "Alice", viewerEmployeeId: moderator.Id));
        // Match by reported user name ("Victor")
        Assert.Single(_service.GetReportItems(ModerationQueueTab.Open, searchQuery: "victor", viewerEmployeeId: moderator.Id));
        // Match by reason
        Assert.Single(_service.GetReportItems(ModerationQueueTab.Open, searchQuery: "Bullying", viewerEmployeeId: moderator.Id));
        // Match by snapshot content
        Assert.Single(_service.GetReportItems(ModerationQueueTab.Open, searchQuery: "UniquePayloadToken42", viewerEmployeeId: moderator.Id));
        // Non-matching query returns empty list
        Assert.Empty(_service.GetReportItems(ModerationQueueTab.Open, searchQuery: "NonExistentQuery999", viewerEmployeeId: moderator.Id));

        // Dismiss and search history by moderator name ("Morgan")
        _service.DismissReport("rep-search", moderator.Id);
        Assert.Single(_service.GetReportItems(ModerationQueueTab.History, searchQuery: "Morgan", viewerEmployeeId: moderator.Id));
    }

    [Fact]
    public async Task ResolveAndDeleteMessageAsync_CascadesAcrossDuplicateReportsForSameMessageId()
    {
        var (moderator, reporter, offender) = SeedUsers();
        var secondReporter = new Employee { Id = "emp-bob", FirstName = "Bob", LastName = "Second", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(secondReporter);

        _mockChatService
            .Setup(c => c.AdminDeleteMessageAsync("msg-shared", moderator.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpokesResult.Success());

        await _service.SubmitReportAsync(new ReportedMessage
        {
            Id = "rep-dup-1",
            MessageId = "msg-shared",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Hate Speech",
            SnapshotContent = "Offending content",
            Attachments = [new ChatAttachment { Id = "a1", FilePath = "/media/1.png" }]
        }, reporter.Id);

        await _service.SubmitReportAsync(new ReportedMessage
        {
            Id = "rep-dup-2",
            MessageId = "msg-shared",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Harassment or Bullying",
            SnapshotContent = "Offending content",
            Attachments = [new ChatAttachment { Id = "a1", FilePath = "/media/1.png" }]
        }, secondReporter.Id);

        var result = await _service.ResolveAndDeleteMessageAsync("rep-dup-1", moderator.Id);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value);
        Assert.Equal(0, _service.GetCounts(moderator.Id).Open);
        Assert.Equal(2, _service.GetCounts(moderator.Id).Resolved);

        var dup2 = _reportedMessages.GetById("rep-dup-2")!;
        Assert.Equal(ReportedMessageStatus.Resolved, dup2.Status);
        Assert.Equal(ReportedMessageResolution.DeletedContentPlaceholder, dup2.SnapshotContent);
        Assert.Empty(dup2.Attachments);
    }

    [Fact]
    public async Task ResolveAndDeleteMessageAsync_WhenAuthorAlreadyDeletedMessage_StillResolvesReportGracefully()
    {
        var (moderator, reporter, offender) = SeedUsers();

        _mockChatService
            .Setup(c => c.AdminDeleteMessageAsync("msg-already-gone", moderator.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpokesResult.Failure("Message 'msg-already-gone' not found.", "NOT_FOUND"));

        await _service.SubmitReportAsync(new ReportedMessage
        {
            Id = "rep-gone",
            MessageId = "msg-already-gone",
            ChannelId = "chan-general",
            ReportedUserId = offender.Id,
            Reason = "Inappropriate Content",
            SnapshotContent = "Deleted by user before mod arrived"
        }, reporter.Id);

        var result = await _service.ResolveAndDeleteMessageAsync("rep-gone", moderator.Id);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, _service.GetCounts(moderator.Id).Open);
        var updated = _reportedMessages.GetById("rep-gone")!;
        Assert.Equal(ReportedMessageStatus.Resolved, updated.Status);
        Assert.Equal(ReportedMessageResolution.DeletedContentPlaceholder, updated.SnapshotContent);
    }

    [Fact]
    public async Task DeleteHistoryReport_And_ClearHistory_RemoveResolvedItemsWhilePreservingOpenReports()
    {
        var (moderator, reporter, offender) = SeedUsers();

        await _service.SubmitReportAsync(new ReportedMessage { Id = "rep-open", MessageId = "m1", ChannelId = "chan-general", ReportedUserId = offender.Id, Reason = "Spam" }, reporter.Id);
        await _service.SubmitReportAsync(new ReportedMessage { Id = "rep-hist-1", MessageId = "m2", ChannelId = "chan-general", ReportedUserId = offender.Id, Reason = "Spam" }, reporter.Id);
        await _service.SubmitReportAsync(new ReportedMessage { Id = "rep-hist-2", MessageId = "m3", ChannelId = "chan-general", ReportedUserId = offender.Id, Reason = "Spam" }, reporter.Id);

        _service.DismissReport("rep-hist-1", moderator.Id);
        _service.DismissReport("rep-hist-2", moderator.Id);

        // Open reports cannot be deleted via DeleteHistoryReportAsync
        var rejectOpenDelete = await _service.DeleteHistoryReportAsync("rep-open", moderator.Id);
        Assert.False(rejectOpenDelete.IsSuccess);
        Assert.Equal("INVALID_STATE", rejectOpenDelete.Code);

        // Single history item removal works
        var singleDelete = await _service.DeleteHistoryReportAsync("rep-hist-1", moderator.Id);
        Assert.True(singleDelete.IsSuccess);
        Assert.Null(_reportedMessages.GetById("rep-hist-1"));

        // ClearHistoryAsync deletes remaining history items while leaving rep-open untouched
        var clearResult = await _service.ClearHistoryAsync(moderator.Id);
        _persistence.FlushAll();

        Assert.True(clearResult.IsSuccess);
        Assert.Equal(1, clearResult.Value);
        Assert.Null(_reportedMessages.GetById("rep-hist-2"));
        Assert.NotNull(_reportedMessages.GetById("rep-open"));
        Assert.Equal(1, _service.GetCounts(moderator.Id).Open);
        Assert.Equal(0, _service.GetCounts(moderator.Id).History);
    }

    [Fact]
    public async Task NonModerator_CannotDismiss_Resolve_OrClearReports()
    {
        var (_, reporter, offender) = SeedUsers();
        await _service.SubmitReportAsync(new ReportedMessage { Id = "rep-sec", MessageId = "m-sec", ChannelId = "chan-general", ReportedUserId = offender.Id }, reporter.Id);

        Assert.False(_service.DismissReport("rep-sec", reporter.Id).IsSuccess);
        Assert.False((await _service.ResolveAndDeleteMessageAsync("rep-sec", reporter.Id)).IsSuccess);
        Assert.False((await _service.ClearHistoryAsync(reporter.Id)).IsSuccess);
    }

    [Fact]
    public async Task SiloManager_DirectDelete_CreatesResolvedAuditReport_ShowsSenderOnlyTombstone_Reinstates_AndScrubsOnHistoryRemoval()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } })
            .Build();
        var companyProfileRepo = new Spokes_Server.Core.Data.Repositories.Core.CompanyProfileRepository(_persistence, config);
        var silos = new Spokes_Server.Core.Data.Repositories.Core.SiloRepository(_persistence, config);
        var messages = new ChatMessageRepository(_persistence, config, companyProfileRepo);
        var teams = new TeamRepository(_persistence, config);

        var silo = new Spokes_Server.Core.Models.Core.Silo
        {
            Id = "silo-community",
            Name = "Community",
            MemberIds = ["emp-silo-mgr", "emp-peer-mgr", "emp-member-a", "emp-member-b", "emp-admin"],
            ManagerIds = ["emp-silo-mgr", "emp-peer-mgr"]
        };
        silos.Save(silo);

        var otherSilo = new Spokes_Server.Core.Models.Core.Silo
        {
            Id = "silo-other",
            Name = "Other",
            MemberIds = ["emp-member-b"],
            ManagerIds = []
        };
        silos.Save(otherSilo);

        var siloChannel = new ChatChannel { Id = "chan-silo", Name = "Lounge", ChannelType = ChatChannelType.General, SiloId = silo.Id };
        var otherChannel = new ChatChannel { Id = "chan-other", Name = "Other", ChannelType = ChatChannelType.General, SiloId = otherSilo.Id };
        _channels.Save(siloChannel);
        _channels.Save(otherChannel);

        var siloMgr = new Employee { Id = "emp-silo-mgr", FirstName = "Sam", LastName = "Manager", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var peerMgr = new Employee { Id = "emp-peer-mgr", FirstName = "Pat", LastName = "Peer", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var memberA = new Employee { Id = "emp-member-a", FirstName = "Alex", LastName = "Author", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var memberB = new Employee { Id = "emp-member-b", FirstName = "Blake", LastName = "Viewer", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var admin = new Employee { Id = "emp-admin", FirstName = "Ada", LastName = "Admin", IsActive = true, IsAdmin = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(siloMgr);
        _employees.Save(peerMgr);
        _employees.Save(memberA);
        _employees.Save(memberB);
        _employees.Save(admin);

        var commContext = new CommunicationContext(_channels, new ChatCategoryRepository(_persistence, config), messages, new ChatReadStateRepository(_persistence, config, companyProfileRepo), _reportedMessages, new AlbumRepository(_persistence, config), companyProfileRepo, null!, null!, null!);
        var hrContext = new HrContext(_employees, teams, null!);
        var chatAuth = new ChatAuthorizationService(commContext, hrContext, silos: silos);

        var mockFileService = new Mock<Spokes_Server.Core.Services.Storage.IFileService>();
        var mockMod = new Mock<Spokes_Server.Core.Services.Content.IContentModerationService>();
        mockMod.Setup(m => m.EvaluateTextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((false, string.Empty, Spokes_Server.Core.Configuration.TextModerationAction.Sanitize));
        var crypto = new Spokes_Server.Core.Services.Security.CryptoService();
        var serverConfigs = new Spokes_Server.Core.Data.Repositories.Core.ServerConfigRepository(_persistence, config);
        var escrow = new Spokes_Server.Core.Services.Security.ServerEscrowService(companyProfileRepo, serverConfigs, crypto, configuration: config);
        var albumSvc = new AlbumService(commContext, hrContext, crypto, escrow, chatAuth, Microsoft.Extensions.Logging.Abstractions.NullLogger<AlbumService>.Instance, fileService: mockFileService.Object);
        var presenceState = new Spokes_Server.Core.Services.Communication.Presence.PresenceStateService(new Spokes_Server.Core.Services.Communication.Voice.VoiceStateService());

        var chatService = new ChatService(
            commContext,
            hrContext,
            _chatState,
            _mockNotificationRouting.Object,
            presenceState,
            mockFileService.Object,
            mockMod.Object,
            albumSvc,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ChatService>.Instance,
            chatAuth: chatAuth,
            crypto: crypto,
            silos: silos);

        var modService = new ModerationReportService(
            commContext,
            hrContext,
            chatService,
            _chatState,
            _mockNotificationRouting.Object,
            _clock,
            chatAuth: chatAuth,
            silos: silos);

        var msg1 = new ChatMessage
        {
            Id = "msg-silo-1",
            ChannelId = siloChannel.Id,
            ChannelType = ChatChannelType.General,
            SenderId = memberA.Id,
            Content = "Oops wrong message",
            Attachments = [new ChatAttachment { Id = "att-1", FileName = "pic.png", FilePath = "/spokesapi/files/chat/chan-silo/pic.png", ContentType = "image/png" }]
        };
        var msgPeer = new ChatMessage { Id = "msg-peer", ChannelId = siloChannel.Id, ChannelType = ChatChannelType.General, SenderId = peerMgr.Id, Content = "Peer manager message" };
        var msgAdmin = new ChatMessage { Id = "msg-admin", ChannelId = siloChannel.Id, ChannelType = ChatChannelType.General, SenderId = admin.Id, Content = "Admin message" };
        var msgOther = new ChatMessage { Id = "msg-other", ChannelId = otherChannel.Id, ChannelType = ChatChannelType.General, SenderId = memberB.Id, Content = "Other silo message" };
        messages.Save(msg1);
        messages.Save(msgPeer);
        messages.Save(msgAdmin);
        messages.Save(msgOther);

        // Authorization hierarchy: Silo Manager can delete regular member's message, NOT peer manager, admin, or unmanaged silo
        Assert.True(chatAuth.CanUserDeleteMessage(msg1, siloChannel, siloMgr));
        Assert.False(chatAuth.CanUserDeleteMessage(msgPeer, siloChannel, siloMgr));
        Assert.False(chatAuth.CanUserDeleteMessage(msgAdmin, siloChannel, siloMgr));
        Assert.False((await modService.DeleteMessageDirectlyAsync(msgPeer.Id, siloMgr.Id)).IsSuccess);
        Assert.False((await modService.DeleteMessageDirectlyAsync(msgAdmin.Id, siloMgr.Id)).IsSuccess);
        Assert.False((await modService.DeleteMessageDirectlyAsync(msgOther.Id, siloMgr.Id)).IsSuccess);

        // Direct moderation delete soft-hides message & auto-creates Resolved audit report
        ChatMessage? moderationDeletedEvent = null;
        _chatState.MessageModerationDeleted += m => moderationDeletedEvent = m;

        var directRes = await modService.DeleteMessageDirectlyAsync(msg1.Id, siloMgr.Id);
        Assert.True(directRes.IsSuccess);
        Assert.NotNull(moderationDeletedEvent);
        Assert.Equal(ModerationActorRole.SiloManager, moderationDeletedEvent!.ModeratedDeletedByRole);

        // Other viewers do NOT see deleted message; original sender sees the moderation-deleted tombstone
        var viewerMessages = await messages.GetByChannelAsync(siloChannel.Id, 50, viewerUserId: memberB.Id);
        Assert.DoesNotContain(viewerMessages, m => m.Id == msg1.Id);
        var senderMessages = await messages.GetByChannelAsync(siloChannel.Id, 50, viewerUserId: memberA.Id);
        var tombstone = Assert.Single(senderMessages, m => m.Id == msg1.Id);
        Assert.True(tombstone.IsDeleted);
        Assert.True(tombstone.IsModerationDeleted);
        Assert.Empty(messages.Search(siloChannel.Id, "wrong"));

        // Audit report appears in History with preserved snapshot, attachment, and CanReinstateMessage = true
        var historyItems = modService.GetReportItems(ModerationQueueTab.History, viewerEmployeeId: siloMgr.Id, siloIdFilter: silo.Id);
        var auditItem = Assert.Single(historyItems);
        Assert.True(auditItem.Report.IsDirectModerationAction);
        Assert.Equal(ReportedMessageStatus.Resolved, auditItem.Report.Status);
        Assert.Equal(ReportedMessageResolution.DeletedMessage, auditItem.Report.ResolutionAction);
        Assert.Equal("Oops wrong message", auditItem.LocalizedSnapshotContent);
        Assert.Single(auditItem.Report.Attachments);
        Assert.True(auditItem.CanReinstateMessage);
        mockFileService.Verify(f => f.DeleteAsync(It.IsAny<string>()), Times.Never);

        // Reinstate restores message content + attachments live for all viewers
        ChatMessage? reinstatedEvent = null;
        _chatState.MessageReinstated += m => reinstatedEvent = m;
        var reinstateRes = await modService.ReinstateDeletedMessageAsync(auditItem.Report.Id, siloMgr.Id);
        Assert.True(reinstateRes.IsSuccess);
        Assert.NotNull(reinstatedEvent);
        Assert.False(reinstatedEvent!.IsDeleted);
        Assert.False(reinstatedEvent.IsModerationDeleted);

        var viewerAfterReinstate = await messages.GetByChannelAsync(siloChannel.Id, 50, viewerUserId: memberB.Id);
        var restored = Assert.Single(viewerAfterReinstate, m => m.Id == msg1.Id);
        Assert.Equal("Oops wrong message", restored.Content);
        Assert.Single(restored.Attachments);

        var updatedHistory = Assert.Single(modService.GetReportItems(ModerationQueueTab.History, viewerEmployeeId: siloMgr.Id, siloIdFilter: silo.Id));
        Assert.Equal(ReportedMessageResolution.ReinstatedMessage, updatedHistory.Report.ResolutionAction);
        Assert.False(updatedHistory.CanReinstateMessage);

        // User-submitted report -> Silo Manager can now Act (Dismiss and Resolve & Delete)
        var msg2 = new ChatMessage
        {
            Id = "msg-silo-2",
            ChannelId = siloChannel.Id,
            ChannelType = ChatChannelType.General,
            SenderId = memberA.Id,
            Content = "Bad message with file",
            Attachments = [new ChatAttachment { Id = "att-2", FileName = "bad.png", FilePath = "/spokesapi/files/chat/chan-silo/bad.png", ContentType = "image/png" }]
        };
        messages.Save(msg2);
        var submitted = await modService.SubmitReportAsync(new ReportedMessage { Id = "rep-silo-open", MessageId = msg2.Id, Reason = "Spam or Scams" }, memberB.Id);
        Assert.True(submitted.IsSuccess);
        var openItem = Assert.Single(modService.GetReportItems(ModerationQueueTab.Open, viewerEmployeeId: siloMgr.Id, siloIdFilter: silo.Id));
        Assert.True(openItem.CanAct);

        var resolved = await modService.ResolveAndDeleteMessageAsync(openItem.Report.Id, siloMgr.Id);
        Assert.True(resolved.IsSuccess);
        // Deleting the History report permanently scrubs the quarantined message and its attachment file
        var removeHistory = await modService.DeleteHistoryReportAsync(openItem.Report.Id, siloMgr.Id);
        Assert.True(removeHistory.IsSuccess);
        var scrubbedMsg = messages.GetById(msg2.Id)!;
        Assert.True(scrubbedMsg.IsDeleted);
        Assert.False(scrubbedMsg.IsModerationDeleted);
        Assert.Equal(string.Empty, scrubbedMsg.Content);
        mockFileService.Verify(f => f.DeleteAsync("/spokesapi/files/chat/chan-silo/bad.png"), Times.Once);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public FakeTimeProvider(DateTimeOffset initial) => _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
