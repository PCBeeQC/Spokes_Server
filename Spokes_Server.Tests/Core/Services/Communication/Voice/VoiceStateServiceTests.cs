namespace Spokes_Server.Tests.Core.Services.Communication.Voice;

using Spokes_Server.Core.Services.Communication.Voice;

public class VoiceStateServiceTests
{
    private readonly VoiceStateService _service;

    public VoiceStateServiceTests()
    {
        _service = new VoiceStateService();
    }

    [Fact]
    public void NotifyVoiceMemberJoined_TriggersEventAndAddsToParticipants()
    {
        string chan = null, user = null;
        _service.VoiceMemberJoined += (c, u) => { chan = c; user = u; };

        _service.NotifyVoiceMemberJoined("vc1", "u1");

        Assert.Equal("vc1", chan);
        Assert.Equal("u1", user);
        var participants = _service.GetVoiceParticipants("vc1");
        Assert.Single(participants);
        Assert.Contains("u1", participants);
    }

    [Fact]
    public void NotifyVoiceMemberJoined_SameMemberTwice_DoesNotDuplicate()
    {
        bool first = _service.NotifyVoiceMemberJoined("vc1", "u1");
        bool second = _service.NotifyVoiceMemberJoined("vc1", "u1");

        Assert.True(first);
        Assert.False(second);
        var participants = _service.GetVoiceParticipants("vc1");
        Assert.Single(participants);
    }

    [Fact]
    public void NotifyVoiceMemberLeft_WhenPresent_ReturnsTrue_WhenNotPresent_ReturnsFalse()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");
        bool first = _service.NotifyVoiceMemberLeft("vc1", "u1");
        bool second = _service.NotifyVoiceMemberLeft("vc1", "u1");

        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public void NotifyVoiceMemberLeft_TriggersEventAndRemovesFromParticipants()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");
        _service.NotifyVoiceMemberJoined("vc1", "u2");

        string chan = null, user = null;
        _service.VoiceMemberLeft += (c, u) => { chan = c; user = u; };

        _service.NotifyVoiceMemberLeft("vc1", "u1");

        Assert.Equal("vc1", chan);
        Assert.Equal("u1", user);
        var participants = _service.GetVoiceParticipants("vc1");
        Assert.Single(participants);
        Assert.Contains("u2", participants);
    }

    [Fact]
    public void NotifyVoiceMemberLeft_LastMember_RemovesChannel()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");
        _service.NotifyVoiceMemberLeft("vc1", "u1");

        var participants = _service.GetVoiceParticipants("vc1");
        Assert.Empty(participants);
        Assert.Empty(_service.GetAllActiveVoiceChannels());
    }

    [Fact]
    public void NotifyVoiceMemberLeft_RemovesFromActiveSpeakers()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");
        _service.NotifyVoiceMemberJoined("vc1", "u2");
        _service.SetUserSpeaking("vc1", "u1", true);
        _service.SetUserSpeaking("vc1", "u2", true);

        string[] eventSpeakers = null;
        _service.VoiceActiveSpeakersChanged += (channelId, speakers) =>
        {
            eventSpeakers = speakers;
            // Verify subscriber can safely inspect state without deadlock
            Assert.Equal(speakers, _service.GetActiveSpeakers(channelId));
        };

        _service.NotifyVoiceMemberLeft("vc1", "u1");

        var activeSpeakers = _service.GetActiveSpeakers("vc1");
        Assert.Single(activeSpeakers);
        Assert.Contains("u2", activeSpeakers);
        Assert.NotNull(eventSpeakers);
        Assert.Equal(new[] { "u2" }, eventSpeakers);
    }

    [Fact]
    public void SetPhysicalRoomDspManaged_EnforcesSingleAuthority_SuppressesRawBleedAndHandsOffCleanly()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");
        _service.NotifyVoiceMemberJoined("vc1", "u2");

        int broadcastCount = 0;
        string[] lastBroadcast = [];
        _service.VoiceActiveSpeakersChanged += (_, speakers) =>
        {
            broadcastCount++;
            lastBroadcast = speakers;
        };

        // Outside DSP management, client self-report drives speaking normally
        _service.SetUserSpeaking("vc1", "u1", true);
        Assert.Contains("u1", _service.GetActiveSpeakers("vc1"));
        Assert.Equal(1, broadcastCount);

        // Claiming DSP authority switches u1 exclusively to post-isolation DSP state (raw client report ignored)
        _service.SetPhysicalRoomDspManaged("vc1", "u1", true);
        Assert.True(_service.IsPhysicalRoomDspManaged("vc1", "u1"));
        Assert.Empty(_service.GetActiveSpeakers("vc1"));
        Assert.Equal(2, broadcastCount);

        // Raw desk bleed self-reports while DSP-managed must NOT light up u1 or fire redundant events
        _service.SetUserSpeaking("vc1", "u1", false);
        _service.SetUserSpeaking("vc1", "u1", true);
        Assert.Empty(_service.GetActiveSpeakers("vc1"));
        Assert.Equal(2, broadcastCount);

        // Post-isolation DSP confirming speech lights up u1 cleanly
        _service.SetPhysicalRoomDspSpeaking("vc1", "u1", true);
        Assert.Contains("u1", _service.GetActiveSpeakers("vc1"));
        Assert.Equal(["u1"], lastBroadcast);
        Assert.Equal(3, broadcastCount);

        // Client self-report turning false does not cancel active DSP speech
        _service.SetUserSpeaking("vc1", "u1", false);
        Assert.Contains("u1", _service.GetActiveSpeakers("vc1"));
        Assert.Equal(3, broadcastCount);

        // Muting immediately clears DSP speech and broadcasts
        _service.SetUserMuted("vc1", "u1", true);
        Assert.Empty(_service.GetActiveSpeakers("vc1"));
        Assert.Equal(4, broadcastCount);

        // Releasing DSP authority restores client self-report ownership seamlessly
        _service.SetUserMuted("vc1", "u1", false);
        _service.SetUserSpeaking("vc1", "u1", true);
        Assert.Empty(_service.GetActiveSpeakers("vc1")); // still DSP-managed

        _service.SetPhysicalRoomDspManaged("vc1", "u1", false);
        Assert.False(_service.IsPhysicalRoomDspManaged("vc1", "u1"));
        Assert.Contains("u1", _service.GetActiveSpeakers("vc1")); // handed back to client self-report

        // Leaving cleans DSP managed & speaking flags
        _service.SetPhysicalRoomDspManaged("vc1", "u2", true);
        _service.SetPhysicalRoomDspSpeaking("vc1", "u2", true);
        _service.NotifyVoiceMemberLeft("vc1", "u2");
        Assert.False(_service.IsPhysicalRoomDspManaged("vc1", "u2"));
        Assert.DoesNotContain("u2", _service.GetActiveSpeakers("vc1"));
    }

    [Fact]
    public void GetVoiceParticipants_ChannelDoesNotExist_ReturnsEmptyList()
    {
        var participants = _service.GetVoiceParticipants("unknown");

        Assert.NotNull(participants);
        Assert.Empty(participants);
    }

    [Fact]
    public void GetAllActiveVoiceChannels_NoChannels_ReturnsEmptyList()
    {
        var channels = _service.GetAllActiveVoiceChannels();

        Assert.NotNull(channels);
        Assert.Empty(channels);
    }

    [Fact]
    public void GetAllActiveVoiceChannels_ReturnsAllChannelsWithParticipants()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");
        _service.NotifyVoiceMemberJoined("vc2", "u2");

        var channels = _service.GetAllActiveVoiceChannels();

        Assert.Equal(2, channels.Count);
        Assert.Contains("vc1", channels);
        Assert.Contains("vc2", channels);
    }

    [Fact]
    public void IsUserInAnyVoiceChannel_UserInChannel_ReturnsTrue()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");

        Assert.True(_service.IsUserInAnyVoiceChannel("u1"));
    }

    [Fact]
    public void IsUserInAnyVoiceChannel_UserNotInChannel_ReturnsFalse()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1");

        Assert.False(_service.IsUserInAnyVoiceChannel("u2"));
    }

    [Fact]
    public void GetActiveSpeakers_ChannelNoSpeakers_ReturnsEmptyArray()
    {
        var speakers = _service.GetActiveSpeakers("vc1");

        Assert.NotNull(speakers);
        Assert.Empty(speakers);
    }

    [Fact]
    public void SetUserMuted_AddsAndRemovesMutedUser_AndTriggersEvent()
    {
        string? changedChannel = null;
        string? changedUser = null;
        bool? changedMuted = null;

        _service.VoiceUserMutedChanged += (c, u, m) =>
        {
            changedChannel = c;
            changedUser = u;
            changedMuted = m;
        };

        // Mute user
        _service.SetUserMuted("ch1", "u1", true);

        var muted = _service.GetMutedUsers("ch1");
        Assert.Contains("u1", muted);
        Assert.Equal("ch1", changedChannel);
        Assert.Equal("u1", changedUser);
        Assert.True(changedMuted);

        // Unmute user
        _service.SetUserMuted("ch1", "u1", false);

        muted = _service.GetMutedUsers("ch1");
        Assert.DoesNotContain("u1", muted);
        Assert.False(changedMuted);
    }

    [Fact]
    public void NotifyVoiceMemberLeft_RemovesMutedUser_AndTriggersEvent()
    {
        string? changedChannel = null;
        string? changedUser = null;
        bool? changedMuted = null;

        _service.SetUserMuted("ch1", "u1", true);
        Assert.Contains("u1", _service.GetMutedUsers("ch1"));

        _service.VoiceUserMutedChanged += (c, u, m) =>
        {
            changedChannel = c;
            changedUser = u;
            changedMuted = m;
        };

        _service.NotifyVoiceMemberLeft("ch1", "u1");

        Assert.DoesNotContain("u1", _service.GetMutedUsers("ch1"));
        Assert.Equal("ch1", changedChannel);
        Assert.Equal("u1", changedUser);
        Assert.False(changedMuted);
    }

    [Fact]
    public void IsVoiceDeviceConnected_ReturnsTrueOnlyWhileDeviceIsActiveInVoiceChannel()
    {
        Assert.False(_service.IsVoiceDeviceConnected("u1", "dev-1"));

        _service.NotifyVoiceMemberJoined("vc1", "u1", deviceId: "dev-1", deviceName: "Laptop");

        Assert.True(_service.IsVoiceDeviceConnected("u1", "dev-1"));
        Assert.False(_service.IsVoiceDeviceConnected("u1", "dev-2"));
        Assert.False(_service.IsVoiceDeviceConnected("u2", "dev-1"));

        _service.NotifyVoiceMemberLeft("vc1", "u1");

        Assert.False(_service.IsVoiceDeviceConnected("u1", "dev-1"));
    }

    [Fact]
    public void IsVoiceDeviceConnected_NullOrWhitespaceArgs_ReturnsFalse()
    {
        _service.NotifyVoiceMemberJoined("vc1", "u1", deviceId: "dev-1", deviceName: "Laptop");

        Assert.False(_service.IsVoiceDeviceConnected(null, "dev-1"));
        Assert.False(_service.IsVoiceDeviceConnected("u1", null));
        Assert.False(_service.IsVoiceDeviceConnected(" ", "dev-1"));
        Assert.False(_service.IsVoiceDeviceConnected("u1", " "));
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public void IdleHumanActivityTracking_SeparatesReconnectPlumbingFromHumanInteractionAndClearsWarning()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var service = new VoiceStateService(clock);

        service.NotifyVoiceMemberJoined("vc1", "u1", voiceSessionId: "sess-1");
        service.NotifyVoiceMemberJoined("vc1", "bot:spokes-voice-bot", voiceSessionId: "bot-1");
        var initialHuman = service.GetVoiceParticipantLastHumanActivityUtc("vc1", "u1");
        Assert.Equal(clock.GetUtcNow().UtcDateTime, initialHuman);

        // Background TouchVoiceParticipantActivity updates reconnect LastActivityUtc but must NOT reset LastHumanActivityUtc
        clock.Advance(TimeSpan.FromMinutes(30));
        service.TouchVoiceParticipantActivity("vc1", "u1", "sess-1");
        Assert.Equal(clock.GetUtcNow().UtcDateTime, service.GetVoiceParticipantLastActivityUtc("vc1", "u1"));
        Assert.Equal(initialHuman, service.GetVoiceParticipantLastHumanActivityUtc("vc1", "u1"));

        // Warning fires atomically at most once per idle cycle
        int warningCount = 0;
        int clearedCount = 0;
        service.VoiceMemberIdleWarning += (ch, u, rem) => { if (ch == "vc1" && u == "u1" && rem == 60) warningCount++; };
        service.VoiceMemberIdleCleared += (ch, u) => { if (ch == "vc1" && u == "u1") clearedCount++; };

        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.True(service.TryMarkIdleWarningSent("vc1", "u1", "sess-1", 60));
        Assert.False(service.TryMarkIdleWarningSent("vc1", "u1", "sess-1", 50));
        Assert.Equal(1, warningCount);

        // Explicit "Stay Connected" resets human activity and clears warning
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(service.RecordVoiceHumanActivity("vc1", "u1", "sess-1"));
        Assert.Equal(1, clearedCount);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, service.GetVoiceParticipantLastHumanActivityUtc("vc1", "u1"));

        // Snapshots exclude synthetic bots and refresh active camera/screen-share participants
        service.TrySetVoiceParticipantMediaState("vc1", "u1", "sess-1", isScreenSharing: true);
        clock.Advance(TimeSpan.FromMinutes(45));
        var snapshots = service.GetVoiceParticipantIdleSnapshots("vc1");
        var snap = Assert.Single(snapshots);
        Assert.Equal("u1", snap.UserId);
        Assert.True(snap.HasActiveVideoOrScreen);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, snap.LastHumanActivityUtc);
    }
}
