using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class ArrivalCheckInServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;
    private readonly ArrivalCheckInRepository _checkIns;
    private readonly ChatChannelRepository _channels;
    private readonly ChatMessageRepository _messages;
    private readonly ChatReadStateRepository _readStates;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly ChatStateService _chatState;
    private readonly Mock<IWebPushService> _mockWebPush;
    private readonly NotificationRoutingService _notificationRouting;
    private readonly ChatAuthorizationService _chatAuth;
    private readonly ChatService _chatService;
    private readonly FakeTimeProvider _clock;
    private readonly ArrivalCheckInService _service;

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public FakeTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    public ArrivalCheckInServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_Arrival_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDataDir);

        var configDict = new Dictionary<string, string?>
        {
            { "DataPath", _testDataDir },
            { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
        };
        _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();
        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

        _companyProfile = new CompanyProfileRepository(_persistence, _config);
        _companyProfile.Save(new CompanyProfile
        {
            Branding = new Spokes_Server.Core.Configuration.BrandingConfig { CompanyName = "Acme Family" },
            ArrivalCheckIns = new Spokes_Server.Core.Configuration.ArrivalCheckInConfig { Enabled = true, DefaultExpiryHours = 6 }
        });

        _checkIns = new ArrivalCheckInRepository(_persistence, _config);
        _channels = new ChatChannelRepository(_persistence, _config);
        _messages = new ChatMessageRepository(_persistence, _config, _companyProfile);
        _readStates = new ChatReadStateRepository(_persistence, _config, _companyProfile);
        _employees = new EmployeeRepository(_persistence, _config);
        _teams = new TeamRepository(_persistence, _config);
        var albums = new AlbumRepository(_persistence, _config);
        var polls = new ChatPollRepository(_persistence, _config);

        _chatState = new ChatStateService();
        _mockWebPush = new Mock<IWebPushService>();
        _mockWebPush
            .Setup(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()))
            .Returns(Task.CompletedTask);

        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ArrivalCheckIns).Returns(_checkIns);
        commContext.Setup(c => c.ChatChannels).Returns(_channels);
        commContext.Setup(c => c.ChatMessages).Returns(_messages);
        commContext.Setup(c => c.ChatReadStates).Returns(_readStates);
        commContext.Setup(c => c.Albums).Returns(albums);
        commContext.Setup(c => c.ChatPolls).Returns(polls);

        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(_employees);
        hrContext.Setup(h => h.Teams).Returns(_teams);

        var coreContext = new Mock<CoreContext>();
        coreContext.Setup(c => c.CompanyProfile).Returns(_companyProfile);

        _chatAuth = new ChatAuthorizationService(commContext.Object, hrContext.Object);

        var notificationQueue = new NotificationQueueService(
            new Mock<ILogger<NotificationQueueService>>().Object,
            _persistence,
            _config,
            _companyProfile);

        _notificationRouting = new NotificationRoutingService(
            commContext.Object,
            hrContext.Object,
            coreContext.Object,
            _mockWebPush.Object,
            notificationQueue,
            new GlobalKeystoreService(),
            new Mock<ICryptoService>().Object,
            new EphemeralDataProtectionProvider(),
            _chatAuth,
            logger: new Mock<ILogger<NotificationRoutingService>>().Object);

        var mockModeration = new Mock<IContentModerationService>();
        mockModeration.Setup(m => m.EvaluateTextAsync(It.IsAny<string>()))
            .ReturnsAsync((false, string.Empty, TextModerationAction.Sanitize));
        mockModeration.Setup(m => m.EvaluateTextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, string.Empty, TextModerationAction.Sanitize));

        var serverConfigRepo = new ServerConfigRepository(_persistence, _config);
        var escrowService = new ServerEscrowService(_companyProfile, serverConfigRepo, new Mock<ICryptoService>().Object);
        var albumService = new AlbumService(commContext.Object, hrContext.Object, new Mock<ICryptoService>().Object, escrowService, _chatAuth);

        _chatService = new ChatService(
            commContext.Object,
            hrContext.Object,
            _chatState,
            _notificationRouting,
            new PresenceStateService(new VoiceStateService()),
            new Mock<IFileService>().Object,
            mockModeration.Object,
            albumService,
            new Mock<ILogger<ChatService>>().Object,
            chatAuth: _chatAuth);

        _clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 22, 0, 0, TimeSpan.Zero));
        _service = new ArrivalCheckInService(
            commContext.Object,
            hrContext.Object,
            coreContext.Object,
            _chatAuth,
            _chatService,
            _chatState,
            _notificationRouting,
            timeProvider: _clock);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
    }

    private (ChatChannel Channel, Employee Alex, Employee Mom, Employee Dad) SeedFamilyGroup(bool isEncrypted = false)
    {
        var alex = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            PushNotificationsEnabled = true,
            ChatNotificationsEnabled = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var mom = new Employee
        {
            Id = "emp-mom",
            FirstName = "Sophie",
            LastName = "Tremblay",
            IsActive = true,
            PushNotificationsEnabled = true,
            ChatNotificationsEnabled = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        var dad = new Employee
        {
            Id = "emp-dad",
            FirstName = "Marc",
            LastName = "Tremblay",
            IsActive = true,
            PushNotificationsEnabled = true,
            ChatNotificationsEnabled = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _employees.Save(alex);
        _employees.Save(mom);
        _employees.Save(dad);

        var channel = new ChatChannel
        {
            Id = "chan-family",
            Name = "Family",
            ChannelType = ChatChannelType.Group,
            ParticipantIds = [alex.Id, mom.Id, dad.Id],
            IsEncrypted = isEncrypted,
            EncryptedChannelKeys = isEncrypted
                ? new Dictionary<string, string>
                {
                    [alex.Id] = "wrapped-alex",
                    [mom.Id] = "wrapped-mom",
                    [dad.Id] = "wrapped-dad"
                }
                : new Dictionary<string, string>()
        };
        _channels.Save(channel);

        return (channel, alex, mom, dad);
    }

    [Fact]
    public async Task CreateCheckIn_IsSilentOnStart_PersistsToDisk_AndBroadcastsMessage()
    {
        var (channel, alex, _, _) = SeedFamilyGroup();
        ChatMessage? receivedMessage = null;
        _chatState.MessageReceived += msg => receivedMessage = msg;

        var result = await _service.CreateCheckInAsync(
            channel.Id,
            alex.Id,
            "Home",
            note: "Driving back now",
            expiryMinutes: 180,
            senderDeviceId: "dev-phone-1",
            isAutomaticMonitoringArmed: true);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.Equal(ArrivalCheckInStatus.OnTheWay, result.Value!.Status);
        Assert.Equal("Home", result.Value.PlaceLabel);
        Assert.Equal("Driving back now", result.Value.Note);
        Assert.True(result.Value.IsAutomaticMonitoringArmed);
        Assert.NotNull(receivedMessage);
        Assert.Equal(result.Value.Id, receivedMessage!.ArrivalCheckInId);
        Assert.Equal(ChatMessageType.ArrivalCheckIn, receivedMessage.MessageType);
        Assert.Equal(receivedMessage.Id, result.Value.MessageId);

        // Silent on start: zero push notifications sent when arming
        _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);

        // Verify disk persistence survives a full repository reload
        await _persistence.FlushAllAsync();
        var reloadedRepo = new ArrivalCheckInRepository(_persistence, _config);
        reloadedRepo.LoadFromDisk();
        var reloaded = reloadedRepo.GetById(result.Value.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("Home", reloaded!.PlaceLabel);
        Assert.Equal(receivedMessage.Id, reloaded.MessageId);
        Assert.Equal(ArrivalCheckInStatus.OnTheWay, reloaded.Status);
    }

    [Fact]
    public async Task MarkArrived_NotifiesAllChannelParticipantsExceptSender_AndIsIdempotent()
    {
        var (channel, alex, mom, dad) = SeedFamilyGroup();
        var sentPushes = new List<PushNotificationRequest>();
        _mockWebPush
            .Setup(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()))
            .Callback<PushNotificationRequest>(req => sentPushes.Add(req))
            .Returns(Task.CompletedTask);

        var created = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Home");
        Assert.True(created.IsSuccess);

        _clock.Advance(TimeSpan.FromMinutes(25));
        ArrivalCheckIn? broadcastUpdate = null;
        _chatState.ArrivalCheckInUpdated += updated => broadcastUpdate = updated;

        var firstArrival = await _service.MarkArrivedAsync(created.Value!.Id, alex.Id, ArrivalTriggerMethod.AutoWifi);
        Assert.True(firstArrival.IsSuccess);
        Assert.False(firstArrival.Value!.AlreadyFinalized);
        Assert.Equal(ArrivalCheckInStatus.Arrived, firstArrival.Value.CheckIn.Status);
        Assert.Equal(ArrivalTriggerMethod.AutoWifi, firstArrival.Value.CheckIn.ArrivalMethod);
        Assert.Null(firstArrival.Value.BuriedReplyMessage); // Card is latest message -> no extra reply
        Assert.NotNull(broadcastUpdate);
        Assert.Equal(ArrivalCheckInStatus.Arrived, broadcastUpdate!.Status);

        // Both Mom and Dad get notified, Alex does not
        Assert.Equal(2, sentPushes.Count);
        Assert.Contains(sentPushes, p => p.UserId == mom.Id && p.Title.Contains("Alex") && p.Title.Contains("Home"));
        Assert.Contains(sentPushes, p => p.UserId == dad.Id && p.Title.Contains("Alex") && p.Title.Contains("Home"));
        Assert.DoesNotContain(sentPushes, p => p.UserId == alex.Id);

        // Duplicate arrival trigger (e.g. geofence fires 2s after Wi-Fi) -> idempotent, zero duplicate pushes
        var duplicateArrival = await _service.MarkArrivedAsync(created.Value.Id, alex.Id, ArrivalTriggerMethod.AutoGeofence);
        Assert.True(duplicateArrival.IsSuccess);
        Assert.True(duplicateArrival.Value!.AlreadyFinalized);
        Assert.Equal(ArrivalTriggerMethod.AutoWifi, duplicateArrival.Value.CheckIn.ArrivalMethod);
        Assert.Equal(2, sentPushes.Count);
    }

    [Fact]
    public async Task MarkArrived_WhenNewerMessagesBuriedCard_PostsCompactReplyAtBottom()
    {
        var (channel, alex, mom, _) = SeedFamilyGroup();
        var created = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Mom's House");
        Assert.True(created.IsSuccess);

        // Simulate conversation continuing after the card was posted
        var followUp = await _chatService.SendMessageAsync(mom.Id, channel.Id, "Drive safe!");
        Assert.True(followUp.IsSuccess);

        var arrival = await _service.MarkArrivedAsync(created.Value!.Id, alex.Id, ArrivalTriggerMethod.AutoGeofence);
        Assert.True(arrival.IsSuccess);
        Assert.NotNull(arrival.Value!.BuriedReplyMessage);
        Assert.Equal(ChatMessageType.ArrivalConfirmation, arrival.Value.BuriedReplyMessage!.MessageType);
        Assert.Equal(created.Value.Id, arrival.Value.BuriedReplyMessage.ArrivalCheckInId);
        Assert.Equal(created.Value.MessageId, arrival.Value.BuriedReplyMessage.ReplyToId);
        Assert.Equal(arrival.Value.BuriedReplyMessage.Id, arrival.Value.CheckIn.ArrivalReplyMessageId);
    }

    [Fact]
    public async Task EncryptedChannel_SupportsCreationAndBuriedReplyWithoutVaultPrivateKey()
    {
        var (channel, alex, mom, _) = SeedFamilyGroup(isEncrypted: true);

        // Create check-in without privateKey on encrypted channel
        var created = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Home");
        Assert.True(created.IsSuccess);

        // Insert a newer message to bury the card (relative to the card message's wall-clock SentAt)
        var cardMessage = _messages.GetByIdOrLoad(channel.Id, created.Value!.MessageId);
        var newerSentAt = (cardMessage?.SentAt ?? DateTime.UtcNow).AddMinutes(5);
        _messages.Save(new ChatMessage
        {
            Id = "msg-newer-enc",
            ChannelId = channel.Id,
            SenderId = mom.Id,
            Content = "ciphertext-payload",
            IsEncrypted = true,
            SentAt = newerSentAt
        });

        // Locked phone reports arrival without vault key -> succeeds & posts structured confirmation reply
        var arrival = await _service.MarkArrivedAsync(created.Value!.Id, alex.Id, ArrivalTriggerMethod.AutoWifi);
        Assert.True(arrival.IsSuccess);
        Assert.Equal(ArrivalCheckInStatus.Arrived, arrival.Value!.CheckIn.Status);
        Assert.NotNull(arrival.Value.BuriedReplyMessage);
        Assert.False(arrival.Value.BuriedReplyMessage!.IsEncrypted);
        Assert.Equal(string.Empty, arrival.Value.BuriedReplyMessage.Content);
        Assert.Equal(ChatMessageType.ArrivalConfirmation, arrival.Value.BuriedReplyMessage.MessageType);
    }

    [Fact]
    public async Task FeatureKillSwitch_BlocksCreationWhenDisabled()
    {
        var (channel, alex, _, _) = SeedFamilyGroup();
        var profile = _companyProfile.Get();
        profile.ArrivalCheckIns.Enabled = false;
        _companyProfile.Save(profile);

        var result = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Home");
        Assert.False(result.IsSuccess);
        Assert.Equal("FEATURE_DISABLED", result.Code);
    }

    [Fact]
    public async Task Authorization_BlocksNonMemberCreation_AndNonSenderConfirmationOrCancel()
    {
        var (channel, alex, mom, _) = SeedFamilyGroup();
        var outsider = new Employee { Id = "emp-outsider", FirstName = "Sam", LastName = "Guest", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(outsider);

        var outsiderCreate = await _service.CreateCheckInAsync(channel.Id, outsider.Id, "Home");
        Assert.False(outsiderCreate.IsSuccess);
        Assert.Equal("FORBIDDEN", outsiderCreate.Code);

        var created = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Home");
        Assert.True(created.IsSuccess);

        var momConfirm = await _service.MarkArrivedAsync(created.Value!.Id, mom.Id, ArrivalTriggerMethod.Manual);
        Assert.False(momConfirm.IsSuccess);
        Assert.Equal("FORBIDDEN", momConfirm.Code);

        var momCancel = await _service.CancelCheckInAsync(created.Value.Id, mom.Id);
        Assert.False(momCancel.IsSuccess);
        Assert.Equal("FORBIDDEN", momCancel.Code);
    }

    [Fact]
    public async Task CancelAndExpiration_PreventLateArrivalNotifications()
    {
        var (channel, alex, _, _) = SeedFamilyGroup();

        // 1. Cancel flow
        var cancelledTrip = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Home");
        Assert.True(cancelledTrip.IsSuccess);

        var cancelResult = await _service.CancelCheckInAsync(cancelledTrip.Value!.Id, alex.Id);
        Assert.True(cancelResult.IsSuccess);
        Assert.Equal(ArrivalCheckInStatus.Cancelled, cancelResult.Value!.CheckIn.Status);

        var lateArrivalAfterCancel = await _service.MarkArrivedAsync(cancelledTrip.Value.Id, alex.Id, ArrivalTriggerMethod.AutoWifi);
        Assert.True(lateArrivalAfterCancel.IsSuccess);
        Assert.True(lateArrivalAfterCancel.Value!.AlreadyFinalized);
        Assert.Equal(ArrivalCheckInStatus.Cancelled, lateArrivalAfterCancel.Value.CheckIn.Status);

        // 2. Expiration flow
        var expiringTrip = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Cabin", expiryMinutes: 60);
        Assert.True(expiringTrip.IsSuccess);

        _clock.Advance(TimeSpan.FromMinutes(65));
        int expiredCount = await _service.ExpireStaleCheckInsAsync();
        Assert.Equal(1, expiredCount);

        var lateArrivalAfterExpire = await _service.MarkArrivedAsync(expiringTrip.Value!.Id, alex.Id, ArrivalTriggerMethod.AutoGeofence);
        Assert.True(lateArrivalAfterExpire.IsSuccess);
        Assert.True(lateArrivalAfterExpire.Value!.AlreadyFinalized);
        Assert.Equal(ArrivalCheckInStatus.Expired, lateArrivalAfterExpire.Value.CheckIn.Status);

        // Zero push notifications should have been dispatched for either cancelled or expired trips
        _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);
    }

    [Fact]
    public async Task MutedChannelAndBlockedSender_RespectRecipientNotificationFilters()
    {
        var (channel, alex, mom, dad) = SeedFamilyGroup();
        // Mom mutes the channel; Dad blocks Alex
        _readStates.SetNotificationLevel(mom.Id, channel.Id, ChatNotificationLevel.None);
        dad.BlockedUserIds.Add(alex.Id);
        _employees.Save(dad);

        var created = await _service.CreateCheckInAsync(channel.Id, alex.Id, "Home");
        Assert.True(created.IsSuccess);

        var arrival = await _service.MarkArrivedAsync(created.Value!.Id, alex.Id, ArrivalTriggerMethod.AutoWifi);
        Assert.True(arrival.IsSuccess);
        _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);
    }
}
