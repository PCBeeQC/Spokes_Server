using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Tests.Helpers;

namespace Spokes_Server.Tests.Core.Services.Communication.Presence;

public class PresenceStateServiceTests : IDisposable
{
    private readonly string _testDir;
    private readonly DiskPersistenceService _persistence;
    private readonly DeviceSessionRepository _sessionRepo;
    private readonly EmployeeRepository _employeeRepo;
    private readonly Database _db;
    private readonly VoiceStateService _voiceState;
    private readonly PresenceStateService _service;

    public PresenceStateServiceTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "Spokes_PresenceTest_" + Guid.NewGuid());
        Directory.CreateDirectory(_testDir);

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var mockLogger = new Mock<ILogger<DiskPersistenceService>>();
        _persistence = new DiskPersistenceService(mockLogger.Object);

        _sessionRepo = new DeviceSessionRepository(_persistence, mockConfig.Object);
        _employeeRepo = new EmployeeRepository(_persistence, mockConfig.Object);

        _db = TestDatabaseFactory.Create(_sessionRepo, _employeeRepo);
        _voiceState = new VoiceStateService();
        _service = new PresenceStateService(_voiceState, _db.CoreContext, _db.HrContext);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }

    private void Register(string userId, string? subscriptionId, string deviceType, bool hasPushEnabled = false, string? sessionId = null, bool isFocused = false)
    {
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = userId,
            SubscriptionId = subscriptionId,
            DeviceType = deviceType,
            HasPushEnabled = hasPushEnabled,
            SessionId = sessionId,
            IsFocused = isFocused
        });
    }

    [Fact]
    public void InitializeFromSessions_PopulatesLastSeen_ResolvesMaxTimestamp()
    {
        var now = DateTime.UtcNow;
        var sessions = new List<DeviceSession>
        {
            // User 1 has two Desktop sessions and one Mobile session
            new() { Id = "s1", EmployeeId = "user-1", DeviceType = "Desktop", LastSeenAt = now.AddHours(-2) },
            new() { Id = "s2", EmployeeId = "user-1", DeviceType = "Desktop", LastSeenAt = now.AddHours(-1) },
            new() { Id = "s3", EmployeeId = "user-1", DeviceType = "Mobile", LastSeenAt = now.AddMinutes(-30) },

            // User 2 has one Desktop session
            new() { Id = "s4", EmployeeId = "user-2", DeviceType = "Desktop", LastSeenAt = now.AddDays(-1) }
        };

        _service.InitializeFromSessions(sessions);

        // User 1 overall last seen should be the latest across all devices (Mobile: 30 mins ago)
        Assert.Equal(now.AddMinutes(-30), _service.GetLastSeen("user-1"));

        // User 1 Desktop last seen should be the latest desktop session (1 hour ago)
        Assert.Equal(now.AddHours(-1), _service.GetLastSeenOnDesktop("user-1"));

        // User 2 overall last seen should be 1 day ago
        Assert.Equal(now.AddDays(-1), _service.GetLastSeen("user-2"));

        // User 3 has no sessions -> null
        Assert.Null(_service.GetLastSeen("user-3"));
    }

    [Fact]
    public void FormatLastSeen_ReturnsCleanAndAccurateStrings()
    {
        var now = DateTime.UtcNow;

        Assert.Equal("Offline", PresenceStateService.FormatLastSeen(null));
        Assert.Equal("Offline", PresenceStateService.FormatLastSeen(default(DateTime)));

        Assert.Equal("Last seen just now", PresenceStateService.FormatLastSeen(now.AddSeconds(-15)));
        Assert.Equal("Last seen 1 minute ago", PresenceStateService.FormatLastSeen(now.AddMinutes(-1)));
        Assert.Equal("Last seen 25 minutes ago", PresenceStateService.FormatLastSeen(now.AddMinutes(-25)));
        Assert.Equal("Last seen 1 hour ago", PresenceStateService.FormatLastSeen(now.AddHours(-1)));
        Assert.Equal("Last seen 4 hours ago", PresenceStateService.FormatLastSeen(now.AddHours(-4)));
        Assert.Equal("Last seen yesterday", PresenceStateService.FormatLastSeen(now.AddHours(-30)));
        Assert.Equal("Last seen 3 days ago", PresenceStateService.FormatLastSeen(now.AddDays(-3)));

        var currentYearDate = new DateTime(DateTime.Now.Year, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        if (DateTime.UtcNow - currentYearDate > TimeSpan.FromDays(7))
        {
            Assert.Equal($"Last seen {currentYearDate.ToLocalTime():MMM d}", PresenceStateService.FormatLastSeen(currentYearDate));
        }

        var pastYearDate = new DateTime(2020, 5, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal($"Last seen {pastYearDate.ToLocalTime():MMM d, yyyy}", PresenceStateService.FormatLastSeen(pastYearDate));
    }

    [Fact]
    public void RemoveConnection_TouchesSessionInDatabase()
    {
        var session = new DeviceSession
        {
            Id = "session-test-1",
            EmployeeId = "user-1",
            DeviceType = "Desktop",
            LastSeenAt = DateTime.UtcNow.AddMinutes(-10)
        };
        _sessionRepo.Save(session);

        Register("user-1", "sub-1", "Desktop", false, "session-test-1", true);
        _service.RemoveConnection("sub-1");

        var updated = _sessionRepo.GetById("session-test-1");
        Assert.NotNull(updated);
        Assert.True(updated.LastSeenAt > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void RemoveConnection_ThrottlesSessionTouchWithinOneMinute()
    {
        var recentTime = DateTime.UtcNow.AddSeconds(-20);
        var session = new DeviceSession
        {
            Id = "session-test-2",
            EmployeeId = "user-1",
            DeviceType = "Desktop",
            LastSeenAt = recentTime
        };
        _sessionRepo.Save(session);

        Register("user-1", "sub-2", "Desktop", false, "session-test-2", true);
        _service.RemoveConnection("sub-2");

        var updated = _sessionRepo.GetById("session-test-2");
        Assert.NotNull(updated);
        Assert.Equal(recentTime, updated.LastSeenAt);
    }

    [Fact]
    public void FlushActiveSessionsToDatabase_SavesAllActiveSessions()
    {
        var session1 = new DeviceSession
        {
            Id = "s-active-1",
            EmployeeId = "user-1",
            LastSeenAt = DateTime.UtcNow.AddHours(-1)
        };
        var session2 = new DeviceSession
        {
            Id = "s-active-2",
            EmployeeId = "user-2",
            LastSeenAt = DateTime.UtcNow.AddHours(-2)
        };
        _sessionRepo.Save(session1);
        _sessionRepo.Save(session2);

        Register("user-1", "sub-1", "Desktop", false, "s-active-1", true);
        Register("user-2", "sub-2", "Desktop", false, "s-active-2", true);

        _service.FlushActiveSessionsToDatabase();

        var updated1 = _sessionRepo.GetById("s-active-1");
        var updated2 = _sessionRepo.GetById("s-active-2");

        Assert.True(updated1!.LastSeenAt > DateTime.UtcNow.AddMinutes(-1));
        Assert.True(updated2!.LastSeenAt > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void PingDeviceActive_UpdatesBothGeneralAndPushLastSeen()
    {
        var now = DateTime.UtcNow;
        var session = new DeviceSession
        {
            Id = "session-idle-1",
            EmployeeId = "user-idle",
            DeviceType = "Desktop",
            LastSeenAt = now.AddMinutes(-10),
            PushEnabled = true,
            PushEndpoint = "https://push.example.com/endpoint"
        };
        _sessionRepo.Save(session);

        Register("user-idle", "sub-idle-1", "Desktop", hasPushEnabled: true, sessionId: "session-idle-1", isFocused: false);

        // Call PingDeviceActive (simulating idle detector active heartbeat)
        _service.PingDeviceActive("sub-idle-1");

        var desktopLastSeen = _service.GetLastSeenOnDesktop("user-idle");

        Assert.NotNull(desktopLastSeen);
        Assert.True(desktopLastSeen.Value > now.AddSeconds(-2));
    }

    // RegisterConnection
    [Fact]
    public void RegisterConnection_NullSubscription_DoesNothing()
    {
        Register("user1", null, "Desktop");
        Assert.False(_service.HasActiveDesktopConnection("user1"));
    }

    // SetConnectionFocus
    [Fact]
    public void SetConnectionFocus_ExistingSub_UpdatesFocus()
    {
        Register("user1", "sub1", "Desktop", false, null, false);
        _service.SetConnectionFocus("user1", "sub1", true);
        Assert.True(_service.IsUserFocused("user1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sub2")]
    public void SetConnectionFocus_InvalidOrMissingSub_DoesNothing(string? subId)
    {
        Register("user1", "sub1", "Desktop", false, null, false);
        _service.SetConnectionFocus("user1", subId, true);
        Assert.False(_service.IsUserFocused("user1"));
    }

    // SetConnectionFocusBySubscription
    [Fact]
    public void SetConnectionFocusBySubscription_ValidSub_UpdatesFocus()
    {
        Register("user1", "sub1", "Desktop", false, null, false);
        _service.SetConnectionFocusBySubscription("sub1", true);
        Assert.True(_service.IsUserFocused("user1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sub2")]
    public void SetConnectionFocusBySubscription_InvalidOrMissingSub_DoesNothing(string? subId)
    {
        Register("user1", "sub1", "Desktop", false, null, false);
        _service.SetConnectionFocusBySubscription(subId, true);
        Assert.False(_service.IsUserFocused("user1"));
    }

    // UpdatePushEnabledState
    [Fact]
    public void UpdatePushEnabledState_EnablesPush_UpdatesConnectionFlagAndLastSeen()
    {
        Register("user1", "sub1", "Desktop", false);
        _service.UpdatePushEnabledState("sub1", true);
        Assert.True(_service.GetActiveConnections().Single().HasPushEnabled);
        Assert.NotNull(_service.GetLastSeenOnDesktop("user1"));
    }

    [Fact]
    public void UpdatePushEnabledState_DisablesPush_RemainsFalse()
    {
        Register("user1", "sub1", "Desktop", true);
        _service.UpdatePushEnabledState("sub1", false);
        Assert.False(_service.GetActiveConnections().Single().HasPushEnabled);
    }

    [Fact]
    public void UpdatePushEnabledState_InvalidSub_DoesNothing()
    {
        _service.UpdatePushEnabledState("sub1", true);
        Assert.Null(_service.GetLastSeenOnDesktop("user1"));
    }

    // IsUserFocused
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void IsUserFocused_EvaluatesConnectionFocusState(bool hasConnection, bool isFocused, bool expected)
    {
        if (hasConnection) Register("user1", "sub1", "Desktop", false, null, isFocused);
        Assert.Equal(expected, _service.IsUserFocused("user1"));
    }

    // IsUserAwayFromDesktop & IsGloballyAway
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsUserAwayFromDesktop_And_IsGloballyAway_ReturnFalse_WhenNoConnectionOrFocused(bool hasFocusedDesktop)
    {
        if (hasFocusedDesktop) Register("user1", "sub1", "Desktop", false, null, true);
        Assert.False(_service.IsUserAwayFromDesktop("user1"));
        Assert.False(_service.IsGloballyAway("user1"));
    }

    // HasActiveConnection
    [Theory]
    [InlineData("Desktop", false, true)]
    [InlineData("Mobile", true, true)]
    [InlineData("Mobile", false, false)]
    [InlineData(null, false, false)]
    public void HasActiveConnection_EvaluatesDeviceAndFocus(string? deviceType, bool isFocused, bool expected)
    {
        if (deviceType != null) Register("user1", "sub1", deviceType, false, null, isFocused);
        Assert.Equal(expected, _service.HasActiveConnection("user1"));
    }

    // HasActiveDesktopConnection
    [Theory]
    [InlineData("Desktop", true)]
    [InlineData("Mobile", false)]
    [InlineData(null, false)]
    public void HasActiveDesktopConnection_EvaluatesDeviceType(string? deviceType, bool expected)
    {
        if (deviceType != null) Register("user1", "sub1", deviceType, false);
        Assert.Equal(expected, _service.HasActiveDesktopConnection("user1"));
    }

    // GetLastSeenOnDesktop
    [Fact]
    public void GetLastSeenOnDesktop_DesktopExists_ReturnsValue()
    {
        Register("user1", "sub1", "Desktop", false);
        Assert.NotNull(_service.GetLastSeenOnDesktop("user1"));
    }

    [Fact]
    public void GetLastSeenOnDesktop_NoDesktop_ReturnsNull()
    {
        Register("user1", "sub1", "Mobile", false);
        Assert.Null(_service.GetLastSeenOnDesktop("user1"));
    }

    // PingUserActive
    [Fact]
    public void PingUserActive_WithConnections_UpdatesLastSeen()
    {
        Register("user1", "sub1", "Desktop", false);
        _service.PingUserActive("user1");
        Assert.NotNull(_service.GetLastSeen("user1"));
    }

    [Fact]
    public void PingUserActive_NoConnections_UpdatesUnknownDevice()
    {
        _service.PingUserActive("user1");
        Assert.NotNull(_service.GetLastSeen("user1"));
    }

    [Fact]
    public void PingUserActive_UpdatesSession()
    {
        var session = new DeviceSession { Id = "session1", EmployeeId = "user1", LastSeenAt = DateTime.UtcNow.AddMinutes(-10) };
        _sessionRepo.Save(session);
        Register("user1", "sub1", "Desktop", false, "session1");
        
        _service.PingUserActive("user1");
        
        var updated = _sessionRepo.GetById("session1");
        Assert.True(updated!.LastSeenAt > DateTime.UtcNow.AddMinutes(-1));
    }

    // GetOnlineSessions
    [Fact]
    public void GetOnlineSessions_ReturnsDistinctSessionIds()
    {
        Register("user1", "sub1", "Desktop", false, "session1");
        Register("user1", "sub2", "Mobile", false, "session1");
        Register("user2", "sub3", "Desktop", false, "session2");
        
        var sessions = _service.GetOnlineSessions().ToList();
        Assert.Equal(2, sessions.Count);
        Assert.Contains("session1", sessions);
        Assert.Contains("session2", sessions);
    }

    [Fact]
    public void GetOnlineSessions_NoSessions_ReturnsEmpty()
    {
        Assert.Empty(_service.GetOnlineSessions());
    }

    [Fact]
    public void GetOnlineSessions_IgnoresNullSessionIds()
    {
        Register("user1", "sub1", "Desktop", false, null);
        Assert.Empty(_service.GetOnlineSessions());
    }

    // ShouldSuppressMobilePush (1-minute delayed mobile push check: suppresses only if user refocused Spokes)
    [Theory]
    [InlineData("Desktop", true, true)]
    [InlineData("Desktop", false, false)]
    [InlineData("Mobile", false, false)]
    public void ShouldSuppressMobilePush_EvaluatesDeviceAndFocus(string deviceType, bool isFocused, bool expected)
    {
        Register("user1", "sub1", deviceType, hasPushEnabled: true, isFocused: isFocused);
        Assert.Equal(expected, _service.ShouldSuppressMobilePush("user1"));
    }

    // DetermineNotificationTier
    [Theory]
    [InlineData(true, true, PresenceTier.None)]
    [InlineData(false, true, PresenceTier.None)]
    [InlineData(true, false, PresenceTier.DesktopOnly)]
    [InlineData(false, false, PresenceTier.DesktopOnly)]
    public void DetermineNotificationTier_ActiveDesktop_EvaluatesFocusRegardlessOfPushEnabled(bool hasPushEnabled, bool isFocused, PresenceTier expectedTier)
    {
        Register("user1", "sub1", "Desktop", hasPushEnabled: hasPushEnabled, sessionId: null, isFocused: isFocused);
        Assert.Equal(expectedTier, _service.DetermineNotificationTier("user1"));
    }

    [Fact]
    public void DetermineNotificationTier_DesktopAwayAfterFiveMinutes_ReturnsAllForImmediateMobilePush()
    {
        Register("user1", "sub1", "Desktop", hasPushEnabled: true, sessionId: null, isFocused: false);
        _service.SetConnectionLastInteraction("sub1", DateTime.UtcNow.AddMinutes(-6));

        Assert.True(_service.IsUserAwayFromDesktop("user1"));
        Assert.True(_service.IsGloballyAway("user1"));
        Assert.Equal(PresenceTier.All, _service.DetermineNotificationTier("user1"));
    }

    [Fact]
    public void DetermineNotificationTier_DesktopExplicitlyIdle_ReturnsAllImmediately()
    {
        Register("user1", "sub1", "Desktop", hasPushEnabled: true, sessionId: null, isFocused: true);
        _service.SetConnectionPresenceState("sub1", ConnectionPresenceState.Idle);

        Assert.False(_service.IsUserFocused("user1"));
        Assert.True(_service.IsUserAwayFromDesktop("user1"));
        Assert.Equal(PresenceTier.All, _service.DetermineNotificationTier("user1"));
    }

    [Fact]
    public void DetermineNotificationTier_DesktopExplicitlyOfflineInvisible_TreatsAsOfflineAndReturnsAll()
    {
        Register("user1", "sub1", "Desktop", hasPushEnabled: true, sessionId: null, isFocused: true);
        _service.SetConnectionPresenceState("sub1", ConnectionPresenceState.Offline);

        Assert.False(_service.HasActiveConnection("user1"));
        Assert.False(_service.HasActiveDesktopConnection("user1"));
        Assert.False(_service.IsGloballyAway("user1"));
        Assert.Equal(PresenceTier.All, _service.DetermineNotificationTier("user1"));
    }

    [Fact]
    public void DetermineNotificationTier_Offline_ReturnsAll()
    {
        Assert.Equal(PresenceTier.All, _service.DetermineNotificationTier("user1"));
    }

    [Fact]
    public void IsOnlineOnCapacitorMobile_ReturnsTrueOnlyWhenFocusedCapacitorApp()
    {
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-mob",
            SubscriptionId = "sub-cap",
            DeviceType = "Mobile",
            IsCapacitorApp = true,
            IsFocused = true
        });

        Assert.True(_service.IsOnlineOnCapacitorMobile("user-mob"));

        // Backgrounding mobile app sets IsFocused = false -> no longer online on mobile
        _service.SetConnectionFocus("user-mob", "sub-cap", false);
        Assert.False(_service.IsOnlineOnCapacitorMobile("user-mob"));
    }

    [Fact]
    public void SweepStaleConnections_FiresPresenceChangedWhenCrossingFiveMinuteThreshold()
    {
        Register("user-stale", "sub-stale", "Desktop", hasPushEnabled: true, isFocused: false);
        _service.SetConnectionLastInteraction("sub-stale", DateTime.UtcNow.AddMinutes(-6));

        string? notifiedUser = null;
        _service.OnUserPresenceChanged += u => notifiedUser = u;

        _service.SweepStaleConnections();

        Assert.Equal("user-stale", notifiedUser);
        Assert.True(_service.IsGloballyAway("user-stale"));
    }

    [Fact]
    public void VoiceChannelJoinAndLeave_FiresPresenceChangedAndPreventsGlobalAway()
    {
        Register("user-voice", "sub-voice", "Desktop", hasPushEnabled: false, isFocused: false);
        _service.SetConnectionLastInteraction("sub-voice", DateTime.UtcNow.AddMinutes(-10));
        Assert.True(_service.IsGloballyAway("user-voice"));

        int eventCount = 0;
        _service.OnUserPresenceChanged += u => { if (u == "user-voice") eventCount++; };

        _voiceState.NotifyVoiceMemberJoined("vc-1", "user-voice");
        Assert.Equal(1, eventCount);
        Assert.False(_service.IsGloballyAway("user-voice"));

        _voiceState.NotifyVoiceMemberLeft("vc-1", "user-voice");
        Assert.Equal(2, eventCount);
        Assert.True(_service.IsGloballyAway("user-voice"));
    }

    [Fact]
    public void VoiceChannelActiveOnMobile_PreventsIdleTransitionAndKeepsNotificationTierNone()
    {
        Register("user-mobile-voice", "sub-mob-voice", "Mobile", hasPushEnabled: true, isFocused: true);
        _voiceState.NotifyVoiceMemberJoined("vc-mobile", "user-mobile-voice");

        // Simulate > 5 minutes in a voice call without touching the mobile screen
        _service.SetConnectionLastInteraction("sub-mob-voice", DateTime.UtcNow.AddMinutes(-10));
        _service.SweepStaleConnections();
        _service.SetConnectionPresenceState("sub-mob-voice", ConnectionPresenceState.Idle);

        Assert.True(_service.IsUserInVoiceCall("user-mobile-voice"));
        Assert.True(_service.IsUserFocused("user-mobile-voice"));
        Assert.True(_service.IsConnectionActivelyViewed("sub-mob-voice"));
        Assert.Equal(PresenceTier.None, _service.DetermineNotificationTier("user-mobile-voice"));
    }

    [Fact]
    public void UnfocusAndRemoveConnection_DoNotResetLastInteractionOnIdleConnection()
    {
        Register("user-idle-preserve", "sub-idle", "Desktop", hasPushEnabled: true, isFocused: true);
        var sixMinsAgo = DateTime.UtcNow.AddMinutes(-6);
        _service.SetConnectionLastInteraction("sub-idle", sixMinsAgo);

        // Unfocusing the connection must NOT reset LastInteractionUtc to now
        _service.SetConnectionFocus("user-idle-preserve", "sub-idle", false);
        Assert.True(_service.IsUserAwayFromDesktop("user-idle-preserve"));
    }

    [Fact]
    public void RegisterConnection_WithOptionsObject_RegistersActiveConnection()
    {
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-options",
            SubscriptionId = "sub-options",
            DeviceType = "Desktop",
            HasPushEnabled = true,
            IsCapacitorApp = false,
            SessionId = "session-opt",
            IsFocused = true
        });

        var connections = _service.GetUserConnections("user-options").ToList();
        Assert.Single(connections);
        Assert.Equal("Desktop", connections[0].DeviceType);
        Assert.Equal("session-opt", connections[0].SessionId);
        Assert.True(connections[0].HasPushEnabled);
        Assert.True(connections[0].IsFocused);
    }

    [Fact]
    public void RegisterConnection_MobileSessionReload_EvictsPreviousGhostConnectionAndAllowsImmediateUnfocus()
    {
        // First circuit on mobile session (e.g. before unlock/reload)
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-mobile",
            SubscriptionId = "sub-mobile-old",
            DeviceType = "Mobile",
            HasPushEnabled = true,
            IsCapacitorApp = true,
            SessionId = "session-mobile-1",
            IsFocused = true
        });

        // Mobile client reloads/reconnects on unlock with a new SubscriptionId for the same SessionId
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-mobile",
            SubscriptionId = "sub-mobile-new",
            DeviceType = "Mobile",
            HasPushEnabled = true,
            IsCapacitorApp = true,
            SessionId = "session-mobile-1",
            IsFocused = true
        });

        var connections = _service.GetUserConnections("user-mobile").ToList();
        Assert.Single(connections);
        Assert.False(_service.IsConnectionActivelyViewed("sub-mobile-old"));
        Assert.True(_service.IsConnectionActivelyViewed("sub-mobile-new"));

        // User locks phone -> new subscription unfocuses via /spokesapi/presence/unfocus
        _service.SetConnectionFocusBySubscription("sub-mobile-new", false);

        // Because the ghost connection was evicted, user is immediately unfocused and receives push notifications
        Assert.False(_service.IsUserFocused("user-mobile"));
        Assert.Equal(PresenceTier.All, _service.DetermineNotificationTier("user-mobile"));
    }

    [Fact]
    public void RegisterConnection_DesktopMultiTabSameSession_PreservesMultipleConnections()
    {
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-desktop",
            SubscriptionId = "sub-tab-1",
            DeviceType = "Desktop",
            HasPushEnabled = true,
            IsCapacitorApp = false,
            SessionId = "session-desktop-1",
            IsFocused = true
        });

        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-desktop",
            SubscriptionId = "sub-tab-2",
            DeviceType = "Desktop",
            HasPushEnabled = true,
            IsCapacitorApp = false,
            SessionId = "session-desktop-1",
            IsFocused = false
        });

        var connections = _service.GetUserConnections("user-desktop").ToList();
        Assert.Equal(2, connections.Count);
        Assert.True(_service.IsUserFocused("user-desktop"));
    }

    [Fact]
    public void IsUserAwayFromDesktop_DesktopIdleAndMobileFocused_ReturnsTrue()
    {
        // Desktop is registered and marked Idle (Away)
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-multi",
            SubscriptionId = "sub-desk",
            DeviceType = "Desktop",
            IsCapacitorApp = false,
            IsFocused = false
        });
        _service.SetConnectionPresenceState("sub-desk", ConnectionPresenceState.Idle);

        // Mobile is registered and focused (user using phone)
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-multi",
            SubscriptionId = "sub-mob",
            DeviceType = "Mobile",
            IsCapacitorApp = true,
            IsFocused = true
        });

        // Mobile focus must NOT prevent desktop from being evaluated as away
        Assert.True(_service.IsUserFocused("user-multi"));
        Assert.False(_service.IsUserFocusedOnDesktop("user-multi"));
        Assert.True(_service.IsUserAwayFromDesktop("user-multi"));
    }

    [Fact]
    public void GetUserPresenceBadge_DesktopIdleAndMobileActive_ReturnsOnlineMobile()
    {
        // PC is away
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-pc-away",
            SubscriptionId = "sub-desk-idle",
            DeviceType = "Desktop",
            IsCapacitorApp = false,
            IsFocused = false
        });
        _service.SetConnectionPresenceState("sub-desk-idle", ConnectionPresenceState.Idle);

        // User logs in on mobile
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-pc-away",
            SubscriptionId = "sub-mob-active",
            DeviceType = "Mobile",
            IsCapacitorApp = true,
            IsFocused = true
        });

        Assert.Equal(UserPresenceBadge.OnlineMobile, _service.GetUserPresenceBadge("user-pc-away"));
    }

    [Fact]
    public void GetUserPresenceBadge_BothDesktopAndMobileActive_PrefersDesktop()
    {
        // Both desktop and mobile active -> Desktop green dot takes precedence
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-dual",
            SubscriptionId = "sub-desk-act",
            DeviceType = "Desktop",
            IsCapacitorApp = false,
            IsFocused = true
        });
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-dual",
            SubscriptionId = "sub-mob-act",
            DeviceType = "Mobile",
            IsCapacitorApp = true,
            IsFocused = true
        });

        Assert.Equal(UserPresenceBadge.OnlineDesktop, _service.GetUserPresenceBadge("user-dual"));
    }

    [Fact]
    public void GetUserPresenceBadge_DesktopAwayAndMobileBackgrounded_ReturnsAway()
    {
        // Desktop is idle
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-away-bg",
            SubscriptionId = "sub-desk-id",
            DeviceType = "Desktop",
            IsCapacitorApp = false,
            IsFocused = false
        });
        _service.SetConnectionPresenceState("sub-desk-id", ConnectionPresenceState.Idle);

        // Mobile is backgrounded
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-away-bg",
            SubscriptionId = "sub-mob-bg",
            DeviceType = "Mobile",
            IsCapacitorApp = true,
            IsFocused = false
        });

        Assert.Equal(UserPresenceBadge.Away, _service.GetUserPresenceBadge("user-away-bg"));
    }

    [Fact]
    public void GetUserPresenceBadge_MobileBrowserOnly_ReturnsOnlineMobile()
    {
        // Non-Capacitor mobile browser
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-web-mob",
            SubscriptionId = "sub-web-mob",
            DeviceType = "Mobile",
            IsCapacitorApp = false,
            IsFocused = true
        });

        Assert.Equal(UserPresenceBadge.OnlineMobile, _service.GetUserPresenceBadge("user-web-mob"));
    }

    [Fact]
    public void GetUserPresenceBadge_NoConnections_ReturnsOffline()
    {
        Assert.Equal(UserPresenceBadge.Offline, _service.GetUserPresenceBadge("user-offline"));
    }

    [Fact]
    public void GetFocusedSessionIds_ReturnsOnlyFocusedNonIdleSessionIds()
    {
        Register("user-multi", "sub-focused-1", "Mobile", hasPushEnabled: true, sessionId: "sess-focused", isFocused: true);
        Register("user-multi", "sub-unfocused-2", "Mobile", hasPushEnabled: true, sessionId: "sess-unfocused", isFocused: false);
        Register("user-multi", "sub-idle-3", "Desktop", hasPushEnabled: true, sessionId: "sess-idle", isFocused: true);
        _service.SetConnectionPresenceState("sub-idle-3", ConnectionPresenceState.Idle);

        var focusedSessions = _service.GetFocusedSessionIds("user-multi");

        Assert.Single(focusedSessions);
        Assert.Contains("sess-focused", focusedSessions);
        Assert.DoesNotContain("sess-unfocused", focusedSessions);
        Assert.DoesNotContain("sess-idle", focusedSessions);
        Assert.Empty(_service.GetFocusedSessionIds("non-existent-user"));
    }

    [Fact]
    public void RegisterConnection_WithPreserveExistingActivity_UpdatesMetadataWithoutClobberingLiveFocus()
    {
        // Initial registration before initLayout completes
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-meta",
            SubscriptionId = "sub-meta",
            DeviceType = DeviceType.Desktop,
            HasPushEnabled = false,
            IsFocused = false
        });

        // Live focus event arrives while initLayout is in flight
        _service.SetConnectionFocus("user-meta", "sub-meta", true);
        Assert.True(_service.IsConnectionActivelyViewed("sub-meta"));

        // Stale initLayout completes with IsFocused = false, updating metadata with PreserveExistingActivity = true
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-meta",
            SubscriptionId = "sub-meta",
            DeviceType = DeviceType.Mobile,
            HasPushEnabled = true,
            IsCapacitorApp = true,
            IsFocused = false,
            PreserveExistingActivity = true
        });

        Assert.True(_service.IsConnectionActivelyViewed("sub-meta"));
        var conn = Assert.Single(_service.GetUserConnections("user-meta"));
        Assert.Equal(DeviceType.Mobile, conn.DeviceType);
        Assert.True(conn.HasPushEnabled);
        Assert.True(conn.IsCapacitorApp);
        Assert.True(conn.IsFocused);

        // Reverse: out-of-band unfocus arrives, metadata update with IsFocused = true must not resurrect focus
        _service.SetConnectionFocus("user-meta", "sub-meta", false);
        _service.RegisterConnection(new ConnectionRegistrationOptions
        {
            UserId = "user-meta",
            SubscriptionId = "sub-meta",
            DeviceType = DeviceType.Mobile,
            HasPushEnabled = true,
            IsCapacitorApp = true,
            IsFocused = true,
            PreserveExistingActivity = true
        });

        Assert.False(_service.IsConnectionActivelyViewed("sub-meta"));
    }

    [Fact]
    public void PresenceNotifications_SuppressedWhenBadgeUnchanged_AndDuplicateSequenceIgnored_WhileRealTransitionsEmitOnce()
    {
        int notifyCount = 0;
        _service.OnUserPresenceChanged += u =>
        {
            if (u == "user-storm") notifyCount++;
        };

        // 1. Offline -> OnlineDesktop emits once
        Register("user-storm", "sub-1", DeviceType.Desktop, hasPushEnabled: false, isFocused: true);
        Assert.Equal(1, notifyCount);

        // 2. Heartbeat pings, navigation pings, focus changes that keep OnlineDesktop, and Active->Active must NOT broadcast
        _service.PingDeviceActive("sub-1");
        _service.PingUserActive("user-storm");
        _service.SetConnectionFocus("user-storm", "sub-1", false, sequence: 10);
        _service.SetConnectionFocus("user-storm", "sub-1", true, sequence: 11);
        Assert.True(_service.SetConnectionPresenceState("sub-1", ConnectionPresenceState.Active, sequence: 12));
        // Duplicate HTTP + WS delivery with identical sequence & state is rejected
        Assert.False(_service.SetConnectionPresenceState("sub-1", ConnectionPresenceState.Active, sequence: 12));
        Assert.Equal(1, notifyCount);

        // 3. Real transition: OnlineDesktop -> Away emits once, duplicate same-seq Idle is ignored
        Assert.True(_service.SetConnectionPresenceState("sub-1", ConnectionPresenceState.Idle, sequence: 13));
        Assert.Equal(UserPresenceBadge.Away, _service.GetUserPresenceBadge("user-storm"));
        Assert.Equal(2, notifyCount);

        Assert.False(_service.SetConnectionPresenceState("sub-1", ConnectionPresenceState.Idle, sequence: 13));
        Assert.Equal(2, notifyCount);

        // 4. Real transition: Away -> OnlineDesktop via PingDeviceActive emits once
        _service.PingDeviceActive("sub-1");
        Assert.Equal(UserPresenceBadge.OnlineDesktop, _service.GetUserPresenceBadge("user-storm"));
        Assert.Equal(3, notifyCount);
    }
}
