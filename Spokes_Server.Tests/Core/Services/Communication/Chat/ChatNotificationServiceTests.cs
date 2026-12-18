using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using MudBlazor;
using Xunit;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.UI;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.HR;
using Microsoft.AspNetCore.DataProtection;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class MockNavigationManager : NavigationManager
{
    public MockNavigationManager() => Initialize("http://localhost/", "http://localhost/");
    protected override void NavigateToCore(string uri, bool forceLoad) { WasNavigated = true; LastNavigatedUri = uri; }
    public bool WasNavigated { get; set; }
    public string? LastNavigatedUri { get; set; }
}

public class ChatNotificationServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;

    private readonly ChatReadStateRepository _readStates;
    private readonly ChatMessageRepository _messages;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly CompanyProfileRepository _companyProfiles;

    private readonly Mock<ISnackbar> _snackbarMock;
    private readonly MockNavigationManager _nav;
    private readonly ChatStateService _chatState;
    private readonly Mock<IWebPushService> _webPushMock;
    private readonly Mock<IChatChannelAccessService> _chatAccessMock;

    private readonly ChatNotificationService _service;

    public ChatNotificationServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_ChatNotif_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDataDir);

        var configDict = new Dictionary<string, string?> { ["DataPath"] = _testDataDir , ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"};
        _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();

        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);
        
        _companyProfiles = new CompanyProfileRepository(_persistence, _config);
        _readStates = new ChatReadStateRepository(_persistence, _config, _companyProfiles);
        _messages = new ChatMessageRepository(_persistence, _config, _companyProfiles);
        _channels = new ChatChannelRepository(_persistence, _config);
        _employees = new EmployeeRepository(_persistence, _config);
        _teams = new TeamRepository(_persistence, _config);

        _snackbarMock = new Mock<ISnackbar>();
        _nav = new MockNavigationManager();
        _chatState = new ChatStateService();

        _webPushMock = new Mock<IWebPushService>();

        _chatAccessMock = new Mock<IChatChannelAccessService>();

        _service = CreateChatNotificationService(
            new Spokes_Server.Components.UI.UiNotificationPresenter(_snackbarMock.Object, _nav, new Mock<ISoundService>().Object),
            new NotificationRecipientFilter(_readStates, _messages),
            new Mock<ISoundService>().Object);

        _employees.Save(new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Chat.Use] });
        _employees.Save(new Employee { Id = "user-1", IsActive = true, Permissions = [AppPermissions.Chat.Use] });
        _employees.Save(new Employee { Id = "user_primary", IsActive = true, Permissions = [AppPermissions.Chat.Use] });
        _employees.Save(new Employee { Id = "user_bounded", IsActive = true, Permissions = [AppPermissions.Chat.Use] });
    }

    private ChatNotificationService CreateChatNotificationService(
        IUiNotificationPresenter presenter,
        NotificationRecipientFilter recipientFilter,
        ISoundService soundService,
        UserCircuitContext? circuitContext = null,
        PresenceStateService? presenceState = null,
        IInAppNotificationDispatcher? inAppDispatcher = null,
        ScopedKeystoreService? scopedKeystore = null)
    {
        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ChatChannels).Returns(_channels);
        commContext.Setup(c => c.ChatMessages).Returns(_messages);
        commContext.Setup(c => c.ChatReadStates).Returns(_readStates);

        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(_employees);

        return new ChatNotificationService(
            commContext.Object,
            hrContext.Object,
            presenter,
            _chatState,
            recipientFilter,
            _webPushMock.Object,
            _chatAccessMock.Object,
            soundService,
            circuitContext,
            presenceState,
            inAppDispatcher,
            scopedKeystore);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }

    [Fact]
    public async Task InitializeAsync_SetsUserIdAndSubscribesToChannels_WhenExplicitlyProvided()
        {
            // Arrange
            var userId = "user1";
            var channels = new List<string> { "ch1", "ch2" };
            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            _channels.Save(new ChatChannel { Id = "ch2", ChannelType = ChatChannelType.General });

            // Act
            await _service.InitializeAsync(userId, channels);

            // Assert
            await _service.MarkChannelAsReadAsync("ch1");
            await _service.MarkChannelAsReadAsync("ch2");
            var ch1State = _readStates.GetLastReadAt(userId, "ch1");
            var ch2State = _readStates.GetLastReadAt(userId, "ch2");
            Assert.True(ch1State > DateTime.MinValue);
            Assert.True(ch2State > DateTime.MinValue);
        }

        [Fact]
        public async Task InitializeAsync_LoadsUserChannels_WhenChannelsNotProvided()
        {
            // Arrange
            var emp = new Employee { Id = "user2", IsAdmin = true };
            _employees.Save(emp);
            
            var channel = new ChatChannel { Id = "ch3", Name = "Gen", ChannelType = ChatChannelType.General };
            _channels.Save(channel);

            _chatAccessMock.Setup(c => c.GetChannelsForUser("user2")).Returns([channel]);

            // Act
            await _service.InitializeAsync("user2");
            await _service.MarkChannelAsReadAsync("ch3");

            // Assert
            var ch3State = _readStates.GetLastReadAt("user2", "ch3");
            Assert.True(ch3State > DateTime.MinValue);
        }

        [Fact]
        public async Task InitializeAsync_IgnoresIfAlreadyInitialized()
        {
            // Arrange
            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await _service.InitializeAsync("user1", ["ch1"]);
            
            // Act
            await _service.InitializeAsync("user2", ["ch2"]); // Should ignore this
            await _service.MarkChannelAsReadAsync("ch1");

            // Assert
            var ch1State = _readStates.GetLastReadAt("user1", "ch1");
            var ch2State = _readStates.GetLastReadAt("user2", "ch2");
            Assert.True(ch1State > DateTime.MinValue);
            Assert.Equal(DateTime.MinValue, ch2State); // user2 state shouldn't exist
        }

        [Fact]
        public async Task InitializeAsync_LoadsUnreadCountsAndSubscribesToEvents()
        {
            // Arrange
            var channelId = "ch1";
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            await _service.InitializeAsync("user1", [channelId]);

            bool eventFired = false;
            _service.OnUnreadCountChanged += () => eventFired = true;

            var msg = new ChatMessage { Id = "msg1", ChannelId = channelId, SenderId = "other", Content = "Hi" };
            
            // Act
            _chatState.NotifyMessageReceived(msg);

            // Assert
            Assert.True(eventFired);
            Assert.Equal(1, _service.GetUnreadCount(channelId));
        }

        [Fact]
        public async Task ReloadUnreadCounts_LoadsCountsFromPersistence()
        {
            // Arrange
            var channelId = "ch1";
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            await _service.InitializeAsync("user1", [channelId]);
            
            _readStates.Save(new ChatReadState { Id = "user1_ch1", UserId = "user1", ChannelId = channelId, LastReadAt = DateTime.UtcNow.AddMinutes(-5), NotificationLevel = "All" });
            
            var msg = new ChatMessage { Id = "msg1", ChannelId = channelId, SenderId = "other", Content = "Hi", SentAt = DateTime.UtcNow, ReadBy = [] };
            _messages.Save(msg);

            // Act
            _service.ReloadUnreadCounts();

            // Assert
            Assert.Equal(1, _service.GetUnreadCount(channelId));
            Assert.Equal(1, _service.GetNotifiedUnreadCount(channelId));
        }

        [Theory]
        [InlineData("None", false, 1, 0)]
        [InlineData("Mentions", true, 1, 1)]
        [InlineData("Mentions", false, 1, 0)]
        public async Task ReloadUnreadCounts_RespectsNotificationLevelAndMentions(
            string notificationLevel,
            bool isMentioned,
            int expectedUnread,
            int expectedNotifiedUnread)
        {
            var channelId = $"ch_{notificationLevel}_{isMentioned}";
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            await _service.InitializeAsync("user1", [channelId]);

            _readStates.Save(new ChatReadState
            {
                Id = ChatReadState.CreateId("user1", channelId),
                UserId = "user1",
                ChannelId = channelId,
                LastReadAt = DateTime.UtcNow.AddMinutes(-5),
                NotificationLevel = notificationLevel
            });

            var msg = new ChatMessage
            {
                Id = $"msg_{notificationLevel}_{isMentioned}",
                ChannelId = channelId,
                SenderId = "other",
                Content = "Hi",
                MentionedUserIds = isMentioned ? ["user1"] : [],
                SentAt = DateTime.UtcNow
            };
            _messages.Save(msg);

            _service.ReloadUnreadCounts();

            Assert.Equal(expectedUnread, _service.GetUnreadCount(channelId));
            Assert.Equal(expectedNotifiedUnread, _service.GetNotifiedUnreadCount(channelId));
        }

        [Fact]
        public void GetUnreadCount_ReturnsZero_WhenNotExists()
        {
            // Act
            var count = _service.GetUnreadCount("nonexistent");
            // Assert
            Assert.Equal(0, count);
        }

        [Fact]
        public void GetNotifiedUnreadCount_ReturnsZero_WhenNotExists()
        {
            // Act
            var count = _service.GetNotifiedUnreadCount("nonexistent");
            // Assert
            Assert.Equal(0, count);
        }

        [Fact]
        public async Task MarkChannelAsReadAsync_PersistsStateAndClearsCache()
        {
            // Arrange
            var channelId = "ch_read";
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            await _service.InitializeAsync("user1", [channelId]);
            _chatState.NotifyMessageReceived(new ChatMessage { ChannelId = channelId, SenderId = "other", Content = "hi" });
            
            Assert.Equal(1, _service.GetUnreadCount(channelId));

            // Act
            await _service.MarkChannelAsReadAsync(channelId);

            // Assert
            Assert.Equal(0, _service.GetUnreadCount(channelId));
            var state = _readStates.GetLastReadAt("user1", channelId);
            Assert.True(state > DateTime.MinValue);
        }

        [Fact]
        public async Task MarkChannelAsReadAsync_ConsecutiveCallsWithoutNewMessages_SendsSilentPushOnlyOnce()
        {
            // Arrange
            var channelId = "ch_dedup_push";
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            _service.BackgroundTaskRunner = work => work();
            await _service.InitializeAsync("user1", [channelId]);

            // Act: Call MarkChannelAsReadAsync three times in a row with no new messages
            await _service.MarkChannelAsReadAsync(channelId);
            await _service.MarkChannelAsReadAsync(channelId);
            await _service.MarkChannelAsReadAsync(channelId);

            // Assert: SendClearNotificationAsync was only invoked once
            _webPushMock.Verify(x => x.SendClearNotificationAsync("user1", channelId), Times.Once);

            // Act 2: Receive a new message in that channel and mark as read again
            _chatState.NotifyMessageReceived(new ChatMessage
            {
                Id = "msg_new",
                ChannelId = channelId,
                SenderId = "other",
                Content = "New message",
                SentAt = DateTime.UtcNow.AddSeconds(1)
            });
            await _service.MarkChannelAsReadAsync(channelId);

            // Assert 2: SendClearNotificationAsync is invoked a second time for the new message
            _webPushMock.Verify(x => x.SendClearNotificationAsync("user1", channelId), Times.Exactly(2));
        }

        [Fact]
        public async Task MarkChannelAsReadAsync_WithCustomBackgroundTaskRunner_ExecutesInlineSynchronously()
        {
            // Arrange
            var customRunnerInvoked = false;
            _service.BackgroundTaskRunner = async work =>
            {
                await work();
                customRunnerInvoked = true;
            };
            _channels.Save(new ChatChannel { Id = "chCustom", ChannelType = ChatChannelType.General });
            await _service.InitializeAsync("user1", ["chCustom"]);

            // Act
            await _service.MarkChannelAsReadAsync("chCustom");

            // Assert
            Assert.True(customRunnerInvoked);
            _webPushMock.Verify(x => x.SendClearNotificationAsync("user1", "chCustom"), Times.Once);
        }

        [Theory]
        [InlineData(true, false)]  // Connected mobile, tab not focused
        [InlineData(false, false)] // Disconnected mobile circuit
        public async Task HandleInAppNotification_WhenMobileNotFocusedOrDisconnected_IncrementsUnread_AndSuppressesSnackbarAndSound(
            bool isConnected,
            bool isFocused)
        {
            var channelId = isConnected ? "ch_mob" : "ch_disconnected";
            var circuitContext = new UserCircuitContext
            {
                DeviceType = "Mobile",
                SubscriptionId = isConnected ? "sub_mob_1" : "sub_disc",
                IsConnected = isConnected,
                IsFocused = isFocused
            };
            var presenceState = new PresenceStateService(new VoiceStateService());
            if (isConnected)
            {
                presenceState.RegisterConnection(new ConnectionRegistrationOptions
                {
                    UserId = "user1",
                    SubscriptionId = circuitContext.SubscriptionId,
                    DeviceType = "Mobile",
                    IsFocused = isFocused
                });
            }

            var soundMock = new Mock<ISoundService>();
            var snackbarMock = new Mock<ISnackbar>();
            var inAppDispatcher = new InAppNotificationDispatcher();

            var service = CreateChatNotificationService(
                new Spokes_Server.Components.UI.UiNotificationPresenter(snackbarMock.Object, _nav, soundMock.Object),
                new NotificationRecipientFilter(_readStates, _messages),
                soundMock.Object,
                circuitContext,
                presenceState,
                inAppDispatcher);

            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", [channelId]);
            _readStates.SetNotificationLevel("user1", channelId, "All");

            var msg = new ChatMessage
            {
                Id = $"msg_{channelId}",
                ChannelId = channelId,
                SenderId = "other_user",
                Content = "Hello background mobile",
                SentAt = DateTime.UtcNow
            };

            _chatState.NotifyMessageReceived(msg);
            inAppDispatcher.Dispatch(new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "other_user",
                Title = "other_user",
                Content = "Hello background mobile",
                Initials = "OU",
                ChannelId = channelId,
                ChannelName = "General",
                Category = NotificationCategories.Chat
            });

            Assert.Equal(1, service.GetUnreadCount(channelId));
            Assert.Equal(1, service.GetNotifiedUnreadCount(channelId));
            Assert.Equal(1, service.TotalUnreadCount);
            Assert.Empty(snackbarMock.Invocations);
            soundMock.Verify(s => s.PlayNotificationSoundAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        }

        [Fact]
        public async Task OnMessageReceived_WhenMobileAndFocused_ShowsSnackbarAndPlaysSound()
        {
            // Arrange
            var channelId = "ch_mob_focused";
            var circuitContext = new UserCircuitContext
            {
                DeviceType = "Mobile",
                SubscriptionId = "sub_mob_2",
                IsConnected = true,
                IsFocused = true
            };
            var presenceState = new PresenceStateService(new VoiceStateService());
            presenceState.RegisterConnection(new ConnectionRegistrationOptions
            {
                UserId = "user1",
                SubscriptionId = "sub_mob_2",
                DeviceType = "Mobile",
                IsFocused = true
            });

            var soundMock = new Mock<ISoundService>();
            var snackbarMock = new Mock<ISnackbar>();
            var inAppDispatcher = new InAppNotificationDispatcher();

            var service = CreateChatNotificationService(
                new Spokes_Server.Components.UI.UiNotificationPresenter(snackbarMock.Object, _nav, soundMock.Object),
                new NotificationRecipientFilter(_readStates, _messages),
                soundMock.Object,
                circuitContext,
                presenceState,
                inAppDispatcher);

            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", [channelId]);
            _readStates.SetNotificationLevel("user1", channelId, "All");

            var msg = new ChatMessage
            {
                Id = "msg_mob_2",
                ChannelId = channelId,
                SenderId = "other_user",
                Content = "Hello focused mobile",
                SentAt = DateTime.UtcNow
            };

            // Act
            _chatState.NotifyMessageReceived(msg);
            inAppDispatcher.Dispatch(new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "other_user",
                Title = "other_user",
                Content = "Hello focused mobile",
                Initials = "OU",
                ChannelId = channelId,
                ChannelName = "General",
                Category = NotificationCategories.Chat
            });

            // Assert
            Assert.Equal(1, service.GetUnreadCount(channelId));

            // Snackbar MUST be shown
            Assert.NotEmpty(snackbarMock.Invocations);

            // Audio MUST be played
            soundMock.Verify(s => s.PlayNotificationSoundAsync(NotificationCategories.Chat, null, false), Times.Once);
        }

        [Fact]
        public async Task InitializeAsync_LoadsUnreadCounts()
        {
            var userId = "user-1";
            var channelId = "chan-1";
            _channels.Save(new ChatChannel { Id = channelId, ChannelType = ChatChannelType.General });

            // 1. Setup persistent unread state (Yesterday)
            var yesterday = DateTime.UtcNow.AddDays(-1);
            var stateId = ChatReadState.CreateId(userId, channelId);
            var state = new ChatReadState
            {
                Id = stateId,
                UserId = userId,
                ChannelId = channelId,
                LastReadAt = yesterday
            };
            _readStates.Save(state);

            // 2. Add a message TODAY (different sender)
            var msg = new ChatMessage
            {
                ChannelId = channelId,
                SenderId = "user-2",
                Content = "Hi",
                SentAt = DateTime.UtcNow
            };
            _messages.Save(msg);

            // Re-initialize to ensure fresh state
            await _persistence.FlushAllAsync();
            _messages.LoadFromDisk();
            _readStates.LoadFromDisk();

            // Act
            await _service.InitializeAsync(userId, [channelId]);

            // Assert
            Assert.Equal(1, _service.GetUnreadCount(channelId));
        }

        [Fact]
        public async Task OnMessageReceived_MentionsOnly_WhenConfigured()
        {
            var userId = "user-1";
            var chanId = "chan-1";
            _channels.Save(new ChatChannel { Id = chanId, ChannelType = ChatChannelType.General });
            await _service.InitializeAsync(userId, [chanId]);

            // Set notification level to Mentions
            _readStates.SetNotificationLevel(userId, chanId, "Mentions");

            // 1. Message with NO mention
            var msg1 = new ChatMessage { ChannelId = chanId, SenderId = "user-2", Content = "No mention" };
            _chatState.NotifyMessageReceived(msg1);

            Assert.Equal(1, _service.GetUnreadCount(chanId)); // Still unread in sidebar
            Assert.Equal(0, _service.TotalUnreadCount); // But NO notification

            // 2. Message WITH mention
            var msg2 = new ChatMessage { ChannelId = chanId, SenderId = "user-2", Content = "Hi @user-1", MentionedUserIds = [userId] };
            _chatState.NotifyMessageReceived(msg2);

            Assert.Equal(2, _service.GetUnreadCount(chanId));
            Assert.Equal(1, _service.TotalUnreadCount);
        }

        [Fact]
        public async Task ChatNotificationService_PrimaryConstructor_UsesInjectedFilter()
        {
            var mockFilter = new Mock<NotificationRecipientFilter>();
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            var soundMock = new Mock<ISoundService>();

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                mockFilter.Object,
                soundMock.Object);

            var userId = "user_primary";
            var chanId = "chan_primary";
            _channels.Save(new ChatChannel { Id = chanId, ChannelType = ChatChannelType.General });
            _readStates.SetNotificationLevel(userId, chanId, "Mentions");
            await service.InitializeAsync(userId, [chanId]);

            var msg = new ChatMessage { Id = "m_prim", ChannelId = chanId, SenderId = "sender1", Content = "Test content" };

            // Setup mock filter to return true
            mockFilter.Setup(f => f.IsUserMentioned(userId, It.IsAny<Employee?>(), msg, null))
                .Returns(true);

            _chatState.NotifyMessageReceived(msg);

            // Verify filter was consulted for notified unread count
            mockFilter.Verify(f => f.IsUserMentioned(userId, It.IsAny<Employee?>(), msg, null), Times.Once);
            Assert.Equal(1, service.TotalUnreadCount);

            // Verify presenter is NOT called on NotifyMessageReceived because in-app alerts are unified via NotificationRoutingService
            mockPresenter.Verify(p => p.ShowChatNotification(It.IsAny<InAppNotification>()), Times.Never);
        }

        [Fact]
        public async Task HandleInAppNotification_WhenDifferentUser_DoesNotShowSnackbar()
        {
            // Arrange
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            var mockSound = new Mock<ISoundService>();
            var inAppDispatcher = new InAppNotificationDispatcher();

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                new NotificationRecipientFilter(_readStates, _messages),
                mockSound.Object,
                inAppDispatcher: inAppDispatcher);

            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", ["ch1"]);

            var notification = new InAppNotification
            {
                RecipientUserId = "user2",
                SenderName = "Bob",
                Title = "Bob reacted 👍 to:",
                Content = "\"Hello\"",
                Initials = "BA",
                ChannelId = "ch1",
                ChannelName = "General",
                IsReaction = true,
                IsGroupChat = false
            };

            // Act
            inAppDispatcher.Dispatch(notification);

            // Assert
            mockPresenter.Verify(p => p.ShowChatNotification(It.IsAny<InAppNotification>()), Times.Never);
            mockSound.Verify(s => s.PlayNotificationSoundAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        }

        [Fact]
        public async Task HandleInAppNotification_WhenOnSameChannelAndActive_SuppressesSnackbar()
        {
            // Arrange
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            mockPresenter.Setup(p => p.IsOnChatChannel("ch1")).Returns(true);

            var mockSound = new Mock<ISoundService>();
            var inAppDispatcher = new InAppNotificationDispatcher();
            var circuitContext = new UserCircuitContext { IsConnected = true, IsFocused = true };

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                new NotificationRecipientFilter(_readStates, _messages),
                mockSound.Object,
                circuitContext: circuitContext,
                inAppDispatcher: inAppDispatcher);

            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", ["ch1"]);

            var notification = new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "Bob",
                Title = "Bob reacted 👍 to:",
                Content = "\"Hello\"",
                Initials = "BA",
                ChannelId = "ch1",
                ChannelName = "General",
                IsReaction = true
            };

            // Act
            inAppDispatcher.Dispatch(notification);

            // Assert
            mockPresenter.Verify(p => p.ShowChatNotification(It.IsAny<InAppNotification>()), Times.Never);
            mockSound.Verify(s => s.PlayNotificationSoundAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        }

        [Fact]
        public async Task HandleInAppNotification_WhenOnDifferentPage_ShowsSnackbarAndPlaysSound()
        {
            // Arrange
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            mockPresenter.Setup(p => p.IsOnChatChannel("ch1")).Returns(false);

            var mockSound = new Mock<ISoundService>();
            var inAppDispatcher = new InAppNotificationDispatcher();

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                new NotificationRecipientFilter(_readStates, _messages),
                mockSound.Object,
                inAppDispatcher: inAppDispatcher);

            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", ["ch1"]);

            var notification = new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "Bob",
                Title = "Bob reacted 👍 to:",
                Content = "\"Hello world\"",
                Initials = "BA",
                ChannelId = "ch1",
                ChannelName = "General",
                SenderAvatarUrl = "/avatars/bob.png",
                IsReaction = true,
                IsGroupChat = true,
                ServerName = "HQ",
                Category = NotificationCategories.Chat
            };

            // Act
            inAppDispatcher.Dispatch(notification);

            // Assert
            mockPresenter.Verify(p => p.ShowChatNotification(It.Is<InAppNotification>(n =>
                n.RecipientUserId == "user1" &&
                n.Title == "Bob reacted 👍 to:" &&
                n.Content == "\"Hello world\"" &&
                n.SenderAvatarUrl == "/avatars/bob.png" &&
                n.ServerName == "HQ" &&
                n.IsReaction &&
                n.IsGroupChat)), Times.Once);
            mockSound.Verify(s => s.PlayNotificationSoundAsync(NotificationCategories.Chat, null, false), Times.Once);
        }

        [Fact]
        public async Task HandleInAppNotification_WhenSilent_DoesNotPlaySound()
        {
            // Arrange
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            mockPresenter.Setup(p => p.IsOnChatChannel("ch1")).Returns(false);

            var mockSound = new Mock<ISoundService>();
            var inAppDispatcher = new InAppNotificationDispatcher();

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                new NotificationRecipientFilter(_readStates, _messages),
                mockSound.Object,
                inAppDispatcher: inAppDispatcher);

            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", ["ch1"]);

            var notification = new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "Bob",
                Title = "Bob reacted 👍 to:",
                Content = "\"Hello\"",
                Initials = "BA",
                ChannelId = "ch1",
                ChannelName = "General",
                IsSilent = true,
                Category = NotificationCategories.Chat
            };

            // Act
            inAppDispatcher.Dispatch(notification);

            // Assert
            mockPresenter.Verify(p => p.ShowChatNotification(It.Is<InAppNotification>(n =>
                n.RecipientUserId == "user1" &&
                n.Title == "Bob reacted 👍 to:" &&
                n.IsSilent)), Times.Once);
            mockSound.Verify(s => s.PlayNotificationSoundAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        }

        [Fact]
        public async Task DisposeAsync_UnsubscribesFromInAppNotificationDispatcher()
        {
            // Arrange
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            var mockSound = new Mock<ISoundService>();
            var inAppDispatcher = new InAppNotificationDispatcher();

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                new NotificationRecipientFilter(_readStates, _messages),
                mockSound.Object,
                inAppDispatcher: inAppDispatcher);

            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", ["ch1"]);

            // Act - Dispose
            await service.DisposeAsync();

            var notification = new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "Bob",
                Title = "Bob reacted 👍 to:",
                Content = "\"Hello\"",
                Initials = "BA",
                ChannelId = "ch1",
                ChannelName = "General"
            };

            inAppDispatcher.Dispatch(notification);

            // Assert - nothing received after dispose
            mockPresenter.Verify(p => p.ShowChatNotification(It.IsAny<InAppNotification>()), Times.Never);
        }

        [Theory]
        [InlineData(true, false, "Top Secret Plaintext", "🔒 New Secure Message", "🔒 New Secure Message")]
        [InlineData(true, true, "Top Secret Plaintext", "🔒 New Secure Message", "Top Secret Plaintext")]
        [InlineData(false, false, "Regular unencrypted message", null, "Regular unencrypted message")]
        public async Task HandleInAppNotification_MasksEncryptedContentOnlyWhenKeystoreLocked(
            bool isEncrypted,
            bool unlockKeystore,
            string content,
            string? maskedContent,
            string expectedContent)
        {
            var mockPresenter = new Mock<IUiNotificationPresenter>();
            mockPresenter.Setup(p => p.IsOnChatChannel("ch1")).Returns(false);

            var mockSound = new Mock<ISoundService>();
            var inAppDispatcher = new InAppNotificationDispatcher();
            var scopedKeystore = new ScopedKeystoreService(new EphemeralDataProtectionProvider());
            if (unlockKeystore)
            {
                scopedKeystore.Unlock("<RSAKeyValue>fake</RSAKeyValue>");
            }

            var service = CreateChatNotificationService(
                mockPresenter.Object,
                new NotificationRecipientFilter(_readStates, _messages),
                mockSound.Object,
                inAppDispatcher: inAppDispatcher,
                scopedKeystore: scopedKeystore);

            _channels.Save(new ChatChannel { Id = "ch1", ChannelType = ChatChannelType.General });
            await service.InitializeAsync("user1", ["ch1"]);

            inAppDispatcher.Dispatch(new InAppNotification
            {
                RecipientUserId = "user1",
                SenderName = "Alice",
                Title = "Alice",
                Content = content,
                Initials = "AA",
                ChannelId = "ch1",
                ChannelName = "General",
                IsEncrypted = isEncrypted,
                MaskedContent = maskedContent
            });

            mockPresenter.Verify(p => p.ShowChatNotification(It.Is<InAppNotification>(n =>
                n.RecipientUserId == "user1" &&
                n.Content == expectedContent)), Times.Once);
        }

        [Fact]
        public async Task InitializeAsync_ConcurrentCalls_DoNotDoubleSubscribeOrDoubleCount()
        {
            // Arrange
            var channel = new ChatChannel { Id = "ch_concurrent_init", Name = "General", ChannelType = ChatChannelType.Direct };
            _channels.Save(channel);
            _chatAccessMock.Setup(c => c.GetChannelsForUser("user1")).Returns([channel]);

            // Act: Race multiple InitializeAsync calls (mirrors NavMenu Task.Run racing Chat.razor)
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _service.InitializeAsync("user1"))));

            var msg = new ChatMessage
            {
                Id = "msg_single",
                ChannelId = channel.Id,
                SenderId = "other_user",
                Content = "Hello once",
                SentAt = DateTime.UtcNow
            };
            _messages.Save(msg);
            _chatState.NotifyMessageReceived(msg);

            // Assert: Subscribed once -> unread count is exactly 1, not 2+
            Assert.Equal(1, _service.GetUnreadCount(channel.Id));
            Assert.Equal(1, _service.GetNotifiedUnreadCount(channel.Id));
            Assert.Equal(1, _service.TotalUnreadCount);
        }

        [Fact]
        public async Task MarkChannelAsReadAsync_ConcurrentWithReloadUnreadCounts_ClearsAndPersistsWithoutResurrection()
        {
            // Arrange
            var channel = new ChatChannel { Id = "ch_concurrent_read", Name = "General", ChannelType = ChatChannelType.Direct };
            _channels.Save(channel);
            _chatAccessMock.Setup(c => c.GetChannelsForUser("user1")).Returns([channel]);

            var oldMsg = new ChatMessage
            {
                Id = "msg_old_1",
                ChannelId = channel.Id,
                SenderId = "other_user",
                Content = "Unread message",
                SentAt = DateTime.UtcNow.AddSeconds(-5)
            };
            _messages.Save(oldMsg);

            await _service.InitializeAsync("user1");
            Assert.Equal(1, _service.GetUnreadCount(channel.Id));
            Assert.Equal(1, _service.TotalUnreadCount);

            // Act: Interleave MarkChannelAsReadAsync with concurrent ReloadUnreadCounts calls
            var reloadTask = Task.Run(() =>
            {
                for (int i = 0; i < 50; i++)
                {
                    _service.ReloadUnreadCounts();
                }
            });
            await _service.MarkChannelAsReadAsync(channel.Id);
            await reloadTask;

            // Assert: After both complete, badge must stay cleared and read state persisted
            Assert.Equal(0, _service.GetUnreadCount(channel.Id));
            Assert.Equal(0, _service.GetNotifiedUnreadCount(channel.Id));
            Assert.Equal(0, _service.TotalUnreadCount);
            Assert.True(_readStates.GetLastReadAt("user1", channel.Id) >= oldMsg.SentAt);
        }

        [Fact]
        public async Task DisposeAsync_AndReinitialize_ClearsPushCacheAndRestoresReadTracking()
        {
            // Arrange
            var channel = new ChatChannel { Id = "ch_reinit", Name = "General", ChannelType = ChatChannelType.Direct };
            _channels.Save(channel);
            _chatAccessMock.Setup(c => c.GetChannelsForUser("user1")).Returns([channel]);

            await _service.InitializeAsync("user1");
            await _service.MarkChannelAsReadAsync(channel.Id);
            if (_service.LastBackgroundTask != null) await _service.LastBackgroundTask;

            // Act: Dispose and re-initialize (e.g., permission sync in NavMenu)
            await _service.DisposeAsync();
            await _service.InitializeAsync("user1");

            var msg = new ChatMessage
            {
                Id = "msg_after_reinit",
                ChannelId = channel.Id,
                SenderId = "other_user",
                Content = "After reinit",
                SentAt = DateTime.UtcNow.AddSeconds(1)
            };
            _messages.Save(msg);
            _chatState.NotifyMessageReceived(msg);

            Assert.Equal(1, _service.GetUnreadCount(channel.Id));

            int notifyCount = 0;
            _service.OnUnreadCountChanged += () => notifyCount++;
            await _service.MarkChannelAsReadAsync(channel.Id);

            // Assert
            Assert.Equal(0, _service.GetUnreadCount(channel.Id));
            Assert.Equal(0, _service.TotalUnreadCount);
            Assert.Equal(1, notifyCount);
        }

        [Fact]
        public async Task RevokingTeamOrChatPermission_PrunesSubscribedChannelsAndClearsUnreadBadges()
        {
            var commContext = new Mock<CommunicationContext>();
            commContext.Setup(c => c.ChatChannels).Returns(_channels);
            commContext.Setup(c => c.ChatMessages).Returns(_messages);
            commContext.Setup(c => c.ChatReadStates).Returns(_readStates);
            var hrContext = new Mock<HrContext>();
            hrContext.Setup(h => h.Employees).Returns(_employees);
            hrContext.Setup(h => h.Teams).Returns(_teams);
            var coreContext = new Mock<CoreContext>();
            coreContext.Setup(c => c.CompanyProfile).Returns(_companyProfiles);

            var realAuth = new ChatAuthorizationService(commContext.Object, hrContext.Object);
            var svc = new ChatNotificationService(
                commContext.Object, hrContext.Object,
                new Spokes_Server.Components.UI.UiNotificationPresenter(_snackbarMock.Object, _nav, new Mock<ISoundService>().Object),
                _chatState, new NotificationRecipientFilter(_readStates, _messages),
                _webPushMock.Object, realAuth, new Mock<ISoundService>().Object,
                coreContext: coreContext.Object);

            var team = new Team { Id = "team-notif", Name = "Notif Team" };
            _teams.Save(team);
            var user = new Employee { Id = "emp-notif-rev", IsActive = true, TeamId = team.Id, Permissions = [AppPermissions.Chat.Use] };
            _employees.Save(user);
            var teamChan = new ChatChannel { Id = "ch-team-notif", Name = "Team Chan", ChannelType = ChatChannelType.Team, LinkedEntityId = team.Id, AllowedTeamIds = [team.Id] };
            _channels.Save(teamChan);
            _readStates.Save(new ChatReadState { Id = $"{user.Id}_{teamChan.Id}", UserId = user.Id, ChannelId = teamChan.Id, LastReadAt = DateTime.UtcNow.AddMinutes(-10), NotificationLevel = ChatNotificationLevel.All });
            _messages.Save(new ChatMessage { Id = "m-tn-1", ChannelId = teamChan.Id, SenderId = "other", Content = "Hello", SentAt = DateTime.UtcNow });

            await svc.InitializeAsync(user.Id);
            Assert.Equal(1, svc.GetUnreadCount(teamChan.Id));
            Assert.Equal(1, svc.TotalUnreadCount);

            // Removing user from team immediately prunes channel and clears badge counts
            user.TeamId = null;
            _employees.Save(user);

            Assert.Equal(0, svc.GetUnreadCount(teamChan.Id));
            Assert.Equal(0, svc.TotalUnreadCount);

            // Subsequent message in revoked channel must not re-add unread count
            _chatState.NotifyMessageReceived(new ChatMessage { Id = "m-tn-2", ChannelId = teamChan.Id, SenderId = "other", Content = "Secret", SentAt = DateTime.UtcNow.AddSeconds(1) });
            Assert.Equal(0, svc.GetUnreadCount(teamChan.Id));
        }

        [Fact]
        public async Task OnSiloJoinRequestCreated_ShowsDedicatedJoinRequestToast_NeverModerationReportToast()
        {
            _companyProfiles.Save(new CompanyProfile { CompanyName = "Northstar Demo", Edition = "Family" });
            var silos = new SiloRepository(_persistence, _config);
            var familySilo = new Silo
            {
                Id = "silo-family",
                Name = "Family Circle",
                MemberIds = ["emp-admin-toast", "emp-mgr-toast"],
                ManagerIds = ["emp-mgr-toast"]
            };
            silos.Save(familySilo);

            var admin = new Employee
            {
                Id = "emp-admin-toast",
                FirstName = "Alex",
                LastName = "Admin",
                IsActive = true,
                IsAdmin = true,
                ModerationNotificationsEnabled = true,
                Permissions = [AppPermissions.Chat.Use]
            };
            _employees.Save(admin);

            var siloState = new Spokes_Server.Core.Services.Silos.SiloStateService();
            var presenterMock = new Mock<IUiNotificationPresenter>();
            var svc = new ChatNotificationService(
                presenterMock.Object,
                _chatState,
                _readStates,
                _messages,
                _channels,
                _employees,
                new NotificationRecipientFilter(_readStates, _messages),
                _webPushMock.Object,
                _chatAccessMock.Object,
                new Mock<ISoundService>().Object,
                companyProfiles: _companyProfiles,
                silos: silos,
                siloState: siloState);

            await svc.InitializeAsync(admin.Id, []);

            // 1. Server-wide join request (SiloId == null) resolves CompanyName, never calls ShowModerationAlert
            siloState.NotifyJoinRequestCreated(new SiloJoinRequest
            {
                Id = "req-server-1",
                SiloId = null,
                OpenIdAccountId = "oidc-1",
                DisplayName = "Jamie Guest",
                Email = "jamie@northstar.test",
                Status = SiloJoinRequestStatus.Pending
            });

            presenterMock.Verify(
                p => p.ShowJoinRequestAlert("Jamie Guest", "Northstar Demo", null),
                Times.Once);
            presenterMock.Verify(
                p => p.ShowModerationAlert(It.IsAny<string>(), It.IsAny<string>()),
                Times.Never);

            // 2. Silo-scoped join request passes the silo name and silo ID
            siloState.NotifyJoinRequestCreated(new SiloJoinRequest
            {
                Id = "req-silo-1",
                SiloId = familySilo.Id,
                OpenIdAccountId = "oidc-2",
                DisplayName = "Taylor Visitor",
                Email = "taylor@northstar.test",
                Status = SiloJoinRequestStatus.Pending
            });

            presenterMock.Verify(
                p => p.ShowJoinRequestAlert("Taylor Visitor", "Family Circle", familySilo.Id),
                Times.Once);

            // 3. UiNotificationPresenter formats clean copy (no "reported a message for:") and navigates to ?tab=requests
            string? capturedMessage = null;
            Severity? capturedSeverity = null;
            Action<SnackbarOptions>? capturedConfigure = null;
            var snackbarMock = new Mock<ISnackbar>();
            snackbarMock
                .Setup(s => s.Add(It.IsAny<string>(), It.IsAny<Severity>(), It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()))
                .Callback<string, Severity, Action<SnackbarOptions>, string>((msg, sev, cfg, _) =>
                {
                    capturedMessage = msg;
                    capturedSeverity = sev;
                    capturedConfigure = cfg;
                });

            var nav = new MockNavigationManager();
            var realPresenter = new Spokes_Server.Components.UI.UiNotificationPresenter(snackbarMock.Object, nav, new Mock<ISoundService>().Object);
            realPresenter.ShowJoinRequestAlert("Jamie Guest", "Northstar Demo", null);

            Assert.Equal("Jamie Guest requested to join Northstar Demo", capturedMessage);
            Assert.DoesNotContain("reported a message", capturedMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Severity.Info, capturedSeverity);
            var opts = new SnackbarOptions(Severity.Info, new SnackbarConfiguration());
            capturedConfigure!(opts);
            await opts.OnClick!(null!);
            Assert.Equal("/admin/moderation?tab=requests", nav.LastNavigatedUri);

            realPresenter.ShowJoinRequestAlert("Taylor Visitor", "Family Circle", "silo-family");
            var siloOpts = new SnackbarOptions(Severity.Info, new SnackbarConfiguration());
            capturedConfigure!(siloOpts);
            await siloOpts.OnClick!(null!);
            Assert.Equal("/admin/moderation?tab=requests&silo=silo-family", nav.LastNavigatedUri);

            await svc.DisposeAsync();
        }

        [Fact]
        public async Task OnSiloCreationRequestCreated_NotifiesAuthorizedAdminsOnly_AndNavigatesToSilosTab()
        {
            var admin = new Employee
            {
                Id = "emp-admin-sc",
                FirstName = "Alex",
                LastName = "Admin",
                IsActive = true,
                IsAdmin = true,
                ModerationNotificationsEnabled = true,
                Permissions = [AppPermissions.Chat.Use]
            };
            var regularMember = new Employee
            {
                Id = "emp-member-sc",
                FirstName = "Sam",
                LastName = "Member",
                IsActive = true,
                IsAdmin = false,
                ModerationNotificationsEnabled = true,
                Permissions = [AppPermissions.Chat.Use]
            };
            _employees.Save(admin);
            _employees.Save(regularMember);

            var siloState = new Spokes_Server.Core.Services.Silos.SiloStateService();
            var adminPresenter = new Mock<IUiNotificationPresenter>();
            var memberPresenter = new Mock<IUiNotificationPresenter>();

            var adminSvc = new ChatNotificationService(
                adminPresenter.Object, _chatState, _readStates, _messages, _channels, _employees,
                new NotificationRecipientFilter(_readStates, _messages), _webPushMock.Object, _chatAccessMock.Object,
                new Mock<ISoundService>().Object, companyProfiles: _companyProfiles, siloState: siloState);
            var memberSvc = new ChatNotificationService(
                memberPresenter.Object, _chatState, _readStates, _messages, _channels, _employees,
                new NotificationRecipientFilter(_readStates, _messages), _webPushMock.Object, _chatAccessMock.Object,
                new Mock<ISoundService>().Object, companyProfiles: _companyProfiles, siloState: siloState);

            await adminSvc.InitializeAsync(admin.Id, []);
            await memberSvc.InitializeAsync(regularMember.Id, []);

            siloState.NotifySiloCreationRequestCreated(new SiloCreationRequest
            {
                Id = "sc-1",
                RequesterEmployeeId = regularMember.Id,
                RequesterDisplayName = "Sam Member",
                RequestedName = "Book Club",
                Status = SiloCreationRequestStatus.Pending
            });

            adminPresenter.Verify(p => p.ShowSiloCreationRequestAlert("Sam Member", "Book Club"), Times.Once);
            memberPresenter.Verify(p => p.ShowSiloCreationRequestAlert(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            // Verify real presenter copy and ?tab=silos destination
            string? capturedMessage = null;
            Action<SnackbarOptions>? capturedConfigure = null;
            var snackbarMock = new Mock<ISnackbar>();
            snackbarMock
                .Setup(s => s.Add(It.IsAny<string>(), It.IsAny<Severity>(), It.IsAny<Action<SnackbarOptions>>(), It.IsAny<string>()))
                .Callback<string, Severity, Action<SnackbarOptions>, string>((msg, _, cfg, _) =>
                {
                    capturedMessage = msg;
                    capturedConfigure = cfg;
                });

            var nav = new MockNavigationManager();
            var realPresenter = new Spokes_Server.Components.UI.UiNotificationPresenter(snackbarMock.Object, nav, new Mock<ISoundService>().Object);
            realPresenter.ShowSiloCreationRequestAlert("Sam Member", "Book Club");

            Assert.Equal("Sam Member requested to create a new silo: Book Club", capturedMessage);
            var opts = new SnackbarOptions(Severity.Info, new SnackbarConfiguration());
            capturedConfigure!(opts);
            await opts.OnClick!(null!);
            Assert.Equal("/admin/moderation?tab=silos", nav.LastNavigatedUri);

            await adminSvc.DisposeAsync();
            await memberSvc.DisposeAsync();
        }
    }

