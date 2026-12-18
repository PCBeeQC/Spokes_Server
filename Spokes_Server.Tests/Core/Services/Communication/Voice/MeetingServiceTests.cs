using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Communication.Voice;

public sealed class MeetingServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;
    private readonly ExternalShareLinkRepository _links;
    private readonly ExternalGuestSessionRepository _sessions;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EmployeeRepository _employees;
    private readonly MeetingRoomRepository _meetings;
    private readonly ChatChannelRepository _channels;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly VoiceStateService _voiceState;
    private readonly Mock<LiveKitService> _liveKitMock;
    private readonly ChatAuthorizationService _defaultChatAuth;
    private readonly UserPrivacyService _defaultPrivacyService;
    private readonly ExternalShareService _shareService;
    private readonly MeetingService _meetingService;
    private readonly Employee _host;
    private readonly ChatChannel _voiceChannel;

    public MeetingServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spokes_meeting_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "test-master-password-12345"
            })
            .Build();
        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);

        _links = new ExternalShareLinkRepository(_disk, config);
        _sessions = new ExternalGuestSessionRepository(_disk, config);
        _companyProfile = new CompanyProfileRepository(_disk, config);
        _employees = new EmployeeRepository(_disk, config);
        _meetings = new MeetingRoomRepository(_disk, config);
        _channels = new ChatChannelRepository(_disk, config);
        _systemConfigs = new SystemConfigRepository(_disk, config);
        _voiceState = new VoiceStateService();

        var profile = _companyProfile.GetOrCreate();
        profile.Privacy.ApplyPreset(PrivacyPreset.Open);
        profile.Meetings.Enabled = true;
        profile.ExternalShare.Enabled = true;
        profile.ExternalShare.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeMeeting] = true;
        profile.ExternalShare.AllowGuestVoiceChannelInvites = true;
        _companyProfile.Save(profile);

        var sys = _systemConfigs.Get();
        sys.LiveKitApiKey = "meeting-test-key";
        sys.LiveKitApiSecret = "meeting-test-secret-must-be-at-least-32-chars-long";
        _systemConfigs.Save(sys);

        _host = new Employee
        {
            Id = "emp-sophie",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@example.test",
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
        _employees.Save(_host);

        _voiceChannel = new ChatChannel
        {
            Id = "voice-gaming-1",
            Name = "Gaming Lounge",
            IsVoiceChannel = true
        };
        _channels.Save(_voiceChannel);

        _liveKitMock = new Mock<LiveKitService>(NullLogger<LiveKitService>.Instance, null!);
        _liveKitMock
            .Setup(l => l.RemoveParticipantByRoomNameAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _liveKitMock
            .Setup(l => l.DeleteRoomAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var teams = new TeamRepository(_disk, config);
        _defaultChatAuth = new ChatAuthorizationService(new CommunicationContext(_channels, null!, null!, null!, null!, null!), new HrContext(_employees, teams, null!));
        _defaultPrivacyService = new UserPrivacyService(_companyProfile, _employees, teams);

        var initDb = CreateDatabase();
        var provider = new MeetingShareProvider(initDb, _liveKitMock.Object, _defaultChatAuth, _defaultPrivacyService);
        _shareService = new ExternalShareService(initDb.CoreContext, initDb.HrContext, [provider]);
        _meetingService = CreateMeetingService();
    }

    private Database CreateDatabase()
    {
        var commCtx = new CommunicationContext(_channels, null!, null!, null!, null!, null!, companyProfile: _companyProfile, meetingRooms: _meetings);
        var hrCtx = new HrContext(_employees, null!, null!);
        var coreCtx = new CoreContext(_companyProfile, null!, null!, _systemConfigs, null!, null!, externalShareLinks: _links, externalGuestSessions: _sessions);
        return new Database(hrCtx, commCtx, coreCtx);
    }

    private MeetingService CreateMeetingService(
        IChatAuthorizationService? chatAuth = null,
        IUserPrivacyService? privacyService = null,
        IVoiceBotService? voiceBotService = null,
        IChatService? chatService = null)
    {
        var effectiveChatAuth = chatAuth ?? _defaultChatAuth;
        var effectivePrivacy = privacyService ?? _defaultPrivacyService;
        var db = CreateDatabase();
        var meetingAuth = new MeetingAuthorizationService(db, _shareService, _voiceState, effectiveChatAuth, effectivePrivacy);
        return new MeetingService(
            db, _shareService, _voiceState, _liveKitMock.Object,
            meetingAuth, effectiveChatAuth,
            voiceBotService: voiceBotService, chatService: chatService);
    }

    [Fact]
    public async Task StandaloneMeeting_LobbyFlow_MintsLeastPrivilegeMeetingRoomJwt()
    {
        var created = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Sunday Planning",
            RequireLobby: true,
            AllowGuestCamera: false,
            AllowGuestScreenShare: true,
            AllowGuestChat: true));
        Assert.True(created.IsSuccess);
        var meeting = created.Value!.Meeting!;

        // Landing DTO offers member fast-path for logged-in members
        var memberLanding = await _shareService.ResolveLandingAsync(created.Value.Share.RawToken, _host);
        Assert.NotNull(memberLanding);
        Assert.Equal($"/meetings/{meeting.Id}", memberLanding!.MemberFastPathUrl);
        Assert.True(memberLanding.RequiresLobby);

        // Guest redeems and requests connect -> enters Pending lobby
        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.70");
        Assert.True(redeemed.IsSuccess);
        var (grant, session) = (redeemed.Value!.Link, redeemed.Value.Session);

        var connectRes = _meetingService.RequestGuestConnect(grant, session, "Jordan Guest", "https://spokes.example.test/");
        Assert.True(connectRes.IsSuccess);
        Assert.Equal(MeetingLobbyStatus.Pending, connectRes.Value!.LobbyStatus);

        // Token minting MUST be rejected while still pending lobby
        var pendingToken = _meetingService.GenerateGuestLiveKitToken(grant, session, "https://spokes.example.test/");
        Assert.False(pendingToken.IsSuccess);
        Assert.Equal("LOBBY_PENDING", pendingToken.Code);

        // Host admits guest -> token minting succeeds with isolated meeting-{id} room and restricted grants
        var roomKey = LiveKitService.GetMeetingRoomName(meeting.Id);
        Assert.Single(_meetingService.GetPendingLobbyEntries(roomKey));
        Assert.True(_meetingService.AdmitGuest(session.Id, _host).IsSuccess);

        var reloadedSession = _sessions.GetById(session.Id)!;
        var tokenRes = _meetingService.GenerateGuestLiveKitToken(grant, reloadedSession, "https://spokes.example.test/");
        Assert.True(tokenRes.IsSuccess);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(tokenRes.Value!.Token);
        Assert.Equal($"guest-{session.Id}", jwt.Subject);
        Assert.Equal($"meeting-{meeting.Id}", tokenRes.Value.RoomName);

        var videoClaim = jwt.Claims.First(c => c.Type == "video").Value;
        using var videoDoc = JsonDocument.Parse(videoClaim);
        Assert.Equal($"meeting-{meeting.Id}", videoDoc.RootElement.GetProperty("room").GetString());
        Assert.True(videoDoc.RootElement.GetProperty("canPublishData").GetBoolean());

        var sources = videoDoc.RootElement.GetProperty("canPublishSources").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("microphone", sources);
        Assert.Contains("screen_share", sources);
        Assert.DoesNotContain("camera", sources);
    }

    [Fact]
    public async Task VoiceChannelGuestInvite_DefaultsNoLobby_AndRevokingEvictsOnlyGuestsNotChannel()
    {
        var created = _meetingService.CreateVoiceChannelInvite(_host, new CreateVoiceChannelInviteRequest(
            ChannelId: _voiceChannel.Id));
        Assert.True(created.IsSuccess);
        Assert.Null(created.Value!.Meeting);

        var memberLanding = await _shareService.ResolveLandingAsync(created.Value.Share.RawToken, _host);
        Assert.NotNull(memberLanding);
        Assert.False(memberLanding!.RequiresLobby);
        Assert.Equal($"/chat/{_voiceChannel.Id}", memberLanding.MemberFastPathUrl);

        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.80");
        Assert.True(redeemed.IsSuccess);
        var (grant, session) = (redeemed.Value!.Link, redeemed.Value.Session);

        // Connects immediately without lobby
        var connectRes = _meetingService.RequestGuestConnect(grant, session, "Sam Friend", "https://spokes.example.test/");
        Assert.True(connectRes.IsSuccess);
        Assert.Equal(MeetingLobbyStatus.Admitted, connectRes.Value!.LobbyStatus);

        var tokenRes = _meetingService.GenerateGuestLiveKitToken(grant, _sessions.GetById(session.Id)!, "https://spokes.example.test/");
        Assert.True(tokenRes.IsSuccess);
        Assert.Equal($"channel-{_voiceChannel.Id}", tokenRes.Value!.RoomName);

        // Revoking the invite evicts ONLY guest-{session.Id} and MUST NOT delete the voice channel room
        var revokeRes = await _shareService.RevokeGrantAsync(grant.Id, _host);
        Assert.True(revokeRes.IsSuccess);

        _liveKitMock.Verify(
            l => l.RemoveParticipantByRoomNameAsync(
                $"channel-{_voiceChannel.Id}",
                $"guest-{session.Id}",
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _liveKitMock.Verify(
            l => l.DeleteRoomAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EndStandaloneMeeting_DeletesLiveKitRoom_AndAutoCloseSweepsIdleRooms()
    {
        var idleMeetingRes = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Idle Room",
            AutoCloseWhenEmptyMinutes: 30));
        var persistentMeetingRes = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Keep Open Room",
            AutoCloseWhenEmptyMinutes: null));

        var idleMeeting = idleMeetingRes.Value!.Meeting!;
        var persistentMeeting = persistentMeetingRes.Value!.Meeting!;

        // Mark idle meeting as having been occupied and then empty for 35 minutes
        idleMeeting.HasEverHadParticipant = true;
        idleMeeting.LastEmptySinceUtc = DateTime.UtcNow.AddMinutes(-35);
        _meetings.Save(idleMeeting);

        persistentMeeting.HasEverHadParticipant = true;
        persistentMeeting.LastEmptySinceUtc = DateTime.UtcNow.AddMinutes(-90);
        _meetings.Save(persistentMeeting);

        var closed = await _meetingService.RunIdleAndExpiryCleanupAsync();
        Assert.Equal(1, closed);
        Assert.False(_meetings.GetById(idleMeeting.Id)!.IsActive);
        Assert.True(_meetings.GetById(persistentMeeting.Id)!.IsActive);

        _liveKitMock.Verify(
            l => l.DeleteRoomAsync(
                $"meeting-{idleMeeting.Id}",
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("Alex", "Guest", "Alex", "", "Alex", "A")]
    [InlineData("Alex Tremblay", "Guest", "Alex", "Tremblay", "Alex Tremblay", "AT")]
    [InlineData("  Sophie   Martin ", "Guest", "Sophie", "Martin", "Sophie Martin", "SM")]
    [InlineData("", "Guest", "Guest", "", "Guest", "G")]
    [InlineData(null, "Invité", "Invité", "", "Invité", "I")]
    public void CreateGuestEmployeePlaceholder_SplitsCleanly_WithoutParentheticalGuestSuffix(
        string? displayName,
        string fallback,
        string expectedFirst,
        string expectedLast,
        string expectedFullName,
        string expectedInitials)
    {
        var roomKey = "channel-test-voice";
        var guestId = "guest-session-abc";
        if (displayName != null)
        {
            _voiceState.SetGuestParticipantDisplayName(roomKey, guestId, displayName);
        }

        var emp = displayName != null
            ? _voiceState.CreateGuestEmployeePlaceholder(roomKey, guestId, fallback)
            : LiveKitService.CreateGuestEmployeePlaceholder(guestId, null, fallback);

        Assert.Equal(guestId, emp.Id);
        Assert.Equal(expectedFirst, emp.FirstName);
        Assert.Equal(expectedLast, emp.LastName);
        Assert.Equal(expectedFullName, emp.FullName);
        Assert.Equal(expectedInitials, emp.Initials);
        Assert.DoesNotContain("(", emp.FullName, StringComparison.Ordinal);
        Assert.DoesNotContain("(", emp.Initials, StringComparison.Ordinal);
        Assert.True(emp.IsActive);
    }

    [Fact]
    public void MeetingRoomJs_BuildParticipantSnapshotList_HandlesRemoteParticipantsScreenshareAndBotFiltering()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var meetingRoomJsPath = Path.Combine(serverRoot, "wwwroot", "js", "meetingRoom.js");
        Assert.True(File.Exists(meetingRoomJsPath), $"Expected meetingRoom.js at {meetingRoomJsPath}");

        var script = @"
import { pathToFileURL } from 'node:url';
globalThis.window = {
    LivekitClient: {
        Track: {
            Kind: { Audio: 'audio', Video: 'video' },
            Source: {
                Microphone: 'microphone',
                Camera: 'camera',
                ScreenShare: 'screen_share',
                ScreenShareAudio: 'screen_share_audio',
                Unknown: 'unknown'
            }
        }
    }
};
const mod = await import(pathToFileURL(process.argv[1]).href);

const v2Room = {
    localParticipant: {
        identity: 'guest-local-1',
        name: 'Alex Guest',
        metadata: JSON.stringify({ isGuest: true, displayName: 'Alex Guest' }),
        trackPublications: new Map(),
        isSpeaking: false
    },
    remoteParticipants: new Map([
        ['member-1', {
            identity: 'member-1',
            name: 'Sophie Martin',
            metadata: '{}',
            isSpeaking: false,
            trackPublications: new Map([
                ['mic', { kind: 'audio', source: 'microphone', isMuted: false, track: { kind: 'audio' } }],
                ['proc', { kind: 'audio', source: 'microphone', trackName: 'processed-mic:room-1', isMuted: true, track: { kind: 'audio' } }],
                ['mutedCam', { kind: 'video', source: 'camera', isMuted: true, track: { kind: 'video', isMuted: true } }],
                ['endedCam', { kind: 'video', source: 'camera', isMuted: false, track: { kind: 'video', isMuted: false, mediaStreamTrack: { readyState: 'ended' } } }],
                ['scr', { kind: 'video', source: 'screenshare', isMuted: false, track: { kind: 'video', mediaStreamTrack: { readyState: 'live' } } }],
                ['scrAudio', { kind: 'audio', source: 'screen_share_audio', isMuted: false, track: { kind: 'audio', source: 'screen_share_audio' } }]
            ])
        }],
        ['bot:spokes-voice', {
            identity: 'bot:spokes-voice',
            name: 'Spokes Voice Bot',
            trackPublications: new Map()
        }]
    ])
};

const v1Room = {
    localParticipant: {
        identity: 'guest-local-2',
        name: 'Alex Guest',
        tracks: new Map(),
        isSpeaking: false
    },
    participants: new Map([
        ['member-2', {
            identity: 'member-2',
            name: 'Jordan Lee',
            tracks: new Map([
                ['cam', { kind: 'video', source: 'camera', isMuted: false, track: { kind: 'video' } }],
                ['scr', { kind: 'video', source: 'screen_share', isMuted: false, track: { kind: 'video' } }]
            ]),
            isSpeaking: true
        }]
    ])
};

const v2Snap = mod.buildParticipantSnapshotList(v2Room, { isMicMuted: true, isCameraOn: false, isScreenSharing: false }, new Set(['member-1']));
const v1Snap = mod.buildParticipantSnapshotList(v1Room, { isMicMuted: false, isCameraOn: true, isScreenSharing: false }, new Set());
const gains = {
    unity: mod.computeEffectiveGain(100, 100),
    boost: mod.computeEffectiveGain(200, 150),
    mutedMaster: mod.computeEffectiveGain(0, 120),
    mutedPeer: mod.computeEffectiveGain(150, 0),
    capped: mod.computeEffectiveGain(250, 250)
};
console.log(JSON.stringify({ v2Snap, v1Snap, gains }));
";

        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--input-type=module");
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(meetingRoomJsPath);

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var stdout = proc!.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);

        Assert.True(proc.ExitCode == 0, $"Node execution failed (exit {proc.ExitCode}): {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var v2Snap = doc.RootElement.GetProperty("v2Snap");
        Assert.Equal(2, v2Snap.GetArrayLength()); // local + member-1 (bot filtered out)
        var remoteMember = v2Snap[1];
        Assert.Equal("member-1", remoteMember.GetProperty("identity").GetString());
        Assert.Equal("Sophie Martin", remoteMember.GetProperty("displayName").GetString());
        Assert.False(remoteMember.GetProperty("isGuest").GetBoolean());
        Assert.False(remoteMember.GetProperty("isMuted").GetBoolean()); // processed-mic ignored
        Assert.False(remoteMember.GetProperty("hasCamera").GetBoolean()); // muted camera ignored
        Assert.True(remoteMember.GetProperty("hasScreen").GetBoolean()); // source='screenshare' matched
        Assert.True(remoteMember.GetProperty("hasScreenAudio").GetBoolean()); // source='screen_share_audio' matched
        Assert.True(remoteMember.GetProperty("isSpeaking").GetBoolean()); // activeSpeakerIds applied

        var v1Snap = doc.RootElement.GetProperty("v1Snap");
        Assert.Equal(2, v1Snap.GetArrayLength());
        var v1Remote = v1Snap[1];
        Assert.Equal("member-2", v1Remote.GetProperty("identity").GetString());
        Assert.True(v1Remote.GetProperty("hasCamera").GetBoolean());
        Assert.True(v1Remote.GetProperty("hasScreen").GetBoolean()); // source='screen_share' matched
        Assert.False(v1Remote.GetProperty("hasScreenAudio").GetBoolean());
        Assert.True(v1Remote.GetProperty("isSpeaking").GetBoolean());

        var gains = doc.RootElement.GetProperty("gains");
        Assert.Equal(1.0, gains.GetProperty("unity").GetDouble(), 3);
        Assert.Equal(3.0, gains.GetProperty("boost").GetDouble(), 3);
        Assert.Equal(0.0, gains.GetProperty("mutedMaster").GetDouble(), 3);
        Assert.Equal(0.0, gains.GetProperty("mutedPeer").GetDouble(), 3);
        Assert.Equal(4.0, gains.GetProperty("capped").GetDouble(), 3);
    }

    [Fact]
    public async Task EndStandaloneMeeting_DisconnectsVoiceBotBeforeDeletingRoom()
    {
        var voiceBotMock = new Mock<IVoiceBotService>();
        var callOrder = new List<string>();
        voiceBotMock
            .Setup(b => b.LeaveRoomAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("LeaveBot"))
            .Returns(Task.CompletedTask);
        _liveKitMock
            .Setup(l => l.DeleteRoomAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("DeleteRoom"))
            .Returns(Task.CompletedTask);

        var meetingSvcWithBot = CreateMeetingService(voiceBotService: voiceBotMock.Object);

        var created = meetingSvcWithBot.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest("Bot Cleanup Test"));
        Assert.True(created.IsSuccess);
        var meetingId = created.Value!.Meeting!.Id;

        var endRes = await meetingSvcWithBot.EndMeetingAsync(meetingId, _host);
        Assert.True(endRes.IsSuccess);
        Assert.Equal(new[] { "LeaveBot", "DeleteRoom" }, callOrder);
    }

    [Fact]
    public async Task CancelGuestLobbyRequest_ResetsPendingStatusAndClearsWaitingRoom()
    {
        var created = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Lobby Cancel Test",
            RequireLobby: true));
        Assert.True(created.IsSuccess);
        var link = created.Value!.Share.Link;
        var roomKey = LiveKitService.GetMeetingRoomName(created.Value.Meeting!.Id);

        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.25", "Alex Tremblay");
        Assert.True(redeemed.IsSuccess);
        var session = redeemed.Value!.Session;

        var req = _meetingService.RequestGuestConnect(link, session, "Alex Tremblay");
        Assert.True(req.IsSuccess);
        Assert.Equal(MeetingLobbyStatus.Pending, req.Value!.LobbyStatus);
        Assert.Single(_meetingService.GetPendingLobbyEntries(roomKey));

        var cancel = _meetingService.CancelGuestLobbyRequest(link, session);
        Assert.True(cancel.IsSuccess);
        Assert.Empty(_meetingService.GetPendingLobbyEntries(roomKey));
        var reloaded = _sessions.GetById(session.Id)!;
        Assert.Equal(MeetingLobbyStatus.NotRequested, reloaded.GetState<MeetingGuestSessionState>().LobbyStatus);
    }

    [Fact]
    public void ComputeGuestTokenTtl_DefaultsToFourHoursAndCapsAtExpiry()
    {
        var link = new ExternalShareLink { Id = "l1", ExpiresAtUtc = null };
        var session = new ExternalGuestSession { Id = "s1", ExpiresAtUtc = DateTime.UtcNow.AddHours(12) };
        Assert.Equal(TimeSpan.FromHours(4), MeetingService.ComputeGuestTokenTtl(link, session));

        link.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(45);
        var capped = MeetingService.ComputeGuestTokenTtl(link, session);
        Assert.NotNull(capped);
        Assert.InRange(capped!.Value.TotalMinutes, 43, 46);

        link.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(2);
        var nearExpiry = MeetingService.ComputeGuestTokenTtl(link, session);
        Assert.NotNull(nearExpiry);
        Assert.InRange(nearExpiry!.Value.TotalSeconds, 60, 125);

        link.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);
        Assert.Null(MeetingService.ComputeGuestTokenTtl(link, session));
    }

    [Fact]
    public async Task SendGuestVoiceChannelMessage_EnforcesAdmissionCapabilityAndEncryptedChannelGuards()
    {
        var chatServiceMock = new Mock<IChatService>();
        chatServiceMock
            .Setup(c => c.SendGuestVoiceChannelMessageAsync(_voiceChannel.Id, It.IsAny<string>(), "Alex Tremblay", "Hello voice chat", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpokesResult<ChatMessage>.Success(new ChatMessage
            {
                ChannelId = _voiceChannel.Id,
                SenderId = "guest-test",
                GuestSenderName = "Alex Tremblay",
                Content = "Hello voice chat"
            }));

        var svc = CreateMeetingService(chatService: chatServiceMock.Object);

        var created = svc.CreateVoiceChannelInvite(_host, new CreateVoiceChannelInviteRequest(
            ChannelId: _voiceChannel.Id,
            RequireLobby: true,
            AllowGuestChat: true));
        Assert.True(created.IsSuccess);
        var link = created.Value!.Share.Link;

        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.31", "Alex Tremblay");
        Assert.True(redeemed.IsSuccess);
        var session = redeemed.Value!.Session;

        // Pending guest cannot post to voice channel chat
        var pendingSend = await svc.SendGuestVoiceChannelMessageAsync(link, session, "Hello voice chat");
        Assert.False(pendingSend.IsSuccess);
        Assert.Equal("LOBBY_PENDING", pendingSend.Code);

        // Admit guest -> succeeds
        Assert.True(svc.RequestGuestConnect(link, session, "Alex Tremblay").IsSuccess);
        Assert.True(svc.AdmitGuest(session.Id, _host).IsSuccess);
        var admittedSend = await svc.SendGuestVoiceChannelMessageAsync(link, _sessions.GetById(session.Id)!, "Hello voice chat");
        Assert.True(admittedSend.IsSuccess);
        chatServiceMock.Verify(c => c.SendGuestVoiceChannelMessageAsync(
            _voiceChannel.Id,
            LiveKitService.GetGuestParticipantIdentity(session.Id),
            "Alex Tremblay",
            "Hello voice chat",
            It.IsAny<CancellationToken>()), Times.Once);

        // Encrypted voice channel disables AllowGuestChat in guest state
        _voiceChannel.IsEncrypted = true;
        _channels.Save(_voiceChannel);
        var state = svc.BuildGuestMeetingState(link, _sessions.GetById(session.Id)!);
        Assert.NotNull(state);
        Assert.False(state!.AllowGuestChat);
    }

    [Fact]
    public async Task SecurityInvariants_MeetingDiscoveryLockScopedLobbyAndCreatorRevocation_Enforced()
    {
        var profile = _companyProfile.GetOrCreate();
        profile.Privacy.BaseScope = NetworkScope.SameSilo;
        _companyProfile.Save(profile);

        _host.TeamId = "team-alpha";
        _employees.Save(_host);

        var isolatedMember = new Employee
        {
            Id = "emp-iso-1",
            FirstName = "Isolated",
            LastName = "Member",
            TeamId = "team-beta",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Meetings.View]
        };
        var moderator = new Employee
        {
            Id = "emp-mod-1",
            FirstName = "Mod",
            LastName = "User",
            TeamId = "team-alpha",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.Moderator]
        };
        var restrictedVoiceChannel = new ChatChannel
        {
            Id = "voice-restricted-1",
            Name = "Restricted Voice",
            ChannelType = ChatChannelType.Group,
            IsVoiceChannel = true,
            ParticipantIds = [_host.Id]
        };
        _employees.Save(isolatedMember);
        _employees.Save(moderator);
        _channels.Save(restrictedVoiceChannel);

        // Standalone meeting discovery & lock enforcement & live employee reload
        var created = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Private Sync", RequireLobby: true, AllowAnyMemberToAdmit: true));
        Assert.True(created.IsSuccess);
        var meeting = created.Value!.Meeting!;
        var roomKey = LiveKitService.GetMeetingRoomName(meeting.Id);

        Assert.False(_meetingService.CanDiscoverMeeting(isolatedMember, meeting));
        Assert.False(_meetingService.GenerateMemberMeetingToken(meeting.Id, isolatedMember).IsSuccess);

        // Move isolatedMember into the host's team so real UserPrivacyService permits discovery, then lock the meeting
        isolatedMember.TeamId = "team-alpha";
        _employees.Save(isolatedMember);
        Assert.True(_meetingService.CanDiscoverMeeting(isolatedMember, meeting));
        Assert.True(_meetingService.SetMeetingLocked(meeting.Id, true, _host).IsSuccess);

        var lockedAttempt = _meetingService.GenerateMemberMeetingToken(meeting.Id, isolatedMember);
        Assert.False(lockedAttempt.IsSuccess);
        Assert.Equal("MEETING_LOCKED", lockedAttempt.Code);

        // AllowAnyMemberToAdmit in-call member cannot lock/end/kick, and can only admit on link with AllowAnyMemberToAdmit
        _voiceState.NotifyVoiceMemberJoined(roomKey, isolatedMember.Id);
        Assert.False(_meetingService.CanControlMeetingLifecycle(isolatedMember, meeting));
        Assert.False(_meetingService.SetMeetingLocked(meeting.Id, false, isolatedMember).IsSuccess);
        Assert.False((await _meetingService.EndMeetingAsync(meeting.Id, isolatedMember)).IsSuccess);

        var redeemed = await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.77", "Guest A");
        Assert.True(redeemed.IsSuccess);
        var gSess = redeemed.Value!.Session;
        Assert.True(_meetingService.SetMeetingLocked(meeting.Id, false, _host).IsSuccess);
        Assert.True(_meetingService.RequestGuestConnect(created.Value.Share.Link, gSess, "Guest A").IsSuccess);

        var gIdentity = LiveKitService.GetGuestParticipantIdentity(gSess.Id);
        Assert.False((await _meetingService.KickGuestAsync(roomKey, gIdentity, isolatedMember)).IsSuccess);
        Assert.True(_meetingService.AdmitGuest(gSess.Id, isolatedMember).IsSuccess);

        // Admitted guest LiveKit JWT metadata includes non-empty VoiceSessionId parsed by VoiceParticipantMetadata
        var gTok = _meetingService.GenerateGuestLiveKitToken(created.Value.Share.Link, _sessions.GetById(gSess.Id)!);
        Assert.True(gTok.IsSuccess);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(gTok.Value!.Token);
        var metaClaim = jwt.Claims.FirstOrDefault(c => c.Type == "metadata")?.Value;
        var parsedMeta = VoiceParticipantMetadata.Parse(metaClaim);
        Assert.False(string.IsNullOrWhiteSpace(parsedMeta.VoiceSessionId));

        // Moderator without voice channel access cannot moderate or kick in that channel
        Assert.False(_meetingService.CanModerateRoom(moderator, restrictedVoiceChannel.Id));

        // Creator losing Meetings.Create invalidates guest connect/token & link reveal
        _host.Permissions.Remove(AppPermissions.Meetings.Create);
        _employees.Save(_host);
        Assert.False(_shareService.RevealShareRelativeUrl(created.Value.Share.Link.Id, _host).IsSuccess);
        Assert.False(_meetingService.GenerateGuestLiveKitToken(created.Value.Share.Link, _sessions.GetById(gSess.Id)!).IsSuccess);
    }

    [Theory]
    [InlineData(MeetingLobbyStatus.Kicked, "GUEST_KICKED")]
    [InlineData(MeetingLobbyStatus.Denied, "GUEST_DENIED")]
    public async Task RequestGuestConnect_WhenKickedOrDenied_DoesNotMutateDisplayName(
        MeetingLobbyStatus status,
        string expectedCode)
    {
        var created = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Lobby Guard", RequireLobby: true));
        Assert.True(created.IsSuccess);

        var redeemed = await _shareService.RedeemAsync(created.Value!.Share.RawToken, null, "198.51.100.88", "Original Guest");
        Assert.True(redeemed.IsSuccess);
        var session = redeemed.Value!.Session;

        var state = session.GetState<MeetingGuestSessionState>();
        state.LobbyStatus = status;
        session.SetState(state);
        _sessions.Save(session);

        var result = _meetingService.RequestGuestConnect(created.Value.Share.Link, session, "Spoofed Name");

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedCode, result.Code);
        Assert.Equal("Original Guest", _sessions.GetById(session.Id)!.DisplayName);
    }

    [Fact]
    public async Task StandaloneMeeting_IndependentOfExternalSharing_AndRespectsMeetingsToggleAndPermission()
    {
        // Disable External Sharing while keeping Meetings enabled
        var profile = _companyProfile.Get();
        profile.ExternalShare.Enabled = false;
        profile.Meetings.Enabled = true;
        _companyProfile.Save(profile);

        // Creating a guest-link meeting fails while External Sharing is off
        var guestRes = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Guest Meeting Blocked",
            CreateExternalShareLink: true));
        Assert.False(guestRes.IsSuccess);
        Assert.Equal("SHARING_DISABLED", guestRes.Code);

        // Creating an internal member-only meeting succeeds even with External Sharing off
        var internalRes = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Internal Team Sync",
            CreateExternalShareLink: false));
        Assert.True(internalRes.IsSuccess);
        Assert.NotNull(internalRes.Value!.Meeting);
        Assert.Null(internalRes.Value.Share);
        Assert.Equal(string.Empty, internalRes.Value.Meeting!.PrimaryShareLinkId);

        var memberToken = _meetingService.GenerateMemberMeetingToken(internalRes.Value.Meeting.Id, _host);
        Assert.True(memberToken.IsSuccess);

        // Member without Meetings.View/Meetings.Create cannot create or join meetings
        var chatOnlyMember = new Employee
        {
            Id = "emp-chat-only",
            FirstName = "Chat",
            LastName = "Only",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _employees.Save(chatOnlyMember);

        var forbiddenCreate = _meetingService.CreateStandaloneMeeting(chatOnlyMember, new CreateStandaloneMeetingRequest(
            Title: "Denied",
            CreateExternalShareLink: false));
        Assert.False(forbiddenCreate.IsSuccess);
        Assert.Equal("FORBIDDEN", forbiddenCreate.Code);
        Assert.False(_meetingService.GenerateMemberMeetingToken(internalRes.Value.Meeting.Id, chatOnlyMember).IsSuccess);

        // Member with Meetings.View ONLY (without Chat.Use or Meetings.Create) can join meetings, but cannot create them
        var meetingsViewOnly = new Employee
        {
            Id = "emp-meetings-view-only",
            FirstName = "Viewer",
            LastName = "Only",
            IsActive = true,
            Permissions = [AppPermissions.Meetings.View]
        };
        _employees.Save(meetingsViewOnly);

        Assert.False(_meetingService.CreateStandaloneMeeting(meetingsViewOnly, new CreateStandaloneMeetingRequest("No Create", CreateExternalShareLink: false)).IsSuccess);
        Assert.True(_meetingService.GenerateMemberMeetingToken(internalRes.Value.Meeting.Id, meetingsViewOnly).IsSuccess);

        // Member with Meetings.Manage can lock and end another user's meeting
        var meetingsManager = new Employee
        {
            Id = "emp-meetings-manager",
            FirstName = "Meeting",
            LastName = "Manager",
            IsActive = true,
            Permissions = [AppPermissions.Meetings.View, AppPermissions.Meetings.Manage]
        };
        _employees.Save(meetingsManager);

        Assert.True(_meetingService.CanControlMeetingLifecycle(meetingsManager, internalRes.Value.Meeting));
        Assert.True(_meetingService.SetMeetingLocked(internalRes.Value.Meeting.Id, true, meetingsManager).IsSuccess);
        Assert.True(_meetingService.SetMeetingLocked(internalRes.Value.Meeting.Id, false, meetingsManager).IsSuccess);

        // Disabling Meetings feature blocks creation, blocks member tokens, and EndAllActiveMeetingsAsync closes active rooms
        profile.Meetings.Enabled = false;
        _companyProfile.Save(profile);

        var disabledCreate = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Disabled Feature",
            CreateExternalShareLink: false));
        Assert.False(disabledCreate.IsSuccess);
        Assert.Equal("MEETINGS_DISABLED", disabledCreate.Code);
        Assert.False(_meetingService.GenerateMemberMeetingToken(internalRes.Value.Meeting.Id, _host).IsSuccess);

        var endedCount = await _meetingService.EndAllActiveMeetingsAsync();
        Assert.Equal(1, endedCount);
        Assert.False(_meetings.GetById(internalRes.Value.Meeting.Id)!.IsActive);
    }

    [Fact]
    public async Task VoiceChannelInvite_CreatorLosingChatCreateInviteLinks_InvalidatesExistingLink()
    {
        var created = _meetingService.CreateVoiceChannelInvite(_host, new CreateVoiceChannelInviteRequest(_voiceChannel.Id));
        Assert.True(created.IsSuccess);
        var link = created.Value!.Share!.Link;

        Assert.True(_shareService.IsLinkCurrentlyActive(link));

        // Revoking Chat.CreateInviteLinks immediately invalidates the creator's active voice channel link
        _host.Permissions.Remove(AppPermissions.Chat.CreateInviteLinks);
        _employees.Save(_host);

        Assert.False(_shareService.IsLinkCurrentlyActive(link));
        Assert.Null(_shareService.ResolveActiveLinkByRawToken(created.Value.Share.RawToken));
        Assert.False((await _shareService.RedeemAsync(created.Value.Share.RawToken, null, "198.51.100.91")).IsSuccess);
    }

    [Fact]
    public void LockedStandaloneMeeting_BlocksNonHostLobbyAdmit_AndPreservesAlreadyConnectedMembersOnly()
    {
        var peer = new Employee
        {
            Id = "emp-peer-lock",
            FirstName = "Peer",
            LastName = "Member",
            IsActive = true,
            Permissions = [AppPermissions.Meetings.View, AppPermissions.Chat.Use]
        };
        _employees.Save(peer);

        var created = _meetingService.CreateStandaloneMeeting(_host, new CreateStandaloneMeetingRequest(
            Title: "Lock Test",
            RequireLobby: true,
            AllowAnyMemberToAdmit: true));
        Assert.True(created.IsSuccess);
        var meeting = created.Value!.Meeting!;
        var link = created.Value.Share!.Link;
        var roomKey = MeetingService.GetRoomKey(MeetingTargetKind.StandaloneMeeting, meeting.Id);

        _voiceState.NotifyVoiceMemberJoined(roomKey, peer.Id);
        Assert.True(_meetingService.CanModerateLinkLobby(peer, roomKey, link));

        // Locking meeting blocks non-host from admitting guests from lobby, while host can still admit
        Assert.True(_meetingService.SetMeetingLocked(meeting.Id, true, _host).IsSuccess);
        Assert.False(_meetingService.CanModerateLinkLobby(peer, roomKey, link));
        Assert.True(_meetingService.CanModerateLinkLobby(_host, roomKey, link));

        // New member joins are rejected when locked, but already-connected members remain authorized during sync
        var authDb = new Database(
            new HrContext(_employees, new TeamRepository(_disk, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = _tempDir }).Build()), null!),
            new CommunicationContext(_channels, null!, null!, null!, null!, null!, companyProfile: _companyProfile, meetingRooms: _meetings),
            new CoreContext(_companyProfile, null!, null!, _systemConfigs, null!, null!, externalShareLinks: _links, externalGuestSessions: _sessions));
        var meetingAuth = new MeetingAuthorizationService(authDb, _shareService, _voiceState, _defaultChatAuth, _defaultPrivacyService);
        Assert.False(meetingAuth.IsMemberAuthorizedForMeetingRoom(roomKey, peer, out _, allowIfLocked: false));
        Assert.True(meetingAuth.IsMemberAuthorizedForMeetingRoom(roomKey, peer, out _, allowIfLocked: true));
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
