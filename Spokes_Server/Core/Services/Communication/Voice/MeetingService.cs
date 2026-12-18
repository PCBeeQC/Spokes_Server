using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Livekit.Server.Sdk.Dotnet;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Services.Communication.Voice;

public sealed record CreateStandaloneMeetingRequest(
    string Title,
    bool RequireLobby = true,
    bool AllowGuestCamera = true,
    bool AllowGuestScreenShare = true,
    bool AllowGuestChat = true,
    bool AllowAnyMemberToAdmit = true,
    LinkLifetimeDuration? Expiry = null,
    int? AutoCloseWhenEmptyMinutes = 30,
    string? Passcode = null,
    bool UseShortCode = false,
    bool CreateExternalShareLink = true);

public sealed record CreateVoiceChannelInviteRequest(
    string ChannelId,
    bool RequireLobby = false,
    bool AllowGuestCamera = true,
    bool AllowGuestScreenShare = true,
    bool AllowGuestChat = true,
    bool AllowAnyMemberToAdmit = true,
    LinkLifetimeDuration? Expiry = null,
    int? AutoCloseWhenEmptyMinutes = 30,
    string? Passcode = null,
    bool UseShortCode = false);

public sealed record MeetingCreateResult(
    MeetingRoom? Meeting,
    ExternalShareCreateResult? Share);

/// <summary>
/// Canonical domain service managing standalone Teams-style <see cref="MeetingRoom"/> lifecycles,
/// existing Voice Channel guest invites, waiting-room (lobby) admission, LiveKit JWT minting with
/// least-privilege <see cref="VideoGrants"/>, host kick/lock/end controls, and empty-room auto-close.
/// </summary>
public class MeetingService
{
    private readonly MeetingRoomRepository _meetings;
    private readonly ExternalShareLinkRepository _shareLinks;
    private readonly ExternalGuestSessionRepository _guestSessions;
    private readonly ExternalShareService _shareService;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly VoiceStateService _voiceState;
    private readonly LiveKitService _liveKitService;
    private readonly MeetingAuthorizationService _authService;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly IVoiceBotService? _voiceBotService;
    private readonly IChatService? _chatService;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<MeetingService>? _logger;

    public event Action<string>? OnLobbyUpdated;
    public event Action<string>? OnMeetingStateChanged;

    public MeetingService(
        Database db,
        ExternalShareService shareService,
        VoiceStateService voiceState,
        LiveKitService liveKitService,
        MeetingAuthorizationService authService,
        IChatAuthorizationService chatAuth,
        IConfiguration? configuration = null,
        ILogger<MeetingService>? logger = null,
        IVoiceBotService? voiceBotService = null,
        IChatService? chatService = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _meetings = db.MeetingRooms ?? throw new ArgumentNullException(nameof(db));
        _shareLinks = db.ExternalShareLinks ?? throw new ArgumentNullException(nameof(db));
        _guestSessions = db.ExternalGuestSessions ?? throw new ArgumentNullException(nameof(db));
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _companyProfile = db.CompanyProfile ?? throw new ArgumentNullException(nameof(db));
        _channels = db.ChatChannels ?? throw new ArgumentNullException(nameof(db));
        _employees = db.Employees ?? throw new ArgumentNullException(nameof(db));
        _systemConfigs = db.SystemConfigs ?? throw new ArgumentNullException(nameof(db));
        _voiceState = voiceState ?? throw new ArgumentNullException(nameof(voiceState));
        _liveKitService = liveKitService ?? throw new ArgumentNullException(nameof(liveKitService));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _chatAuth = chatAuth ?? throw new ArgumentNullException(nameof(chatAuth));
        _configuration = configuration;
        _logger = logger;
        _voiceBotService = voiceBotService;
        _chatService = chatService;
    }

    public static string GetRoomKey(MeetingTargetKind targetKind, string resourceId) =>
        targetKind == MeetingTargetKind.StandaloneMeeting
            ? LiveKitService.GetMeetingRoomName(resourceId)
            : resourceId;

    public static string GetLiveKitRoomName(MeetingTargetKind targetKind, string resourceId) =>
        targetKind == MeetingTargetKind.StandaloneMeeting
            ? LiveKitService.GetMeetingRoomName(resourceId)
            : LiveKitService.GetRoomName(resourceId);

    public SpokesResult<MeetingCreateResult> CreateStandaloneMeeting(Employee? creator, CreateStandaloneMeetingRequest request)
    {
        if (request == null)
        {
            return SpokesResult<MeetingCreateResult>.Failure("Request is required.", "INVALID_REQUEST");
        }

        if (!_companyProfile.Get().IsMeetingsEnabled)
        {
            return SpokesResult<MeetingCreateResult>.Failure("Meetings are disabled by the server administrator.", "MEETINGS_DISABLED");
        }

        var liveCreator = DomainActorGuard.ResolveLiveActor(_employees, creator);
        if (liveCreator == null || !liveCreator.IsActiveUnsuspended || !liveCreator.HasEffectivePermission(AppPermissions.Meetings.Create, allowSuspended: false))
        {
            return SpokesResult<MeetingCreateResult>.Failure("Unauthorized.", "FORBIDDEN");
        }
        creator = liveCreator;

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? $"{creator.FullName}'s Meeting"
            : request.Title.Trim();
        if (title.Length > 100) title = title[..100];

        var meeting = new MeetingRoom
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title,
            HostEmployeeId = creator.Id,
            CreatedAtUtc = DateTime.UtcNow,
            AutoCloseWhenEmptyMinutes = request.AutoCloseWhenEmptyMinutes is > 0 ? request.AutoCloseWhenEmptyMinutes : null
        };

        // Persist first so MeetingShareProvider can validate existence
        _meetings.Save(meeting);

        if (!request.CreateExternalShareLink)
        {
            OnMeetingStateChanged?.Invoke(meeting.Id);
            return SpokesResult<MeetingCreateResult>.Success(new MeetingCreateResult(meeting, null));
        }

        var grantResult = CreateMeetingShareGrant(
            creator,
            resourceId: meeting.Id,
            label: meeting.Title,
            settings: new MeetingShareSettings
            {
                TargetKind = MeetingTargetKind.StandaloneMeeting,
                RequireLobby = request.RequireLobby,
                AllowGuestCamera = request.AllowGuestCamera,
                AllowGuestScreenShare = request.AllowGuestScreenShare,
                AllowGuestChat = request.AllowGuestChat,
                AllowAnyMemberToAdmit = request.AllowAnyMemberToAdmit,
                AutoCloseWhenEmptyMinutes = meeting.AutoCloseWhenEmptyMinutes
            },
            expiry: request.Expiry,
            defaultExpiry: new LinkLifetimeDuration { Value = 24, Unit = LinkLifetimeUnit.Hours },
            passcode: request.Passcode,
            useShortCode: request.UseShortCode);

        if (!grantResult.IsSuccess || grantResult.Value == null)
        {
            _meetings.Delete(meeting.Id);
            return SpokesResult<MeetingCreateResult>.Failure(
                grantResult.ErrorMessage ?? "Failed to create meeting link.",
                grantResult.Code ?? "CREATE_FAILED");
        }

        meeting.PrimaryShareLinkId = grantResult.Value.Link.Id;
        _meetings.Save(meeting);
        OnMeetingStateChanged?.Invoke(meeting.Id);

        return SpokesResult<MeetingCreateResult>.Success(new MeetingCreateResult(meeting, grantResult.Value));
    }

    public SpokesResult<MeetingCreateResult> CreateVoiceChannelInvite(Employee? creator, CreateVoiceChannelInviteRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ChannelId))
        {
            return SpokesResult<MeetingCreateResult>.Failure("Voice channel ID is required.", "INVALID_REQUEST");
        }

        var liveCreator = DomainActorGuard.ResolveLiveActor(_employees, creator);
        if (liveCreator == null || !liveCreator.IsActiveUnsuspended)
        {
            return SpokesResult<MeetingCreateResult>.Failure("Unauthorized.", "FORBIDDEN");
        }
        creator = liveCreator;

        if (!_shareService.GetConfig().AllowGuestVoiceChannelInvites)
        {
            return SpokesResult<MeetingCreateResult>.Failure("Guest invites for existing voice channels are disabled by the server administrator.", "VOICE_INVITES_DISABLED");
        }

        var channel = _channels.GetById(request.ChannelId);
        if (channel == null || !channel.IsVoiceChannel || channel.IsArchived)
        {
            return SpokesResult<MeetingCreateResult>.Failure("Voice channel not found.", "NOT_FOUND");
        }

        if (!_chatAuth.CanUserAccessChannel(channel, creator))
        {
            return SpokesResult<MeetingCreateResult>.Failure("You do not have access to this voice channel.", "FORBIDDEN");
        }

        if (!_chatAuth.CanUserCreateVoiceInviteLinks(channel, creator))
        {
            return SpokesResult<MeetingCreateResult>.Failure("Unauthorized.", "FORBIDDEN");
        }

        var grantResult = CreateMeetingShareGrant(
            creator,
            resourceId: channel.Id,
            label: $"Voice Invite: {channel.Name}",
            settings: new MeetingShareSettings
            {
                TargetKind = MeetingTargetKind.VoiceChannel,
                RequireLobby = request.RequireLobby,
                AllowGuestCamera = request.AllowGuestCamera,
                AllowGuestScreenShare = request.AllowGuestScreenShare,
                AllowGuestChat = request.AllowGuestChat,
                AllowAnyMemberToAdmit = request.AllowAnyMemberToAdmit,
                AutoCloseWhenEmptyMinutes = request.AutoCloseWhenEmptyMinutes is > 0 ? request.AutoCloseWhenEmptyMinutes : null
            },
            expiry: request.Expiry,
            defaultExpiry: new LinkLifetimeDuration { Value = 6, Unit = LinkLifetimeUnit.Hours },
            passcode: request.Passcode,
            useShortCode: request.UseShortCode);

        if (!grantResult.IsSuccess || grantResult.Value == null)
        {
            return SpokesResult<MeetingCreateResult>.Failure(
                grantResult.ErrorMessage ?? "Failed to create voice invite link.",
                grantResult.Code ?? "CREATE_FAILED");
        }

        return SpokesResult<MeetingCreateResult>.Success(new MeetingCreateResult(null, grantResult.Value));
    }

    private SpokesResult<ExternalShareCreateResult> CreateMeetingShareGrant(
        Employee creator,
        string resourceId,
        string label,
        MeetingShareSettings settings,
        LinkLifetimeDuration? expiry,
        LinkLifetimeDuration defaultExpiry,
        string? passcode,
        bool useShortCode)
    {
        var capabilities = BuildCapabilities(settings);
        var shareNode = System.Text.Json.JsonSerializer.SerializeToNode(settings)?.AsObject();
        var effectiveDuration = expiry ?? defaultExpiry;
        var expiryUtc = effectiveDuration.ComputeExpiryUtc(DateTime.UtcNow);

        return _shareService.CreateGrant(creator, new ExternalShareCreateRequest(
            ResourceType: ExternalShareCapabilities.ResourceTypeMeeting,
            ResourceId: resourceId,
            Capabilities: capabilities,
            Label: label,
            ExpiresAtUtc: expiryUtc,
            Passcode: passcode,
            UseShortCode: useShortCode,
            Settings: shareNode,
            NeverExpires: effectiveDuration.IsNever));
    }

    public PublicMeetingStateDto? BuildGuestMeetingState(ExternalShareLink grant, ExternalGuestSession session, string? fallbackBaseUri = null)
    {
        var settings = grant.GetSettings<MeetingShareSettings>();
        string title;
        bool isLocked = false;
        bool isEncryptedVoiceChannel = false;
        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            var meeting = _meetings.GetById(grant.ResourceId);
            if (meeting == null || !meeting.IsActive) return null;
            title = meeting.Title;
            isLocked = meeting.IsLocked;
        }
        else
        {
            var channel = _channels.GetById(grant.ResourceId);
            if (channel == null || !channel.IsVoiceChannel || channel.IsArchived) return null;
            title = channel.Name;
            isEncryptedVoiceChannel = channel.IsEncrypted;
        }

        var host = _employees.GetById(grant.CreatedByEmployeeId);
        var state = session.GetState<MeetingGuestSessionState>();
        var liveKitUrl = LiveKitService.ResolveClientWebSocketUrl(_configuration, _systemConfigs.Get(), fallbackBaseUri);

        return new PublicMeetingStateDto
        {
            ShareId = grant.Id,
            Title = title,
            HostDisplayName = host?.FullName ?? string.Empty,
            IsVoiceChannelInvite = settings.TargetKind == MeetingTargetKind.VoiceChannel,
            RequireLobby = settings.RequireLobby,
            IsLocked = isLocked,
            AllowGuestCamera = settings.AllowGuestCamera && grant.Capabilities.Contains(ExternalShareCapabilities.Meeting.PublishVideo),
            AllowGuestScreenShare = settings.AllowGuestScreenShare && grant.Capabilities.Contains(ExternalShareCapabilities.Meeting.ShareScreen),
            AllowGuestChat = !isEncryptedVoiceChannel && settings.AllowGuestChat && grant.Capabilities.Contains(ExternalShareCapabilities.Meeting.Chat),
            GuestSessionId = session.Id,
            GuestIdentity = LiveKitService.GetGuestParticipantIdentity(session.Id),
            DisplayName = session.DisplayName,
            LobbyStatus = state.LobbyStatus,
            LiveKitUrl = liveKitUrl
        };
    }

    public SpokesResult<PublicMeetingStateDto> RequestGuestConnect(
        ExternalShareLink grant,
        ExternalGuestSession session,
        string? displayName,
        string? fallbackBaseUri = null)
    {
        if (grant == null || session == null)
        {
            return SpokesResult<PublicMeetingStateDto>.Failure("This share link is invalid, expired, or has been revoked.", "LINK_INVALID");
        }

        if (!_authService.TryValidateLiveGuestSession(
                grant.Id,
                session.Id,
                requireAdmitted: false,
                verifyTargetAvailable: true,
                out var liveGrant,
                out var liveSession,
                out var errorCode,
                out var errorMessage) ||
            liveGrant == null ||
            liveSession == null)
        {
            return SpokesResult<PublicMeetingStateDto>.Failure(errorMessage, errorCode);
        }

        var settings = liveGrant.GetSettings<MeetingShareSettings>();
        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            var meeting = _meetings.GetById(liveGrant.ResourceId);
            if (meeting != null && meeting.IsLocked)
            {
                var existing = liveSession.GetState<MeetingGuestSessionState>();
                if (existing.LobbyStatus != MeetingLobbyStatus.Admitted)
                {
                    return SpokesResult<PublicMeetingStateDto>.Failure("This meeting is locked by the host.", "MEETING_LOCKED");
                }
            }
        }

        var sessionState = liveSession.GetState<MeetingGuestSessionState>();

        if (sessionState.LobbyStatus == MeetingLobbyStatus.Kicked)
        {
            return SpokesResult<PublicMeetingStateDto>.Failure("You were removed from this meeting by the host.", "GUEST_KICKED");
        }

        if (sessionState.LobbyStatus == MeetingLobbyStatus.Denied)
        {
            return SpokesResult<PublicMeetingStateDto>.Failure("Host denied entry to this meeting.", "GUEST_DENIED");
        }

        var cleanName = ExternalShareService.SanitizeDisplayName(displayName);
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            cleanName = "Guest";
        }

        liveSession.DisplayName = cleanName;

        if (sessionState.LobbyStatus != MeetingLobbyStatus.Admitted)
        {
            sessionState.RequestedJoinAtUtc = DateTime.UtcNow;
            if (!settings.RequireLobby)
            {
                sessionState.LobbyStatus = MeetingLobbyStatus.Admitted;
                sessionState.AdmittedAtUtc = DateTime.UtcNow;
            }
            else
            {
                sessionState.LobbyStatus = MeetingLobbyStatus.Pending;
            }
            liveSession.SetState(sessionState);
        }

        _guestSessions.Save(liveSession);

        var roomKey = GetRoomKey(settings.TargetKind, liveGrant.ResourceId);
        var guestIdentity = LiveKitService.GetGuestParticipantIdentity(liveSession.Id);
        _voiceState.SetGuestParticipantDisplayName(roomKey, guestIdentity, cleanName);

        OnLobbyUpdated?.Invoke(roomKey);

        var dto = BuildGuestMeetingState(liveGrant, liveSession, fallbackBaseUri);
        return dto != null
            ? SpokesResult<PublicMeetingStateDto>.Success(dto)
            : SpokesResult<PublicMeetingStateDto>.Failure("Meeting unavailable.", "MEETING_UNAVAILABLE");
    }

    public SpokesResult CancelGuestLobbyRequest(ExternalShareLink grant, ExternalGuestSession session)
    {
        if (grant == null || session == null)
        {
            return SpokesResult.Failure("Invalid session.", "INVALID_SESSION");
        }

        var sessionState = session.GetState<MeetingGuestSessionState>();
        if (sessionState.LobbyStatus != MeetingLobbyStatus.Pending)
        {
            return SpokesResult.Success();
        }

        sessionState.LobbyStatus = MeetingLobbyStatus.NotRequested;
        sessionState.RequestedJoinAtUtc = null;
        session.SetState(sessionState);
        _guestSessions.Save(session);

        var settings = grant.GetSettings<MeetingShareSettings>();
        var roomKey = GetRoomKey(settings.TargetKind, grant.ResourceId);
        OnLobbyUpdated?.Invoke(roomKey);
        return SpokesResult.Success();
    }

    public async Task<SpokesResult<Spokes_Server.Core.Models.Communication.ChatMessage>> SendGuestVoiceChannelMessageAsync(
        ExternalShareLink grant,
        ExternalGuestSession session,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (_chatService == null)
        {
            return SpokesResult<Spokes_Server.Core.Models.Communication.ChatMessage>.Failure("Chat service is unavailable.", "CHAT_UNAVAILABLE");
        }

        var liveGrant = grant == null ? null : _shareLinks.GetById(grant.Id);
        var liveSession = session == null ? null : _guestSessions.GetById(session.Id);
        if (liveGrant == null ||
            liveSession == null ||
            !string.Equals(liveSession.ShareLinkId, liveGrant.Id, StringComparison.Ordinal) ||
            !_shareService.IsLinkCurrentlyActive(liveGrant) ||
            !liveSession.IsActiveAt(DateTime.UtcNow))
        {
            return SpokesResult<Spokes_Server.Core.Models.Communication.ChatMessage>.Failure("Your guest session is no longer active.", "SESSION_INVALID");
        }

        var sessionState = liveSession.GetState<MeetingGuestSessionState>();
        if (sessionState.LobbyStatus != MeetingLobbyStatus.Admitted)
        {
            return SpokesResult<Spokes_Server.Core.Models.Communication.ChatMessage>.Failure("You must be admitted to the voice channel before sending messages.", "LOBBY_PENDING");
        }

        var settings = liveGrant.GetSettings<MeetingShareSettings>();
        if (settings.TargetKind != MeetingTargetKind.VoiceChannel)
        {
            return SpokesResult<Spokes_Server.Core.Models.Communication.ChatMessage>.Failure("Persistent channel chat is only available for voice channel invites.", "INVALID_TARGET");
        }

        if (!settings.AllowGuestChat || !liveGrant.Capabilities.Contains(ExternalShareCapabilities.Meeting.Chat))
        {
            return SpokesResult<Spokes_Server.Core.Models.Communication.ChatMessage>.Failure("Chat is disabled for this invite link.", "CHAT_DISABLED");
        }

        var guestIdentity = LiveKitService.GetGuestParticipantIdentity(liveSession.Id);
        var displayName = string.IsNullOrWhiteSpace(liveSession.DisplayName) ? "Guest" : liveSession.DisplayName;
        return await _chatService.SendGuestVoiceChannelMessageAsync(
            liveGrant.ResourceId,
            guestIdentity,
            displayName,
            content,
            cancellationToken);
    }

    public static TimeSpan? ComputeGuestTokenTtl(ExternalShareLink grant, ExternalGuestSession session)
    {
        var maxTtl = TimeSpan.FromHours(4);
        var now = DateTime.UtcNow;

        DateTime? earliestExpiry = session.ExpiresAtUtc;
        if (grant.ExpiresAtUtc.HasValue && (!earliestExpiry.HasValue || grant.ExpiresAtUtc.Value < earliestExpiry.Value))
        {
            earliestExpiry = grant.ExpiresAtUtc.Value;
        }

        if (!earliestExpiry.HasValue)
        {
            return maxTtl;
        }

        var remaining = earliestExpiry.Value - now;
        if (remaining <= TimeSpan.Zero) return null;
        return remaining < maxTtl ? remaining : maxTtl;
    }

    public SpokesResult<PublicMeetingJoinTokenDto> GenerateGuestLiveKitToken(
        ExternalShareLink grant,
        ExternalGuestSession session,
        string? fallbackBaseUri = null)
    {
        if (grant == null || session == null)
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("Your guest session is no longer active.", "SESSION_INVALID");
        }

        if (!_authService.TryValidateLiveGuestSession(
                grant.Id,
                session.Id,
                requireAdmitted: true,
                verifyTargetAvailable: true,
                out var liveGrant,
                out var liveSession,
                out var errorCode,
                out var errorMessage) ||
            liveGrant == null ||
            liveSession == null)
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure(errorMessage, errorCode);
        }

        var tokenTtl = ComputeGuestTokenTtl(liveGrant, liveSession);
        if (!tokenTtl.HasValue)
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("This share link has expired.", "LINK_INVALID");
        }

        var settings = liveGrant.GetSettings<MeetingShareSettings>();

        var sysConfig = _systemConfigs.Get();
        var apiKey = sysConfig.LiveKitApiKey ?? string.Empty;
        var apiSecret = sysConfig.LiveKitApiSecret ?? string.Empty;
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("Voice server is not configured.", "LIVEKIT_NOT_CONFIGURED");
        }

        var roomName = GetLiveKitRoomName(settings.TargetKind, liveGrant.ResourceId);
        var roomKey = GetRoomKey(settings.TargetKind, liveGrant.ResourceId);
        var guestIdentity = LiveKitService.GetGuestParticipantIdentity(liveSession.Id);
        var displayName = string.IsNullOrWhiteSpace(liveSession.DisplayName) ? "Guest" : liveSession.DisplayName;

        _voiceState.SetGuestParticipantDisplayName(roomKey, guestIdentity, displayName);

        var publishSources = new List<string> { "microphone" };
        if (settings.AllowGuestCamera && liveGrant.Capabilities.Contains(ExternalShareCapabilities.Meeting.PublishVideo))
        {
            publishSources.Add("camera");
        }
        if (settings.AllowGuestScreenShare && liveGrant.Capabilities.Contains(ExternalShareCapabilities.Meeting.ShareScreen))
        {
            publishSources.Add("screen_share");
            publishSources.Add("screen_share_audio");
        }

        var voiceSessionId = Guid.NewGuid().ToString("N");
        var metadataJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            isGuest = true,
            shareId = liveGrant.Id,
            guestSessionId = liveSession.Id,
            displayName,
            VoiceSessionId = voiceSessionId
        });

        var jwt = LiveKitService.MintAccessTokenJwt(
            apiKey,
            apiSecret,
            guestIdentity,
            displayName,
            new VideoGrants
            {
                RoomJoin = true,
                Room = roomName,
                CanPublish = true,
                CanPublishSources = publishSources,
                CanPublishData = settings.AllowGuestChat && liveGrant.Capabilities.Contains(ExternalShareCapabilities.Meeting.Chat),
                CanSubscribe = true
            },
            metadataJson,
            tokenTtl.Value);

        var liveKitUrl = LiveKitService.ResolveClientWebSocketUrl(_configuration, sysConfig, fallbackBaseUri);

        return SpokesResult<PublicMeetingJoinTokenDto>.Success(new PublicMeetingJoinTokenDto
        {
            Token = jwt,
            LiveKitUrl = liveKitUrl,
            RoomName = roomName,
            GuestIdentity = guestIdentity,
            DisplayName = displayName
        });
    }

    public SpokesResult<PublicMeetingJoinTokenDto> GenerateMemberMeetingToken(
        string meetingId,
        Employee? member,
        string? voiceSessionId = null,
        string? fallbackBaseUri = null)
    {
        if (!_companyProfile.Get().IsMeetingsEnabled)
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("Meetings are disabled by the server administrator.", "MEETINGS_DISABLED");
        }

        var liveMember = member == null ? null : _employees.GetById(member.Id);
        if (liveMember == null ||
            !liveMember.IsActiveUnsuspended ||
            (!liveMember.HasEffectivePermission(AppPermissions.Meetings.View, allowSuspended: false) &&
             !MeetingAuthorizationService.CanManageAllMeetings(liveMember)))
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("Unauthorized.", "FORBIDDEN");
        }

        var meeting = _meetings.GetById(meetingId);
        if (meeting == null || !meeting.IsActive)
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("Meeting not found or has ended.", "NOT_FOUND");
        }

        if (!CanDiscoverMeeting(liveMember, meeting))
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("You do not have permission to join this meeting.", "FORBIDDEN");
        }

        if (meeting.IsLocked && !CanControlMeetingLifecycle(liveMember, meeting))
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("This meeting is locked by the host.", "MEETING_LOCKED");
        }

        var sysConfig = _systemConfigs.Get();
        var apiKey = sysConfig.LiveKitApiKey ?? string.Empty;
        var apiSecret = sysConfig.LiveKitApiSecret ?? string.Empty;
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
        {
            return SpokesResult<PublicMeetingJoinTokenDto>.Failure("Voice server is not configured.", "LIVEKIT_NOT_CONFIGURED");
        }

        var roomName = LiveKitService.GetMeetingRoomName(meeting.Id);
        var metadataJson = new VoiceParticipantMetadata
        {
            AvatarUrl = string.Empty,
            VoiceSessionId = voiceSessionId?.Trim() ?? string.Empty
        }.ToJson();

        var jwt = LiveKitService.MintAccessTokenJwt(
            apiKey,
            apiSecret,
            liveMember.Id,
            liveMember.FullName,
            new VideoGrants
            {
                RoomJoin = true,
                Room = roomName,
                CanPublish = true,
                CanPublishData = true,
                CanSubscribe = true
            },
            metadataJson);

        return SpokesResult<PublicMeetingJoinTokenDto>.Success(new PublicMeetingJoinTokenDto
        {
            Token = jwt,
            LiveKitUrl = LiveKitService.ResolveClientWebSocketUrl(_configuration, sysConfig, fallbackBaseUri),
            RoomName = roomName,
            GuestIdentity = liveMember.Id,
            DisplayName = liveMember.FullName
        });
    }

    public List<MeetingLobbyEntry> GetPendingLobbyEntries(string roomKey)
    {
        if (string.IsNullOrWhiteSpace(roomKey)) return [];
        bool isStandalone = LiveKitService.TryExtractMeetingIdFromRoomName(roomKey, out var meetingId);
        var resourceId = isStandalone ? meetingId : roomKey;
        var targetKind = isStandalone ? MeetingTargetKind.StandaloneMeeting : MeetingTargetKind.VoiceChannel;

        var activeLinks = _shareLinks.GetActiveByResource(ExternalShareCapabilities.ResourceTypeMeeting, resourceId)
            .Where(l => l.GetSettings<MeetingShareSettings>().TargetKind == targetKind)
            .ToList();

        var entries = new List<MeetingLobbyEntry>();
        foreach (var link in activeLinks)
        {
            foreach (var session in _guestSessions.GetActiveByShareLinkId(link.Id))
            {
                var st = session.GetState<MeetingGuestSessionState>();
                if (st.LobbyStatus == MeetingLobbyStatus.Pending)
                {
                    entries.Add(new MeetingLobbyEntry(
                        session.Id,
                        link.Id,
                        roomKey,
                        string.IsNullOrWhiteSpace(session.DisplayName) ? "Guest" : session.DisplayName,
                        st.RequestedJoinAtUtc ?? session.CreatedAtUtc,
                        st.LobbyStatus));
                }
            }
        }

        return entries.OrderBy(e => e.RequestedAtUtc).ToList();
    }

    public bool CanControlMeetingLifecycle(Employee? actor, MeetingRoom? meeting) =>
        _authService.CanControlMeetingLifecycle(actor, meeting);

    public bool CanDiscoverMeeting(Employee? viewer, MeetingRoom? meeting) =>
        _authService.CanDiscoverMeeting(viewer, meeting);

    public bool CanModerateLinkLobby(Employee? actor, string roomKey, ExternalShareLink? link) =>
        _authService.CanModerateLinkLobby(actor, roomKey, link);

    public bool CanModerateRoom(Employee? actor, string roomKey) =>
        _authService.CanModerateRoom(actor, roomKey);

    public SpokesResult AdmitGuest(string guestSessionId, Employee? moderator)
    {
        var session = _guestSessions.GetById(guestSessionId);
        if (session == null || !session.IsActive)
        {
            return SpokesResult.Failure("Guest session not found or expired.", "NOT_FOUND");
        }

        var link = _shareLinks.GetById(session.ShareLinkId);
        if (link == null || !_shareService.IsLinkCurrentlyActive(link))
        {
            return SpokesResult.Failure("Share link is no longer active.", "LINK_INVALID");
        }

        var settings = link.GetSettings<MeetingShareSettings>();
        var roomKey = GetRoomKey(settings.TargetKind, link.ResourceId);
        if (!CanModerateLinkLobby(moderator, roomKey, link))
        {
            return SpokesResult.Failure("You do not have permission to admit guests in this room.", "FORBIDDEN");
        }

        var st = session.GetState<MeetingGuestSessionState>();
        st.LobbyStatus = MeetingLobbyStatus.Admitted;
        st.AdmittedAtUtc = DateTime.UtcNow;
        st.AdmittedByEmployeeId = moderator?.Id;
        session.SetState(st);
        _guestSessions.Save(session);

        OnLobbyUpdated?.Invoke(roomKey);
        return SpokesResult.Success();
    }

    /// <summary>
    /// Resolves the canonical reason why a guest's meeting session ended based on
    /// persisted lobby status and revocation reason.
    /// </summary>
    public static MeetingGuestEndedReason ResolveGuestEndedReason(
        ExternalGuestSession? session,
        MeetingGuestEndedReason defaultReason = MeetingGuestEndedReason.Disconnected)
    {
        if (session == null)
        {
            return defaultReason;
        }

        var lobbyStatus = session.GetState<MeetingGuestSessionState>().LobbyStatus;
        if (lobbyStatus == MeetingLobbyStatus.Kicked ||
            string.Equals(session.RevocationReason, ExternalShareRevocationReasons.KickedByHost, StringComparison.Ordinal))
        {
            return MeetingGuestEndedReason.Kicked;
        }

        if (lobbyStatus == MeetingLobbyStatus.Denied ||
            string.Equals(session.RevocationReason, ExternalShareRevocationReasons.LobbyDenied, StringComparison.Ordinal))
        {
            return MeetingGuestEndedReason.Declined;
        }

        if (string.Equals(session.RevocationReason, ExternalShareRevocationReasons.GrantRevoked, StringComparison.Ordinal))
        {
            return MeetingGuestEndedReason.LinkRevoked;
        }

        return defaultReason;
    }

    public async Task<SpokesResult> DenyGuestAsync(string guestSessionId, Employee? moderator, CancellationToken cancellationToken = default)
    {
        var session = _guestSessions.GetById(guestSessionId);
        if (session == null) return SpokesResult.Failure("Guest session not found.", "NOT_FOUND");

        var link = _shareLinks.GetById(session.ShareLinkId);
        if (link == null) return SpokesResult.Failure("Share link not found.", "NOT_FOUND");

        var settings = link.GetSettings<MeetingShareSettings>();
        var roomKey = GetRoomKey(settings.TargetKind, link.ResourceId);
        if (!CanModerateLinkLobby(moderator, roomKey, link))
        {
            return SpokesResult.Failure("Forbidden.", "FORBIDDEN");
        }

        var st = session.GetState<MeetingGuestSessionState>();
        st.LobbyStatus = MeetingLobbyStatus.Denied;
        session.SetState(st);
        _guestSessions.Save(session);

        await _shareService.RevokeGuestSessionAsync(session.Id, ExternalShareRevocationReasons.LobbyDenied, cancellationToken);
        OnLobbyUpdated?.Invoke(roomKey);
        return SpokesResult.Success();
    }

    public async Task<SpokesResult> KickGuestAsync(string roomKey, string guestIdentity, Employee? moderator, CancellationToken cancellationToken = default)
    {
        var liveModerator = DomainActorGuard.ResolveLiveActor(_employees, moderator);
        if (liveModerator is not { IsActiveUnsuspended: true } || string.IsNullOrWhiteSpace(roomKey))
        {
            return SpokesResult.Failure("Forbidden.", "FORBIDDEN");
        }
        moderator = liveModerator;

        if (!LiveKitService.TryExtractGuestSessionId(guestIdentity, out var guestSessionId))
        {
            return SpokesResult.Failure("Target participant is not an external guest.", "INVALID_TARGET");
        }

        var session = _guestSessions.GetById(guestSessionId);
        var link = session != null ? _shareLinks.GetById(session.ShareLinkId) : null;
        if (session != null && link != null)
        {
            var settings = link.GetSettings<MeetingShareSettings>();
            var boundRoomKey = GetRoomKey(settings.TargetKind, link.ResourceId);
            if (!string.Equals(boundRoomKey, roomKey, StringComparison.Ordinal))
            {
                return SpokesResult.Failure("Target guest does not belong to this room.", "FORBIDDEN");
            }
        }

        if (!_authService.CanKickGuestFromRoom(moderator, roomKey, link))
        {
            return SpokesResult.Failure("Forbidden.", "FORBIDDEN");
        }

        if (session != null)
        {
            var st = session.GetState<MeetingGuestSessionState>();
            st.LobbyStatus = MeetingLobbyStatus.Kicked;
            session.SetState(st);
            _guestSessions.Save(session);
            await _shareService.RevokeGuestSessionAsync(session.Id, ExternalShareRevocationReasons.KickedByHost, cancellationToken);
        }
        else
        {
            var sysConfig = _systemConfigs.Get();
            var roomName = LiveKitService.TryExtractMeetingIdFromRoomName(roomKey, out _)
                ? roomKey
                : LiveKitService.GetRoomName(roomKey);
            await _liveKitService.RemoveParticipantByRoomNameAsync(
                roomName, guestIdentity, sysConfig.LiveKitApiKey ?? string.Empty, sysConfig.LiveKitApiSecret ?? string.Empty, cancellationToken);
        }

        OnLobbyUpdated?.Invoke(roomKey);
        return SpokesResult.Success();
    }

    public SpokesResult SetMeetingLocked(string meetingId, bool isLocked, Employee? actor)
    {
        var meeting = _meetings.GetById(meetingId);
        if (meeting == null || !meeting.IsActive)
        {
            return SpokesResult.Failure("Meeting not found.", "NOT_FOUND");
        }

        if (!CanControlMeetingLifecycle(actor, meeting))
        {
            return SpokesResult.Failure("Forbidden.", "FORBIDDEN");
        }

        var roomKey = LiveKitService.GetMeetingRoomName(meeting.Id);
        meeting.IsLocked = isLocked;
        _meetings.Save(meeting);
        OnMeetingStateChanged?.Invoke(meeting.Id);
        OnLobbyUpdated?.Invoke(roomKey);
        return SpokesResult.Success();
    }

    public async Task<SpokesResult> EndMeetingAsync(string meetingId, Employee? actor, bool isSystemCleanup = false, CancellationToken cancellationToken = default)
    {
        var meeting = _meetings.GetById(meetingId);
        if (meeting == null)
        {
            return SpokesResult.Failure("Meeting not found.", "NOT_FOUND");
        }

        var roomKey = LiveKitService.GetMeetingRoomName(meeting.Id);
        if (!isSystemCleanup && !CanControlMeetingLifecycle(actor, meeting))
        {
            return SpokesResult.Failure("Forbidden.", "FORBIDDEN");
        }

        if (meeting.EndedAtUtc == null)
        {
            meeting.EndedAtUtc = DateTime.UtcNow;
            _meetings.Save(meeting);
        }

        await _shareService.RevokeAllActiveGrantsForResourceAsync(
            ExternalShareCapabilities.ResourceTypeMeeting,
            meeting.Id,
            "MeetingEnded",
            cancellationToken);

        if (_voiceBotService != null)
        {
            try
            {
                await _voiceBotService.LeaveRoomAsync(roomKey, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[MeetingService] Failed to disconnect VoiceBot before deleting meeting room {RoomKey}.", roomKey);
            }
        }

        var sysConfig = _systemConfigs.Get();
        await _liveKitService.DeleteRoomAsync(
            LiveKitService.GetMeetingRoomName(meeting.Id),
            sysConfig.LiveKitApiKey ?? string.Empty,
            sysConfig.LiveKitApiSecret ?? string.Empty,
            cancellationToken);

        OnMeetingStateChanged?.Invoke(meeting.Id);
        OnLobbyUpdated?.Invoke(roomKey);
        return SpokesResult.Success();
    }

    public async Task<int> EndAllActiveMeetingsAsync(CancellationToken cancellationToken = default)
    {
        int ended = 0;
        foreach (var meeting in _meetings.GetActiveAll().ToList())
        {
            var res = await EndMeetingAsync(meeting.Id, actor: null, isSystemCleanup: true, cancellationToken);
            if (res.IsSuccess)
            {
                ended++;
            }
        }

        return ended;
    }

    public void NotifyMeetingRoomOccupancyChanged(string meetingId, int participantCount)
    {
        var meeting = _meetings.GetById(meetingId);
        if (meeting == null || !meeting.IsActive) return;

        if (participantCount > 0)
        {
            bool changed = !meeting.HasEverHadParticipant || meeting.LastEmptySinceUtc != null;
            meeting.HasEverHadParticipant = true;
            meeting.LastEmptySinceUtc = null;
            if (changed) _meetings.Save(meeting);
        }
        else if (meeting.HasEverHadParticipant && meeting.LastEmptySinceUtc == null)
        {
            meeting.LastEmptySinceUtc = DateTime.UtcNow;
            _meetings.Save(meeting);
        }

        OnMeetingStateChanged?.Invoke(meetingId);
    }

    public async Task<int> RunIdleAndExpiryCleanupAsync(CancellationToken cancellationToken = default)
    {
        int closed = 0;
        var now = DateTime.UtcNow;

        foreach (var meeting in _meetings.GetActiveAll())
        {
            var primaryLink = _shareLinks.GetById(meeting.PrimaryShareLinkId);
            bool primaryLinkDead = primaryLink != null && !primaryLink.IsActiveAt(now);
            bool idleExpired = meeting.AutoCloseWhenEmptyMinutes.HasValue
                && meeting.HasEverHadParticipant
                && meeting.LastEmptySinceUtc.HasValue
                && meeting.LastEmptySinceUtc.Value.AddMinutes(meeting.AutoCloseWhenEmptyMinutes.Value) <= now;

            if (primaryLinkDead || idleExpired)
            {
                _logger?.LogInformation(
                    "[MeetingService] Auto-closing meeting {MeetingId} (expired={Expired}, idle={Idle}).",
                    meeting.Id, primaryLinkDead, idleExpired);
                await EndMeetingAsync(meeting.Id, actor: null, isSystemCleanup: true, cancellationToken);
                closed++;
            }
        }

        await _shareService.ScrubExpiredGrantsAsync(cancellationToken);
        _shareService.PurgeExpiredSessions();
        return closed;
    }

    private static List<string> BuildCapabilities(MeetingShareSettings settings)
    {
        var caps = new List<string>
        {
            ExternalShareCapabilities.Meeting.Join,
            ExternalShareCapabilities.Meeting.PublishAudio
        };
        if (settings.AllowGuestCamera) caps.Add(ExternalShareCapabilities.Meeting.PublishVideo);
        if (settings.AllowGuestScreenShare) caps.Add(ExternalShareCapabilities.Meeting.ShareScreen);
        if (settings.AllowGuestChat) caps.Add(ExternalShareCapabilities.Meeting.Chat);
        return caps;
    }
}
