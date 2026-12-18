using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.Core.Services.Communication.Notifications.Routing;

public class NotificationRoutingServiceTests : IDisposable
{
        private readonly string _testDataDir;
        private readonly IConfiguration _config;
        private readonly DiskPersistenceService _persistence;

        private readonly EmployeeRepository _employees;
        private readonly ChatReadStateRepository _readStates;
        private readonly TeamRepository _teams;
        private readonly Mock<IWebPushService> _mockWebPush;
        private readonly Mock<IPushDecisionService> _mockPushDecision;
        private readonly NotificationQueueService _queue;
        private readonly GlobalKeystoreService _keystore;
        private readonly Mock<ICryptoService> _mockCrypto;
        private readonly Mock<IDataProtectionProvider> _mockDataProtection;
        private readonly Mock<IDataProtector> _mockDataProtector;
        private readonly ChatChannelRepository _chatChannels;
        private readonly ChatMessageRepository _chatMessages;
        private readonly CompanyProfileRepository _companyProfile;
        private readonly Mock<ILogger<NotificationRoutingService>> _mockLogger;
        private readonly Mock<IInAppNotificationDispatcher> _mockInAppDispatcher;

        private readonly NotificationRoutingService _service;

        public NotificationRoutingServiceTests()
        {
            _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_NotifRouting_" + Guid.NewGuid().ToString());
            Directory.CreateDirectory(_testDataDir);

            var configDict = new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } };
            _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();

            _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

            _companyProfile = new CompanyProfileRepository(_persistence, _config);
            _companyProfile.Save(new CompanyProfile { Edition = "Family" });
            _employees = new EmployeeRepository(_persistence, _config);
            _readStates = new ChatReadStateRepository(_persistence, _config, _companyProfile);
            _teams = new TeamRepository(_persistence, _config);
            
            _mockWebPush = new Mock<IWebPushService>();
            _mockPushDecision = new Mock<IPushDecisionService>();
            _queue = new NotificationQueueService(new Mock<ILogger<NotificationQueueService>>().Object, _persistence, _config, _companyProfile);
            _keystore = new GlobalKeystoreService();
            _mockCrypto = new Mock<ICryptoService>();
            
            _mockDataProtector = new Mock<IDataProtector>();
            _mockDataProtector.Setup(p => p.Protect(It.IsAny<byte[]>())).Returns((byte[] b) => b);
            _mockDataProtection = new Mock<IDataProtectionProvider>();
            _mockDataProtection.Setup(d => d.CreateProtector(It.IsAny<string>())).Returns(_mockDataProtector.Object);

            _chatChannels = new ChatChannelRepository(_persistence, _config);
            _chatMessages = new ChatMessageRepository(_persistence, _config, _companyProfile);
            
            _mockLogger = new Mock<ILogger<NotificationRoutingService>>();

            var mockChatAccess = new Mock<IChatChannelAccessService>();
            mockChatAccess.Setup(c => c.GetChannelsForUser(It.IsAny<string>())).Returns((string userId) => _chatChannels.GetAll().ToList());
            mockChatAccess.Setup(c => c.GetUsersForChannel(It.IsAny<string>())).Returns((string channelId) => ["user-recipient", "user-1", "user-sender"]);

            var commContext = new Mock<CommunicationContext>();
            commContext.Setup(c => c.ChatChannels).Returns(_chatChannels);
            commContext.Setup(c => c.ChatMessages).Returns(_chatMessages);
            commContext.Setup(c => c.ChatReadStates).Returns(_readStates);

            var hrContext = new Mock<HrContext>();
            hrContext.Setup(h => h.Employees).Returns(_employees);
            hrContext.Setup(h => h.Teams).Returns(_teams);

            var coreContext = new Mock<CoreContext>();
            coreContext.Setup(c => c.CompanyProfile).Returns(_companyProfile);

            _mockInAppDispatcher = new Mock<IInAppNotificationDispatcher>();

            _service = new NotificationRoutingService(
                commContext.Object,
                hrContext.Object,
                coreContext.Object,
                _mockWebPush.Object,
                _queue,
                _keystore,
                _mockCrypto.Object,
                _mockDataProtection.Object,
                mockChatAccess.Object,
                logger: _mockLogger.Object,
                pushDecision: _mockPushDecision.Object,
                inAppDispatcher: _mockInAppDispatcher.Object);
        }

        public void Dispose()
        {
            _persistence.Dispose();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup error: {ex.Message}"); }
            }
        }

        [Fact]
        public void GetTotalBadgeCount_CalculatesCountsCorrectly()
        {
            var userId = "user-1";

            // Setup an unread chat channel
            var channel = new ChatChannel { Id = "chan-1", Name = "General", ChannelType = ChatChannelType.General };
            _chatChannels.Save(channel);

            // Add recipient employee
            var employee = new Employee { Id = userId, FirstName = "Test", LastName = "User", IsActive = true };
            _employees.Save(employee);

            // Set notification level to All
            _readStates.SetNotificationLevel(userId, "chan-1", "All");

            // Add unread message
            var msg = new ChatMessage { Id = "msg-1", ChannelId = "chan-1", SenderId = "user-2", Content = "Hi", SentAt = DateTime.UtcNow };
            _chatMessages.Save(msg);

            // Act
            var totalCount = _service.GetTotalBadgeCount(userId);

            // Assert
            Assert.Equal(1, totalCount);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_SendsDesktopNotification()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-1";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee { Id = recipientId, FirstName = "Bob", LastName = "Jones", IsActive = true, ChatNotificationsEnabled = true, PushNotificationsEnabled = true };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.General };
            _chatChannels.Save(channel);

            var message = new ChatMessage { Id = "msg-1", ChannelId = channelId, SenderId = senderId, Content = "Hello Desktop Only", SentAt = DateTime.UtcNow };
            
            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipientId)).Returns(PresenceTier.DesktopOnly);
            _readStates.SetNotificationLevel(recipientId, channelId, "All");

            // Act
            await _service.RouteChatNotificationAsync(message, channel, sender);

            // Assert
            Assert.NotNull(sender);
            Assert.NotNull(recipient);
            Assert.NotNull(channel);
            Assert.NotNull(message);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == recipientId &&
                r.Title == "Alice Smith" &&
                r.Body == "Hello Desktop Only" &&
                r.Url == $"/chat/{channelId}" &&
                r.Tier == PresenceTier.DesktopOnly &&
                r.Tag == $"chat-{channelId}" &&
                r.Category == "chat" &&
                r.ThreadId == channelId &&
                r.ChannelName == "General" &&
                r.IsGroupChat == true
            )), Times.Once);
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == recipientId &&
                n.Content == "Hello Desktop Only" &&
                !n.IsReaction
            )), Times.Once);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_WhenTierNone_DispatchesInAppNotification_AndSkipsPush()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-1";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee { Id = recipientId, FirstName = "Bob", LastName = "Jones", IsActive = true, ChatNotificationsEnabled = true, PushNotificationsEnabled = true };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.General };
            _chatChannels.Save(channel);

            var message = new ChatMessage { Id = "msg-1", ChannelId = channelId, SenderId = senderId, Content = "Hello Online Only", SentAt = DateTime.UtcNow };

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipientId)).Returns(PresenceTier.None);
            _readStates.SetNotificationLevel(recipientId, channelId, "All");

            // Act
            await _service.RouteChatNotificationAsync(message, channel, sender);

            // Assert
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == recipientId &&
                n.Title == "Alice Smith" &&
                n.Content == "Hello Online Only" &&
                n.ChannelId == channelId &&
                !n.IsReaction
            )), Times.Once);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_SkipsIfBlocked()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-1";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee 
            { 
                Id = recipientId, 
                FirstName = "Bob", 
                LastName = "Jones", 
                IsActive = true, 
                ChatNotificationsEnabled = true,
                BlockedUserIds = [senderId]
            };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.General };
            _chatChannels.Save(channel);

            var message = new ChatMessage { Id = "msg-1", ChannelId = channelId, SenderId = senderId, Content = "Hello blocked", SentAt = DateTime.UtcNow };

            // Act
            await _service.RouteChatNotificationAsync(message, channel, sender);

            // Assert
            Assert.NotNull(sender);
            Assert.NotNull(recipient);
            Assert.NotNull(channel);
            Assert.NotNull(message);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);
        }

        [Fact]
        public void GetBadgeBreakdown_ReturnsCorrectBreakdown_IncludingBadgeProviders()
        {
            var userId = "user-1";
            _employees.Save(new Employee { Id = userId, FirstName = "Test", LastName = "User", IsActive = true });

            var mockBadgeProvider = new Mock<INotificationBadgeProvider>();
            mockBadgeProvider.SetupGet(p => p.ModuleId).Returns("test-module");
            mockBadgeProvider
                .Setup(p => p.ContributeBadges(
                    It.Is<Employee>(e => e.Id == userId),
                    It.IsAny<bool>(),
                    It.IsAny<Dictionary<string, int>?>(),
                    It.IsAny<Dictionary<string, int>?>(),
                    It.IsAny<Dictionary<string, DateTime>?>()))
                .Returns((Employee _, bool includeDetails, Dictionary<string, int>? breakdown, Dictionary<string, int>? unreadByThread, Dictionary<string, DateTime>? _) =>
                {
                    if (includeDetails)
                    {
                        breakdown!["Module_Unseen"] = 1;
                        unreadByThread![$"module-{userId}"] = 1;
                    }
                    return 1;
                });

            var mockChatAccess = new Mock<IChatChannelAccessService>();
            mockChatAccess.Setup(c => c.GetChannelsForUser(userId)).Returns([]);

            var commContext = new Mock<CommunicationContext>();
            commContext.Setup(c => c.ChatChannels).Returns(_chatChannels);
            commContext.Setup(c => c.ChatMessages).Returns(_chatMessages);
            commContext.Setup(c => c.ChatReadStates).Returns(_readStates);
            var hrContext = new Mock<HrContext>();
            hrContext.Setup(h => h.Employees).Returns(_employees);
            hrContext.Setup(h => h.Teams).Returns(_teams);
            var coreContext = new Mock<CoreContext>();
            coreContext.Setup(c => c.CompanyProfile).Returns(_companyProfile);

            var svc = new NotificationRoutingService(
                commContext.Object,
                hrContext.Object,
                coreContext.Object,
                _mockWebPush.Object,
                _queue,
                _keystore,
                _mockCrypto.Object,
                _mockDataProtection.Object,
                mockChatAccess.Object,
                badgeProviders: [mockBadgeProvider.Object]);

            var syncResult = svc.GetBadgeBreakdown(userId);
            var syncTotal = svc.GetTotalBadgeCount(userId);

            Assert.IsType<BadgeBreakdownResult>(syncResult);
            Assert.Equal(1, syncResult.Count);
            Assert.Equal(1, syncTotal);
            Assert.True(syncResult.Breakdown.ContainsKey("Module_Unseen"));
        }

        [Fact]
        public async Task RouteReactionNotificationAsync_SendsPush()
        {
            var originalSender = new Employee { Id = "user-1", IsActive = true, PushNotificationsEnabled = true, ReactionNotificationsEnabled = true };
            var reactionSender = new Employee { Id = "user-2", IsActive = true, FirstName = "Alice" };
            _employees.Save(originalSender);
            _employees.Save(reactionSender);
            
            var channel = new ChatChannel { Id = "chan-1", ChannelType = ChatChannelType.Direct };
            _chatChannels.Save(channel);
            var msg = new ChatMessage { Id = "msg-1", ChannelId = channel.Id, SenderId = "user-1", Content = "test" };
            
            _mockPushDecision.Setup(p => p.DetermineNotificationTier("user-1")).Returns(PresenceTier.All);
            
            await _service.RouteReactionNotificationAsync(msg, channel, "👍", reactionSender);
            
            Assert.NotNull(originalSender);
            Assert.NotNull(reactionSender);
            Assert.NotNull(channel);
            Assert.NotNull(msg);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == "user-1" &&
                r.Title == "Alice reacted 👍 to:" &&
                r.Body == "test" &&
                r.Url == "/chat/chan-1" &&
                r.Tier == PresenceTier.All &&
                r.Tag == "chat-chan-1" &&
                r.Category == "chat"
            )), Times.Once);
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == "user-1" &&
                n.Title == "Alice reacted 👍 to:" &&
                n.Content == "test" &&
                n.ChannelId == "chan-1" &&
                n.IsReaction &&
                !n.IsGroupChat
            )), Times.Once);
        }

        [Fact]
        public async Task RouteReactionNotificationAsync_WhenUserOnline_DispatchesInAppNotification_AndSkipsPush()
        {
            var originalSender = new Employee { Id = "user-1", IsActive = true, PushNotificationsEnabled = true, ReactionNotificationsEnabled = true };
            var reactionSender = new Employee { Id = "user-2", IsActive = true, FirstName = "Alice" };
            _employees.Save(originalSender);
            _employees.Save(reactionSender);

            var channel = new ChatChannel { Id = "chan-1", ChannelType = ChatChannelType.Direct };
            _chatChannels.Save(channel);
            var msg = new ChatMessage { Id = "msg-1", ChannelId = channel.Id, SenderId = "user-1", Content = "online test" };

            // Online / focused
            _mockPushDecision.Setup(p => p.DetermineNotificationTier("user-1")).Returns(PresenceTier.None);

            await _service.RouteReactionNotificationAsync(msg, channel, "❤️", reactionSender);

            // In-app snackbar must be dispatched
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == "user-1" &&
                n.Title == "Alice reacted ❤️ to:" &&
                n.Content == "online test" &&
                n.IsReaction
            )), Times.Once);

            // WebPush must be skipped since user is actively in-app
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);
        }

        [Fact]
        public async Task RouteReactionNotificationAsync_WhenPushDisabled_StillDispatchesInApp()
        {
            // User disabled WebPush, but has ReactionNotificationsEnabled = true
            var originalSender = new Employee { Id = "user-1", IsActive = true, PushNotificationsEnabled = false, ReactionNotificationsEnabled = true };
            var reactionSender = new Employee { Id = "user-2", IsActive = true, FirstName = "Alice" };
            _employees.Save(originalSender);
            _employees.Save(reactionSender);

            var channel = new ChatChannel { Id = "chan-1", ChannelType = ChatChannelType.Direct };
            _chatChannels.Save(channel);
            var msg = new ChatMessage { Id = "msg-1", ChannelId = channel.Id, SenderId = "user-1", Content = "no push test" };

            _mockPushDecision.Setup(p => p.DetermineNotificationTier("user-1")).Returns(PresenceTier.All);

            await _service.RouteReactionNotificationAsync(msg, channel, "🎉", reactionSender);

            // In-app notification must still dispatch
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == "user-1" &&
                n.Title == "Alice reacted 🎉 to:" &&
                n.Content == "no push test" &&
                n.IsReaction
            )), Times.Once);

            // WebPush must not be sent because PushNotificationsEnabled is false
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()), Times.Never);
        }

        [Fact]
        public async Task RouteModerationNotificationAsync_SendsToMods()
        {
            var mod = new Employee { Id = "mod-1", IsActive = true, IsAdmin = true, PushNotificationsEnabled = true, ModerationNotificationsEnabled = true };
            _employees.Save(mod);
            var report = new ReportedMessage { Id = "rep-1", Reason = "spam" };
            
            _mockPushDecision.Setup(p => p.DetermineNotificationTier("mod-1")).Returns(PresenceTier.All);
            
            await _service.RouteModerationNotificationAsync(report);
            
            Assert.NotNull(mod);
            Assert.NotNull(report);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == "mod-1" &&
                r.Title == "New Moderation Report" &&
                r.Body == "A message was reported for spam" &&
                r.Url == "/admin/moderation" &&
                r.Tier == PresenceTier.All &&
                r.Tag == "mod-rep-1" &&
                r.Category == "moderation"
            )), Times.Once);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_WhenLimitConsecutiveSoundsAndNeverRead_IsNotSilent()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-never-read";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee 
            { 
                Id = recipientId, 
                FirstName = "Bob", 
                LastName = "Jones", 
                IsActive = true, 
                ChatNotificationsEnabled = true,
                LimitConsecutiveNotificationSounds = true,
                ConsecutiveNotificationSoundLimit = 2
            };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.General };
            _chatChannels.Save(channel);

            var message = new ChatMessage { Id = "msg-1", ChannelId = channelId, SenderId = senderId, Content = "First message in unread channel", SentAt = DateTime.UtcNow };

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipientId)).Returns(PresenceTier.DesktopOnly);
            _readStates.SetNotificationLevel(recipientId, channelId, "All");

            // Act
            await _service.RouteChatNotificationAsync(message, channel, sender);

            // Assert: isSilent must be false
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == recipientId &&
                r.Title == "Alice Smith" &&
                r.Body == "First message in unread channel" &&
                r.Url == $"/chat/{channelId}" &&
                r.Tier == PresenceTier.DesktopOnly &&
                r.Tag == $"chat-{channelId}" &&
                r.Category == "chat" &&
                r.ThreadId == channelId &&
                r.ChannelName == "General" &&
                r.IsGroupChat == true &&
                r.IsSilent == false
            )), Times.Once);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_WhenLimitConsecutiveSoundsAndUnreadExceedsLimit_IsSilent()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-streak";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee 
            { 
                Id = recipientId, 
                FirstName = "Bob", 
                LastName = "Jones", 
                IsActive = true, 
                ChatNotificationsEnabled = true,
                LimitConsecutiveNotificationSounds = true,
                ConsecutiveNotificationSoundLimit = 2
            };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.General };
            _chatChannels.Save(channel);

            // User read channel 10 minutes ago
            var readTime = DateTime.UtcNow.AddMinutes(-10);
            _readStates.Save(new ChatReadState
            {
                Id = ChatReadState.CreateId(recipientId, channelId),
                UserId = recipientId,
                ChannelId = channelId,
                LastReadAt = readTime,
                NotificationLevel = "All"
            });

            // 3 unread messages arrived since readTime (exceeding limit of 2)
            _chatMessages.Save(new ChatMessage { Id = "msg-1", ChannelId = channelId, SenderId = senderId, Content = "1", SentAt = readTime.AddMinutes(1) });
            _chatMessages.Save(new ChatMessage { Id = "msg-2", ChannelId = channelId, SenderId = senderId, Content = "2", SentAt = readTime.AddMinutes(2) });
            _chatMessages.Save(new ChatMessage { Id = "msg-3", ChannelId = channelId, SenderId = senderId, Content = "3", SentAt = readTime.AddMinutes(3) });

            var newMessage = new ChatMessage { Id = "msg-4", ChannelId = channelId, SenderId = senderId, Content = "4", SentAt = readTime.AddMinutes(4) };

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipientId)).Returns(PresenceTier.DesktopOnly);

            // Act
            await _service.RouteChatNotificationAsync(newMessage, channel, sender);

            // Assert: isSilent must be true
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == recipientId &&
                r.Title == "Alice Smith" &&
                r.Body == "4" &&
                r.Url == $"/chat/{channelId}" &&
                r.Tier == PresenceTier.DesktopOnly &&
                r.Tag == $"chat-{channelId}" &&
                r.Category == "chat" &&
                r.ThreadId == channelId &&
                r.ChannelName == "General" &&
                r.IsGroupChat == true &&
                r.IsSilent == true
            )), Times.Once);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_WhenEncryptedMessage_PopulatesIsEncryptedAndMaskedProperties()
        {
            var sender = new Employee { Id = "user-sender", FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee { Id = "user-recipient", FirstName = "Bob", LastName = "Jones", IsActive = true, ChatNotificationsEnabled = true, PushNotificationsEnabled = true };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel
            {
                Id = "enc-channel-1",
                Name = "Secret Channel",
                ChannelType = ChatChannelType.General,
                IsEncrypted = true
            };
            _chatChannels.Save(channel);

            _readStates.SetNotificationLevel(recipient.Id, channel.Id, "All");
            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipient.Id)).Returns(PresenceTier.DesktopOnly);

            var message = new ChatMessage
            {
                Id = "msg-enc-1",
                ChannelId = channel.Id,
                SenderId = sender.Id,
                Content = "EncryptedBase64Content",
                IsEncrypted = true,
                SentAt = DateTime.UtcNow
            };

            await _service.RouteChatNotificationAsync(message, channel, sender);

            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == recipient.Id &&
                n.IsEncrypted == true &&
                n.MaskedContent == "🔒 New Secure Message"
            )), Times.Once);

            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == recipient.Id &&
                r.IsEncrypted == true &&
                r.MaskedBody == "🔒 New Secure Message"
            )), Times.Once);
        }

        [Fact]
        public async Task RouteReactionNotificationAsync_WhenEncryptedMessage_PopulatesIsEncryptedAndMaskedProperties()
        {
            var originalSender = new Employee { Id = "user-1", FirstName = "Alice", LastName = "Smith", IsActive = true, ReactionNotificationsEnabled = true, PushNotificationsEnabled = true };
            var reactor = new Employee { Id = "user-sender", FirstName = "Bob", LastName = "Jones", IsActive = true };
            _employees.Save(originalSender);
            _employees.Save(reactor);

            var channel = new ChatChannel
            {
                Id = "enc-channel-2",
                Name = "Secret Channel",
                ChannelType = ChatChannelType.General,
                IsEncrypted = true
            };
            _chatChannels.Save(channel);

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(originalSender.Id)).Returns(PresenceTier.DesktopOnly);

            var message = new ChatMessage
            {
                Id = "msg-enc-2",
                ChannelId = channel.Id,
                SenderId = originalSender.Id,
                Content = "EncryptedBase64Content",
                IsEncrypted = true,
                SentAt = DateTime.UtcNow
            };

            await _service.RouteReactionNotificationAsync(message, channel, "👍", reactor);

            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == originalSender.Id &&
                n.IsEncrypted == true &&
                n.MaskedContent == "🔒 Secure Message"
            )), Times.Once);

            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == originalSender.Id &&
                r.IsEncrypted == true &&
                r.MaskedBody == "🔒 Secure Message"
            )), Times.Once);
        }

        [Fact]
        public void GetBadgeBreakdown_PopulatesUnreadByThreadAndReadWatermarksUtc_ForWakeReconciliation()
        {
            var userId = "user-wake-1";
            var moduleVisit = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);
            var chatReadTime = new DateTime(2026, 10, 28, 15, 0, 0, DateTimeKind.Utc);

            var reportedMessages = new ReportedMessageRepository(_persistence, _config);
            reportedMessages.Save(new ReportedMessage { Id = "rep-open", Status = ReportedMessageStatus.Open, Reason = "Spam" });
            reportedMessages.Save(new ReportedMessage { Id = "rep-resolved", Status = ReportedMessageStatus.Resolved, Reason = "Done" });

            _employees.Save(new Employee
            {
                Id = userId,
                FirstName = "Mod",
                LastName = "User",
                IsActive = true,
                IsAdmin = true,
                ModerationNotificationsEnabled = true
            });

            _chatChannels.Save(new ChatChannel { Id = "chan-read", Name = "ReadChan", ChannelType = ChatChannelType.General });
            _chatChannels.Save(new ChatChannel { Id = "chan-unread", Name = "UnreadChan", ChannelType = ChatChannelType.General });

            _readStates.Save(new ChatReadState { Id = ChatReadState.CreateId(userId, "chan-read"), UserId = userId, ChannelId = "chan-read", LastReadAt = chatReadTime, NotificationLevel = "All" });
            _readStates.Save(new ChatReadState { Id = ChatReadState.CreateId(userId, "chan-unread"), UserId = userId, ChannelId = "chan-unread", LastReadAt = chatReadTime, NotificationLevel = "All" });

            _chatMessages.Save(new ChatMessage { Id = "m-old", ChannelId = "chan-read", SenderId = "u2", Content = "old", SentAt = chatReadTime.AddMinutes(-5) });
            _chatMessages.Save(new ChatMessage { Id = "m-new-1", ChannelId = "chan-unread", SenderId = "u2", Content = "new1", SentAt = chatReadTime.AddMinutes(5) });
            _chatMessages.Save(new ChatMessage { Id = "m-new-2", ChannelId = "chan-unread", SenderId = "u2", Content = "new2", SentAt = chatReadTime.AddMinutes(10) });

            var mockBadgeProvider = new Mock<INotificationBadgeProvider>();
            mockBadgeProvider.SetupGet(p => p.ModuleId).Returns("test-module");
            mockBadgeProvider
                .Setup(p => p.ContributeBadges(
                    It.Is<Employee>(e => e.Id == userId),
                    It.IsAny<bool>(),
                    It.IsAny<Dictionary<string, int>?>(),
                    It.IsAny<Dictionary<string, int>?>(),
                    It.IsAny<Dictionary<string, DateTime>?>()))
                .Returns((Employee _, bool includeDetails, Dictionary<string, int>? breakdown, Dictionary<string, int>? unreadByThread, Dictionary<string, DateTime>? readWatermarksUtc) =>
                {
                    if (includeDetails)
                    {
                        breakdown!["Module_Unseen"] = 1;
                        unreadByThread![$"module-{userId}"] = 1;
                        readWatermarksUtc![$"module-{userId}"] = moduleVisit;
                    }
                    return 1;
                });

            var mockChatAccess = new Mock<IChatChannelAccessService>();
            mockChatAccess.Setup(c => c.GetChannelsForUser(userId)).Returns(_chatChannels.GetAll().ToList());

            var commContext = new Mock<CommunicationContext>();
            commContext.Setup(c => c.ChatChannels).Returns(_chatChannels);
            commContext.Setup(c => c.ChatMessages).Returns(_chatMessages);
            commContext.Setup(c => c.ChatReadStates).Returns(_readStates);
            commContext.Setup(c => c.ReportedMessages).Returns(reportedMessages);

            var hrContext = new Mock<HrContext>();
            hrContext.Setup(h => h.Employees).Returns(_employees);
            hrContext.Setup(h => h.Teams).Returns(_teams);

            var coreContext = new Mock<CoreContext>();
            coreContext.Setup(c => c.CompanyProfile).Returns(_companyProfile);

            var svc = new NotificationRoutingService(
                commContext.Object,
                hrContext.Object,
                coreContext.Object,
                _mockWebPush.Object,
                _queue,
                _keystore,
                _mockCrypto.Object,
                _mockDataProtection.Object,
                mockChatAccess.Object,
                badgeProviders: [mockBadgeProvider.Object]);

            var result = svc.GetBadgeBreakdown(userId);

            // Total = 1 module badge + 2 unread chat messages
            Assert.Equal(3, result.Count);
            Assert.Equal(1, result.UnreadByThread[$"module-{userId}"]);
            Assert.Equal(2, result.UnreadByThread["chan-unread"]);
            Assert.False(result.UnreadByThread.ContainsKey("chan-read"));
            Assert.Equal(1, result.UnreadByThread["mod-rep-open"]);
            Assert.False(result.UnreadByThread.ContainsKey("mod-rep-resolved"));

            Assert.Equal(moduleVisit, result.ReadWatermarksUtc[$"module-{userId}"]);
            Assert.Equal(chatReadTime, result.ReadWatermarksUtc["chan-read"]);
            Assert.Equal(chatReadTime, result.ReadWatermarksUtc["chan-unread"]);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_WhenCallInviteAndTierDesktopOnly_PromotesToTierAllImmediately()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-call-1";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee { Id = recipientId, FirstName = "Bob", LastName = "Jones", IsActive = true, ChatNotificationsEnabled = true, PushNotificationsEnabled = true };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.Direct };
            _chatChannels.Save(channel);

            var callMessage = new ChatMessage
            {
                Id = "msg-call-1",
                ChannelId = channelId,
                SenderId = senderId,
                MessageType = ChatMessageType.CallInvite,
                CallStatus = CallStatus.Active,
                Content = "Alice Smith started a voice call",
                SentAt = DateTime.UtcNow
            };

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipientId)).Returns(PresenceTier.DesktopOnly);
            _readStates.SetNotificationLevel(recipientId, channelId, "All");

            await _service.RouteChatNotificationAsync(callMessage, channel, sender);

            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == recipientId &&
                r.Category == "call" &&
                r.Tier == PresenceTier.All &&
                r.ExcludedSessionIds == null
            )), Times.Once);
        }

        [Fact]
        public async Task RouteChatNotificationAsync_WhenCallInviteAndTierNone_SendsPushToNonFocusedDevicesExcludingFocusedSessionIds()
        {
            var senderId = "user-sender";
            var recipientId = "user-recipient";
            var channelId = "chan-call-2";

            var sender = new Employee { Id = senderId, FirstName = "Alice", LastName = "Smith", IsActive = true };
            var recipient = new Employee { Id = recipientId, FirstName = "Bob", LastName = "Jones", IsActive = true, ChatNotificationsEnabled = true, PushNotificationsEnabled = true };
            _employees.Save(sender);
            _employees.Save(recipient);

            var channel = new ChatChannel { Id = channelId, Name = "General", ChannelType = ChatChannelType.Direct };
            _chatChannels.Save(channel);

            var callMessage = new ChatMessage
            {
                Id = "msg-call-2",
                ChannelId = channelId,
                SenderId = senderId,
                MessageType = ChatMessageType.CallInvite,
                CallStatus = CallStatus.Active,
                Content = "Alice Smith started a voice call",
                SentAt = DateTime.UtcNow
            };

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(recipientId)).Returns(PresenceTier.None);
            _mockPushDecision.Setup(p => p.GetFocusedSessionIds(recipientId)).Returns(new[] { "session-android-focused" });
            _readStates.SetNotificationLevel(recipientId, channelId, "All");

            await _service.RouteChatNotificationAsync(callMessage, channel, sender);

            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == recipientId &&
                r.Category == "call" &&
                r.Tier == PresenceTier.All &&
                r.ExcludedSessionIds != null &&
                r.ExcludedSessionIds.Contains("session-android-focused")
            )), Times.Once);
        }

        [Fact]
        public async Task ClearChannelNotificationsAsync_SendsCallScopedThreadIdToAllChannelUsers()
        {
            var channelId = "chan-voice-99";
            await _service.ClearChannelNotificationsAsync(channelId);

            _mockWebPush.Verify(w => w.SendClearNotificationAsync("user-recipient", $"call_{channelId}"), Times.Once);
            _mockWebPush.Verify(w => w.SendClearNotificationAsync("user-1", $"call_{channelId}"), Times.Once);
            _mockWebPush.Verify(w => w.SendClearNotificationAsync("user-sender", $"call_{channelId}"), Times.Once);
        }

        [Fact]
        public async Task RouteReactionNotificationAsync_DropsEvictedAuthor_AndAnonymizesCountOnlyReactorIdentity()
        {
            var profile = _companyProfile.Get();
            profile.Privacy = new PrivacyConfig
            {
                BaseScope = NetworkScope.SameSilo,
                PublicChannels = PublicChannelPolicy.AnnouncementOnly,
                AnnouncementReactions = AnnouncementReactionMode.CountOnly
            };
            _companyProfile.Save(profile);

            var author = new Employee
            {
                Id = "emp-author-react",
                FirstName = "Alex",
                LastName = "Author",
                IsActive = true,
                TeamId = "team-a",
                Permissions = [AppPermissions.Chat.Use],
                PushNotificationsEnabled = true,
                ReactionNotificationsEnabled = true
            };
            var revokedAuthor = new Employee
            {
                Id = "emp-revoked-react",
                FirstName = "Sam",
                LastName = "Revoked",
                IsActive = true,
                Permissions = [AppPermissions.Chat.Use],
                PushNotificationsEnabled = true,
                ReactionNotificationsEnabled = true
            };
            var reactor = new Employee
            {
                Id = "emp-reactor-b",
                FirstName = "SecretReactor",
                LastName = "TeamB",
                IsActive = true,
                TeamId = "team-b",
                Permissions = [AppPermissions.Chat.Use]
            };
            _employees.Save(author);
            _employees.Save(revokedAuthor);
            _employees.Save(reactor);

            var privChan = new ChatChannel
            {
                Id = "chan-priv-react",
                Name = "Secret Room",
                ChannelType = ChatChannelType.Group,
                ParticipantIds = [reactor.Id] // revokedAuthor is NOT a participant
            };
            var announceChan = new ChatChannel
            {
                Id = "chan-ann-react",
                Name = "Announcements",
                ChannelType = ChatChannelType.General,
                IsAnnouncementOnly = true,
                AllowedPostUserIds = [author.Id]
            };
            _chatChannels.Save(privChan);
            _chatChannels.Save(announceChan);

            var commCtx = new Mock<CommunicationContext>();
            commCtx.Setup(c => c.ChatChannels).Returns(_chatChannels);
            commCtx.Setup(c => c.ChatMessages).Returns(_chatMessages);
            commCtx.Setup(c => c.ChatReadStates).Returns(_readStates);
            var hrCtx = new Mock<HrContext>();
            hrCtx.Setup(h => h.Employees).Returns(_employees);
            hrCtx.Setup(h => h.Teams).Returns(_teams);
            var coreCtx = new Mock<CoreContext>();
            coreCtx.Setup(c => c.CompanyProfile).Returns(_companyProfile);

            var realChatAuth = new Spokes_Server.Core.Services.Communication.Chat.ChatAuthorizationService(commCtx.Object, hrCtx.Object);
            var privacySvc = new UserPrivacyService(_companyProfile, _employees, _teams);

            var routing = new NotificationRoutingService(
                commCtx.Object, hrCtx.Object, coreCtx.Object,
                _mockWebPush.Object, _queue, _keystore, _mockCrypto.Object,
                _mockDataProtection.Object, realChatAuth,
                pushDecision: _mockPushDecision.Object,
                inAppDispatcher: _mockInAppDispatcher.Object,
                privacyService: privacySvc);

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(It.IsAny<string>())).Returns(PresenceTier.All);

            // Evicted user receives zero notifications (in-app or push)
            await routing.RouteReactionNotificationAsync(
                new ChatMessage { Id = "m-evict", ChannelId = privChan.Id, SenderId = revokedAuthor.Id, Content = "old" },
                privChan, "👍", reactor);
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n => n.RecipientUserId == revokedAuthor.Id)), Times.Never);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r => r.UserId == revokedAuthor.Id)), Times.Never);

            // CountOnly announcement channel anonymizes reactor identity across both in-app and push
            await routing.RouteReactionNotificationAsync(
                new ChatMessage { Id = "m-ann", ChannelId = announceChan.Id, SenderId = author.Id, Content = "news" },
                announceChan, "❤️", reactor);
            _mockInAppDispatcher.Verify(d => d.Dispatch(It.Is<InAppNotification>(n =>
                n.RecipientUserId == author.Id &&
                n.Title.Contains("❤️", StringComparison.Ordinal) &&
                !n.Title.Contains(reactor.Id, StringComparison.Ordinal) &&
                !n.Title.Contains(reactor.FirstName, StringComparison.OrdinalIgnoreCase) &&
                !n.Title.Contains(reactor.LastName, StringComparison.OrdinalIgnoreCase) &&
                !n.SenderName.Contains(reactor.FirstName, StringComparison.OrdinalIgnoreCase) &&
                !n.SenderName.Contains(reactor.LastName, StringComparison.OrdinalIgnoreCase) &&
                !n.SenderAvatarUrl.Contains(reactor.Id, StringComparison.Ordinal) &&
                n.SenderAvatarUrl.Contains("/spokesapi/Media/Icon", StringComparison.Ordinal))), Times.Once);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == author.Id &&
                r.Title.Contains("❤️", StringComparison.Ordinal) &&
                !r.Title.Contains(reactor.Id, StringComparison.Ordinal) &&
                !r.Title.Contains(reactor.FirstName, StringComparison.OrdinalIgnoreCase) &&
                !r.Title.Contains(reactor.LastName, StringComparison.OrdinalIgnoreCase) &&
                !r.Icon.Contains(reactor.Id, StringComparison.Ordinal) &&
                r.Icon.Contains("/spokesapi/Media/Icon", StringComparison.Ordinal))), Times.Once);
        }

        [Fact]
        public async Task RouteSiloJoinAndCreationRequests_SetCanonicalTagsTypedSourcesAndEnqueueDelayedMobilePush()
        {
            var admin = new Employee { Id = "emp-adm-push", FirstName = "Admin", LastName = "One", IsActive = true, IsAdmin = true, PushNotificationsEnabled = true, ModerationNotificationsEnabled = true };
            var mutedAdmin = new Employee { Id = "emp-adm-muted", FirstName = "Admin", LastName = "Muted", IsActive = true, IsAdmin = true, PushNotificationsEnabled = true, ModerationNotificationsEnabled = false };
            _employees.Save(admin);
            _employees.Save(mutedAdmin);

            _mockPushDecision.Setup(p => p.DetermineNotificationTier(admin.Id)).Returns(PresenceTier.DesktopOnly);
            _mockPushDecision.Setup(p => p.DetermineNotificationTier(mutedAdmin.Id)).Returns(PresenceTier.All);

            var joinReq = new SiloJoinRequest { Id = "jr-101", SiloId = "silo-alpha", DisplayName = "Alex Guest", Status = SiloJoinRequestStatus.Pending };
            await _service.RouteSiloJoinRequestNotificationAsync(joinReq, "Alpha Silo", "Alex Guest", [admin.Id, mutedAdmin.Id]);

            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == admin.Id &&
                r.Title == "Join Request: Alpha Silo" &&
                r.Body == "Alex Guest requested to join Alpha Silo." &&
                r.Url == "/admin/moderation?tab=requests&silo=silo-alpha" &&
                r.Tag == "mod-join-jr-101" &&
                r.ThreadId == "mod-join-jr-101" &&
                r.Category == "moderation" &&
                r.SourceJoinRequestId == "jr-101" &&
                r.SourceReportId == null &&
                r.Tier == PresenceTier.DesktopOnly)), Times.Once);
            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r => r.UserId == mutedAdmin.Id)), Times.Never);

            var creationReq = new SiloCreationRequest { Id = "cr-202", RequesterEmployeeId = "emp-req-1", RequesterDisplayName = "Jamie Builder", RequestedName = "Hiking Club", Status = SiloCreationRequestStatus.Pending };
            await _service.RouteSiloCreationRequestNotificationAsync(creationReq, "Jamie Builder", [admin.Id, mutedAdmin.Id]);

            _mockWebPush.Verify(w => w.SendNotificationAsync(It.Is<PushNotificationRequest>(r =>
                r.UserId == admin.Id &&
                r.Title == "New Silo Request: Hiking Club" &&
                r.Body == "Jamie Builder requested to create a new silo: Hiking Club." &&
                r.Url == "/admin/moderation?tab=silos" &&
                r.Tag == "mod-silo-cr-202" &&
                r.ThreadId == "mod-silo-cr-202" &&
                r.Category == "moderation" &&
                r.SourceSiloCreationRequestId == "cr-202" &&
                r.SourceReportId == null &&
                r.Tier == PresenceTier.DesktopOnly)), Times.Once);

            await _service.ClearModerationNotificationAsync("mod-silo-cr-202", [admin.Id, mutedAdmin.Id]);
            _mockWebPush.Verify(w => w.SendClearNotificationAsync(admin.Id, "mod-silo-cr-202", It.IsAny<System.Threading.CancellationToken>()), Times.Once);
            _mockWebPush.Verify(w => w.SendClearNotificationAsync(mutedAdmin.Id, "mod-silo-cr-202", It.IsAny<System.Threading.CancellationToken>()), Times.Once);
        }

        [Fact]
        public void GetBadgeBreakdown_IncludesPendingJoinAndSiloCreationRequestsForEligibleAdminsAndSiloManagers()
        {
            var silos = new SiloRepository(_persistence, _config);
            var joinRequests = new SiloJoinRequestRepository(_persistence, _config);
            var creationRequests = new SiloCreationRequestRepository(_persistence, _config);
            var openIdAccounts = new OpenIdAccountRepository(_persistence, _config);
            var reportedMessages = new ReportedMessageRepository(_persistence, _config);

            var admin = new Employee { Id = "emp-adm-wake", FirstName = "Admin", LastName = "Wake", IsActive = true, IsAdmin = true, ModerationNotificationsEnabled = true };
            var siloMgr = new Employee { Id = "emp-mgr-wake", FirstName = "Morgan", LastName = "Manager", IsActive = true, Permissions = [AppPermissions.Chat.Use], ModerationNotificationsEnabled = true };
            _employees.Save(admin);
            _employees.Save(siloMgr);

            silos.Save(new Silo { Id = "silo-1", Name = "Family", MemberIds = [siloMgr.Id], ManagerIds = [siloMgr.Id] });

            // Server-wide pending join request -> visible to Admin only
            joinRequests.Save(new SiloJoinRequest { Id = "srv-pending", SiloId = null, Status = SiloJoinRequestStatus.Pending, DisplayName = "Newcomer" });
            joinRequests.Save(new SiloJoinRequest { Id = "srv-approved", SiloId = null, Status = SiloJoinRequestStatus.Approved, DisplayName = "Done" });
            // Silo-specific pending join request -> visible to Silo Manager (not non-member Admin)
            joinRequests.Save(new SiloJoinRequest { Id = "silo-pending", SiloId = "silo-1", Status = SiloJoinRequestStatus.Pending, DisplayName = "Guest" });
            // Pending silo creation request -> visible to Admin only
            creationRequests.Save(new SiloCreationRequest { Id = "create-pending", RequesterEmployeeId = "emp-other", RequestedName = "Hobby", Status = SiloCreationRequestStatus.Pending });
            creationRequests.Save(new SiloCreationRequest { Id = "create-declined", RequesterEmployeeId = "emp-other", RequestedName = "Old", Status = SiloCreationRequestStatus.Declined });

            var mockChatAccess = new Mock<IChatChannelAccessService>();
            mockChatAccess.Setup(c => c.GetChannelsForUser(It.IsAny<string>())).Returns([]);

            var commCtx = new Mock<CommunicationContext>();
            commCtx.Setup(c => c.ChatChannels).Returns(_chatChannels);
            commCtx.Setup(c => c.ChatMessages).Returns(_chatMessages);
            commCtx.Setup(c => c.ChatReadStates).Returns(_readStates);
            commCtx.Setup(c => c.ReportedMessages).Returns(reportedMessages);

            var hrCtx = new Mock<HrContext>();
            hrCtx.Setup(h => h.Employees).Returns(_employees);
            hrCtx.Setup(h => h.Teams).Returns(_teams);

            var coreCtx = new Mock<CoreContext>();
            coreCtx.Setup(c => c.CompanyProfile).Returns(_companyProfile);
            coreCtx.Setup(c => c.Silos).Returns(silos);
            coreCtx.Setup(c => c.SiloJoinRequests).Returns(joinRequests);
            coreCtx.Setup(c => c.SiloCreationRequests).Returns(creationRequests);
            coreCtx.Setup(c => c.OpenIdAccounts).Returns(openIdAccounts);

            var routing = new NotificationRoutingService(
                commCtx.Object, hrCtx.Object, coreCtx.Object,
                _mockWebPush.Object, _queue, _keystore, _mockCrypto.Object,
                _mockDataProtection.Object, mockChatAccess.Object);

            var adminBreakdown = routing.GetBadgeBreakdown(admin.Id);
            Assert.Equal(1, adminBreakdown.UnreadByThread["mod-join-srv-pending"]);
            Assert.Equal(1, adminBreakdown.UnreadByThread["mod-silo-create-pending"]);
            Assert.False(adminBreakdown.UnreadByThread.ContainsKey("mod-join-srv-approved"));
            Assert.False(adminBreakdown.UnreadByThread.ContainsKey("mod-silo-create-declined"));
            Assert.False(adminBreakdown.UnreadByThread.ContainsKey("mod-join-silo-pending"));

            // Non-admin Silo Manager WITHOUT Chat.Moderator still gets mod-join-silo-pending in UnreadByThread
            var mgrBreakdown = routing.GetBadgeBreakdown(siloMgr.Id);
            Assert.Equal(1, mgrBreakdown.UnreadByThread["mod-join-silo-pending"]);
            Assert.False(mgrBreakdown.UnreadByThread.ContainsKey("mod-join-srv-pending"));
            Assert.False(mgrBreakdown.UnreadByThread.ContainsKey("mod-silo-create-pending"));
        }

        [Fact]
        public async Task RouteChatNotificationAsync_IntegrationBotAndWebhook_AppendsBotSuffixUsesVersionedAvatarAndFormatsEmbedPreview()
        {
            var bots = new BotIntegrationRepository(_persistence, _config);
            var webhooks = new ChannelWebhookRepository(_persistence, _config);

            var recipient = new Employee
            {
                Id = "emp-bot-notif-target",
                FirstName = "Sophie",
                LastName = "Martin",
                IsActive = true,
                ChatNotificationsEnabled = true,
                PushNotificationsEnabled = true
            };
            _employees.Save(recipient);

            var channel = new ChatChannel
            {
                Id = "chan-bot-notif",
                Name = "Alerts",
                ChannelType = ChatChannelType.General
            };
            _chatChannels.Save(channel);
            _readStates.SetNotificationLevel(recipient.Id, channel.Id, ChatNotificationLevel.All);

            var bot = new Spokes_Server.Core.Models.Communication.Integrations.BotIntegration
            {
                Id = "bot-ops-1",
                DisplayName = "Ops Helper",
                Handle = "opshelper",
                AvatarFile = "avatar.png",
                AvatarVersion = 4
            };
            bots.Save(bot);

            var webhook = new Spokes_Server.Core.Models.Communication.Integrations.ChannelWebhook
            {
                Id = "wh-grafana-1",
                ChannelId = channel.Id,
                Name = "Grafana Alerts",
                AvatarFile = "avatar.png",
                AvatarVersion = 2
            };
            webhooks.Save(webhook);

            var capturedInApp = new List<InAppNotification>();
            var mockInApp = new Mock<IInAppNotificationDispatcher>();
            mockInApp.Setup(d => d.Dispatch(It.IsAny<InAppNotification>())).Callback<InAppNotification>(n => capturedInApp.Add(n));

            var capturedPushes = new List<PushNotificationRequest>();
            var mockWebPush = new Mock<IWebPushService>();
            mockWebPush.Setup(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>()))
                .Callback<PushNotificationRequest>(r => capturedPushes.Add(r))
                .Returns(Task.CompletedTask);

            var mockChatAccess = new Mock<IChatChannelAccessService>();
            mockChatAccess.Setup(c => c.GetUsersForChannel(channel.Id)).Returns([recipient.Id]);
            mockChatAccess.Setup(c => c.GetChannelsForUser(It.IsAny<string>())).Returns([channel]);

            var commCtx = new Mock<CommunicationContext>();
            commCtx.Setup(c => c.ChatChannels).Returns(_chatChannels);
            commCtx.Setup(c => c.ChatMessages).Returns(_chatMessages);
            commCtx.Setup(c => c.ChatReadStates).Returns(_readStates);
            commCtx.Setup(c => c.BotIntegrations).Returns(bots);
            commCtx.Setup(c => c.ChannelWebhooks).Returns(webhooks);

            var hrCtx = new Mock<HrContext>();
            hrCtx.Setup(h => h.Employees).Returns(_employees);
            hrCtx.Setup(h => h.Teams).Returns(_teams);

            var coreCtx = new Mock<CoreContext>();
            coreCtx.Setup(c => c.CompanyProfile).Returns(_companyProfile);

            var routing = new NotificationRoutingService(
                commCtx.Object, hrCtx.Object, coreCtx.Object,
                mockWebPush.Object, _queue, _keystore, _mockCrypto.Object,
                _mockDataProtection.Object, mockChatAccess.Object,
                inAppDispatcher: mockInApp.Object);

            // 1. Bot message with uploaded avatar -> versioned /spokesapi/Media/Avatar/bot-... and "(BOT)" suffix
            var botSenderId = Spokes_Server.Core.Models.Communication.Integrations.IntegrationIdentityHelper.ToBotSenderId(bot.Id);
            var botMsg = new ChatMessage
            {
                Id = "msg-bot-1",
                ChannelId = channel.Id,
                SenderId = botSenderId,
                IntegrationSenderName = bot.DisplayName,
                IntegrationKind = Spokes_Server.Core.Models.Communication.Integrations.ChatIntegrationKind.Bot,
                Content = "Deployment completed",
                SentAt = DateTime.UtcNow
            };
            var botSender = new Employee { Id = botSenderId, FirstName = bot.DisplayName, LastName = string.Empty, IsActive = true };
            await routing.RouteChatNotificationAsync(botMsg, channel, botSender);

            Assert.Single(capturedInApp);
            Assert.Equal("Ops Helper (BOT)", capturedInApp[0].SenderName);
            Assert.Equal("Ops Helper (BOT)", capturedInApp[0].Title);
            Assert.Contains($"/spokesapi/Media/Avatar/{botSenderId}", capturedInApp[0].SenderAvatarUrl);
            Assert.Contains("v=4", capturedInApp[0].SenderAvatarUrl);
            Assert.Single(capturedPushes);
            Assert.Equal("Ops Helper (BOT)", capturedPushes[0].Title);
            Assert.Equal(capturedInApp[0].SenderAvatarUrl, capturedPushes[0].Icon);

            // 2. Embed-only webhook message with external payload avatar override -> embed title preview + external avatar + "(BOT)"
            var whSenderId = Spokes_Server.Core.Models.Communication.Integrations.IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id);
            var whMsg = new ChatMessage
            {
                Id = "msg-wh-1",
                ChannelId = channel.Id,
                SenderId = whSenderId,
                IntegrationSenderName = webhook.Name,
                IntegrationAvatarUrl = "https://cdn.acme.test/grafana.png",
                IntegrationKind = Spokes_Server.Core.Models.Communication.Integrations.ChatIntegrationKind.Webhook,
                Content = string.Empty,
                Embeds = [new Spokes_Server.Core.Models.Communication.Integrations.ChatMessageEmbed { Title = "High CPU Alert", Description = "Node 1 above 95%" }],
                SentAt = DateTime.UtcNow
            };
            var whSender = new Employee { Id = whSenderId, FirstName = webhook.Name, LastName = string.Empty, IsActive = true };
            await routing.RouteChatNotificationAsync(whMsg, channel, whSender);

            Assert.Equal(2, capturedInApp.Count);
            Assert.Equal("Grafana Alerts (BOT)", capturedInApp[1].SenderName);
            Assert.Equal("https://cdn.acme.test/grafana.png", capturedInApp[1].SenderAvatarUrl);
            Assert.Contains("High CPU Alert", capturedInApp[1].Content);
            Assert.Equal("Grafana Alerts (BOT)", capturedPushes[1].Title);
            Assert.Equal("https://cdn.acme.test/grafana.png", capturedPushes[1].Icon);
            Assert.Contains("High CPU Alert", capturedPushes[1].Body);
        }
    }

