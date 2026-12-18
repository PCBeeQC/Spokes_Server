using System;
using System.Linq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Services.Communication.Voice;

/// <summary>
/// Single canonical authorization owner for standalone meetings, voice-channel guest invite links,
/// guest lobby moderation, and LiveKit room/token access across <see cref="MeetingService"/> and
/// <see cref="VoiceChannelService"/>.
/// </summary>
public class MeetingAuthorizationService
{
    private readonly MeetingRoomRepository _meetings;
    private readonly ExternalShareLinkRepository _shareLinks;
    private readonly ExternalGuestSessionRepository _guestSessions;
    private readonly ExternalShareService _shareService;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly VoiceStateService _voiceState;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly IUserPrivacyService _privacyService;

    public MeetingAuthorizationService(
        Database db,
        ExternalShareService shareService,
        VoiceStateService voiceState,
        IChatAuthorizationService chatAuth,
        IUserPrivacyService privacyService)
    {
        ArgumentNullException.ThrowIfNull(db);
        _meetings = db.MeetingRooms ?? throw new ArgumentNullException(nameof(db));
        _shareLinks = db.ExternalShareLinks ?? throw new ArgumentNullException(nameof(db));
        _guestSessions = db.ExternalGuestSessions ?? throw new ArgumentNullException(nameof(db));
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _companyProfile = db.CompanyProfile ?? throw new ArgumentNullException(nameof(db));
        _channels = db.ChatChannels ?? throw new ArgumentNullException(nameof(db));
        _employees = db.Employees ?? throw new ArgumentNullException(nameof(db));
        _voiceState = voiceState ?? throw new ArgumentNullException(nameof(voiceState));
        _chatAuth = chatAuth ?? throw new ArgumentNullException(nameof(chatAuth));
        _privacyService = privacyService ?? throw new ArgumentNullException(nameof(privacyService));
    }

    public static bool CanManageAllMeetings(Employee? actor) =>
        actor is { IsActiveUnsuspended: true } &&
        (actor.IsEffectiveAdmin || actor.HasEffectivePermission(AppPermissions.Meetings.Manage, allowSuspended: false));

    public static bool CanControlMeetingLifecycleStatic(Employee? actor, MeetingRoom? meeting)
    {
        if (actor is not { IsActiveUnsuspended: true } || meeting == null)
        {
            return false;
        }

        return CanManageAllMeetings(actor) ||
               string.Equals(meeting.HostEmployeeId, actor.Id, StringComparison.Ordinal);
    }

    public static bool CanDiscoverMeetingStatic(
        Employee? viewer,
        MeetingRoom? meeting,
        EmployeeRepository employees,
        IUserPrivacyService? privacyService)
    {
        if (viewer is not { IsActiveUnsuspended: true } || meeting == null)
        {
            return false;
        }

        if (CanControlMeetingLifecycleStatic(viewer, meeting))
        {
            return true;
        }

        if (!viewer.HasEffectivePermission(AppPermissions.Meetings.View, allowSuspended: false))
        {
            return false;
        }

        var host = string.IsNullOrWhiteSpace(meeting.HostEmployeeId)
            ? null
            : employees.GetById(meeting.HostEmployeeId);
        return host != null && (privacyService == null || privacyService.CanDiscoverUser(viewer, host));
    }

    public bool CanControlMeetingLifecycle(Employee? actor, MeetingRoom? meeting)
    {
        var liveActor = DomainActorGuard.ResolveLiveActor(_employees, actor);
        return CanControlMeetingLifecycleStatic(liveActor, meeting);
    }

    public bool CanDiscoverMeeting(Employee? viewer, MeetingRoom? meeting)
    {
        var liveViewer = DomainActorGuard.ResolveLiveActor(_employees, viewer);
        return CanDiscoverMeetingStatic(liveViewer, meeting, _employees, _privacyService);
    }

    public bool IsMemberAuthorizedForMeetingRoom(string roomKey, Employee? member, out MeetingRoom? meeting, bool allowIfLocked = false)
    {
        meeting = null;
        if (!LiveKitService.TryExtractMeetingIdFromRoomName(roomKey, out var meetingId))
        {
            return false;
        }

        if (!_companyProfile.Get().IsMeetingsEnabled)
        {
            return false;
        }

        var liveMember = member == null ? null : _employees.GetById(member.Id);
        if (liveMember is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        meeting = _meetings.GetById(meetingId);
        if (meeting == null || !meeting.IsActive)
        {
            return false;
        }

        if (!CanDiscoverMeeting(liveMember, meeting))
        {
            return false;
        }

        return allowIfLocked || !meeting.IsLocked || CanControlMeetingLifecycleStatic(liveMember, meeting);
    }

    public bool TryValidateLiveGuestSession(
        string? shareLinkId,
        string? guestSessionId,
        bool requireAdmitted,
        bool verifyTargetAvailable,
        out ExternalShareLink? liveGrant,
        out ExternalGuestSession? liveSession,
        out string errorCode,
        out string errorMessage)
    {
        liveGrant = string.IsNullOrWhiteSpace(shareLinkId) ? null : _shareLinks.GetById(shareLinkId);
        liveSession = string.IsNullOrWhiteSpace(guestSessionId) ? null : _guestSessions.GetById(guestSessionId);
        if (liveGrant == null ||
            liveSession == null ||
            !string.Equals(liveSession.ShareLinkId, liveGrant.Id, StringComparison.Ordinal) ||
            !_shareService.IsLinkCurrentlyActive(liveGrant))
        {
            liveGrant = null;
            liveSession = null;
            errorCode = "LINK_INVALID";
            errorMessage = "This share link is invalid, expired, or has been revoked.";
            return false;
        }

        if (!liveSession.IsActiveAt(DateTime.UtcNow))
        {
            errorCode = "SESSION_INVALID";
            errorMessage = "Your guest session is no longer active.";
            return false;
        }

        if (requireAdmitted && liveSession.GetState<MeetingGuestSessionState>().LobbyStatus != MeetingLobbyStatus.Admitted)
        {
            errorCode = "LOBBY_PENDING";
            errorMessage = "Waiting for host approval.";
            return false;
        }

        if (verifyTargetAvailable)
        {
            var settings = liveGrant.GetSettings<MeetingShareSettings>();
            if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
            {
                var meeting = _meetings.GetById(liveGrant.ResourceId);
                if (meeting == null || !meeting.IsActive)
                {
                    errorCode = "MEETING_ENDED";
                    errorMessage = "This meeting has ended.";
                    return false;
                }
            }
            else
            {
                var channel = _channels.GetById(liveGrant.ResourceId);
                if (channel == null || !channel.IsVoiceChannel || channel.IsArchived)
                {
                    errorCode = "NOT_FOUND";
                    errorMessage = "This voice channel is no longer available.";
                    return false;
                }
            }
        }

        errorCode = string.Empty;
        errorMessage = string.Empty;
        return true;
    }

    public bool IsGuestAuthorizedForRoom(string roomKey, string guestIdentity)
    {
        if (string.IsNullOrWhiteSpace(roomKey) ||
            !LiveKitService.TryExtractGuestSessionId(guestIdentity, out var guestSessionId))
        {
            return false;
        }

        var session = _guestSessions.GetById(guestSessionId);
        if (session == null ||
            !TryValidateLiveGuestSession(
                session.ShareLinkId,
                session.Id,
                requireAdmitted: true,
                verifyTargetAvailable: true,
                out var link,
                out _,
                out _,
                out _) ||
            link == null)
        {
            return false;
        }

        var boundRoomKey = MeetingService.GetRoomKey(link.GetSettings<MeetingShareSettings>().TargetKind, link.ResourceId);
        return string.Equals(boundRoomKey, roomKey, StringComparison.Ordinal);
    }

    public bool CanModerateLinkLobby(Employee? actor, string roomKey, ExternalShareLink? link)
    {
        var liveActor = DomainActorGuard.ResolveLiveActor(_employees, actor);
        if (liveActor is not { IsActiveUnsuspended: true } || string.IsNullOrWhiteSpace(roomKey) || link == null)
        {
            return false;
        }

        var settings = link.GetSettings<MeetingShareSettings>();
        if (!string.Equals(MeetingService.GetRoomKey(settings.TargetKind, link.ResourceId), roomKey, StringComparison.Ordinal))
        {
            return false;
        }

        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            var meeting = _meetings.GetById(link.ResourceId);
            if (meeting == null || !meeting.IsActive) return false;
            if (CanControlMeetingLifecycleStatic(liveActor, meeting)) return true;

            return !meeting.IsLocked &&
                   settings.AllowAnyMemberToAdmit &&
                   CanDiscoverMeetingStatic(liveActor, meeting, _employees, _privacyService) &&
                   _voiceState.GetVoiceParticipants(roomKey).Contains(liveActor.Id);
        }

        return CanModerateVoiceChannel(liveActor, link.ResourceId, channel =>
            string.Equals(link.CreatedByEmployeeId, liveActor.Id, StringComparison.Ordinal) ||
            (settings.AllowAnyMemberToAdmit && _voiceState.GetVoiceParticipants(roomKey).Contains(liveActor.Id)));
    }

    public bool CanModerateRoom(Employee? actor, string roomKey)
    {
        var liveActor = DomainActorGuard.ResolveLiveActor(_employees, actor);
        if (liveActor is not { IsActiveUnsuspended: true } || string.IsNullOrWhiteSpace(roomKey))
        {
            return false;
        }

        if (LiveKitService.TryExtractMeetingIdFromRoomName(roomKey, out var meetingId))
        {
            var meeting = _meetings.GetById(meetingId);
            if (meeting == null || !meeting.IsActive) return false;
            if (CanControlMeetingLifecycleStatic(liveActor, meeting)) return true;

            var links = _shareLinks.GetActiveByResource(ExternalShareCapabilities.ResourceTypeMeeting, meeting.Id);
            return links.Any(l => CanModerateLinkLobby(liveActor, roomKey, l));
        }

        var vcLinks = _shareLinks.GetActiveByResource(ExternalShareCapabilities.ResourceTypeMeeting, roomKey);
        return CanModerateVoiceChannel(liveActor, roomKey, _ =>
            vcLinks.Any(l => string.Equals(l.CreatedByEmployeeId, liveActor.Id, StringComparison.Ordinal)) ||
            (vcLinks.Any(l => l.GetSettings<MeetingShareSettings>().AllowAnyMemberToAdmit) &&
             _voiceState.GetVoiceParticipants(roomKey).Contains(liveActor.Id)));
    }

    public bool CanKickGuestFromRoom(Employee? actor, string roomKey, ExternalShareLink? targetLink)
    {
        var liveActor = DomainActorGuard.ResolveLiveActor(_employees, actor);
        if (liveActor is not { IsActiveUnsuspended: true } || string.IsNullOrWhiteSpace(roomKey))
        {
            return false;
        }

        if (LiveKitService.TryExtractMeetingIdFromRoomName(roomKey, out var meetingId))
        {
            var meeting = _meetings.GetById(meetingId);
            return CanControlMeetingLifecycleStatic(liveActor, meeting);
        }

        return CanModerateVoiceChannel(liveActor, roomKey, _ =>
            targetLink != null && string.Equals(targetLink.CreatedByEmployeeId, liveActor.Id, StringComparison.Ordinal));
    }

    private bool CanModerateVoiceChannel(Employee actor, string channelId, Func<ChatChannel, bool> extraRule)
    {
        var channel = _channels.GetById(channelId);
        if (channel == null || !channel.IsVoiceChannel)
        {
            return false;
        }

        if (actor.IsEffectiveAdmin)
        {
            return true;
        }

        if (!_chatAuth.CanUserAccessChannel(channel, actor))
        {
            return false;
        }

        if (_chatAuth.CanUserModerateChannel(channel, actor))
        {
            return true;
        }

        return extraRule(channel);
    }
}
