using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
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

namespace Spokes_Server.Core.Services.Security.ExternalShare;

/// <summary>
/// Modular <see cref="IExternalShareResourceProvider"/> for <c>ResourceType == "meeting"</c>,
/// covering both standalone Teams-style <see cref="MeetingRoom"/> links and existing Voice Channel guest invites.
/// </summary>
public sealed class MeetingShareProvider : IExternalShareResourceProvider
{
    private readonly MeetingRoomRepository _meetings;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly ExternalGuestSessionRepository _guestSessions;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly LiveKitService _liveKitService;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly IUserPrivacyService? _privacyService;

    public MeetingShareProvider(
        Database db,
        LiveKitService liveKitService,
        IChatAuthorizationService chatAuth,
        IUserPrivacyService? privacyService = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _meetings = db.MeetingRooms ?? throw new ArgumentNullException(nameof(db));
        _channels = db.ChatChannels ?? throw new ArgumentNullException(nameof(db));
        _employees = db.Employees ?? throw new ArgumentNullException(nameof(db));
        _guestSessions = db.ExternalGuestSessions ?? throw new ArgumentNullException(nameof(db));
        _systemConfigs = db.SystemConfigs ?? throw new ArgumentNullException(nameof(db));
        _liveKitService = liveKitService ?? throw new ArgumentNullException(nameof(liveKitService));
        _chatAuth = chatAuth ?? throw new ArgumentNullException(nameof(chatAuth));
        _privacyService = privacyService;
    }

    public string ResourceType => ExternalShareCapabilities.ResourceTypeMeeting;

    public bool IsShareEnabled(CompanyProfile profile, JsonObject? settings)
    {
        if (profile == null || !profile.ExternalShare.Enabled)
        {
            return false;
        }

        var tempLink = new ExternalShareLink { Settings = settings ?? new JsonObject() };
        var meetingSettings = tempLink.GetSettings<MeetingShareSettings>();
        if (meetingSettings.TargetKind == MeetingTargetKind.VoiceChannel)
        {
            return profile.ExternalShare.AllowGuestVoiceChannelInvites;
        }

        return profile.IsMeetingsEnabled && profile.ExternalShare.IsResourceTypeEnabled(ResourceType);
    }

    public SpokesResult ValidateCreateGrant(
        Employee creator,
        string resourceId,
        IReadOnlySet<string> capabilities,
        JsonObject settings,
        bool isShortCode,
        bool hasPasscode)
    {
        if (!capabilities.Contains(ExternalShareCapabilities.Meeting.Join))
        {
            return SpokesResult.Failure("Meeting share links must grant meeting:join.", "INVALID_CAPABILITIES");
        }

        var tempLink = new ExternalShareLink { Settings = settings };
        var meetingSettings = tempLink.GetSettings<MeetingShareSettings>();

        // Enforce short-code security invariant: short codes MUST have passcode OR lobby enabled
        if (isShortCode && !hasPasscode && !meetingSettings.RequireLobby)
        {
            return SpokesResult.Failure(
                "Short meeting codes require either a passcode or the waiting room (lobby) to be enabled.",
                "SHORT_CODE_REQUIRES_GUARD");
        }

        if (meetingSettings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            if (!creator.HasEffectivePermission(AppPermissions.Meetings.Create, allowSuspended: false))
            {
                return SpokesResult.Failure("You do not have permission to create meeting share links.", "FORBIDDEN");
            }

            var meeting = _meetings.GetById(resourceId);
            if (meeting == null || !meeting.IsActive)
            {
                return SpokesResult.Failure("Standalone meeting not found or has already ended.", "NOT_FOUND");
            }

            if (!MeetingAuthorizationService.CanControlMeetingLifecycleStatic(creator, meeting) &&
                !ExternalShareService.CanManageServerShares(creator))
            {
                return SpokesResult.Failure("Only the meeting host can create links for this meeting.", "FORBIDDEN");
            }

            return SpokesResult.Success();
        }

        // Existing Voice Channel guest invite
        if (!creator.HasEffectivePermission(AppPermissions.Chat.CreateInviteLinks, allowSuspended: false))
        {
            return SpokesResult.Failure("You do not have permission to create voice channel invite links.", "FORBIDDEN");
        }

        var channel = _channels.GetById(resourceId);
        if (channel == null || !channel.IsVoiceChannel || channel.IsArchived)
        {
            return SpokesResult.Failure("Target voice channel does not exist or is not a voice channel.", "NOT_FOUND");
        }

        if (!_chatAuth.CanUserAccessChannel(channel, creator))
        {
            return SpokesResult.Failure("You do not have access to this voice channel.", "FORBIDDEN");
        }

        return SpokesResult.Success();
    }

    public bool IsCreatorStillAuthorized(ExternalShareLink grant, Employee creator)
    {
        var settings = grant.GetSettings<MeetingShareSettings>();
        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            if (!creator.HasEffectivePermission(AppPermissions.Meetings.Create, allowSuspended: false))
            {
                return false;
            }

            var meeting = _meetings.GetById(grant.ResourceId);
            if (meeting == null || !meeting.IsActive)
            {
                return false;
            }

            return MeetingAuthorizationService.CanControlMeetingLifecycleStatic(creator, meeting) ||
                   ExternalShareService.CanManageServerShares(creator);
        }

        if (!creator.HasEffectivePermission(AppPermissions.Chat.CreateInviteLinks, allowSuspended: false))
        {
            return false;
        }

        var channel = _channels.GetById(grant.ResourceId);
        if (channel == null || !channel.IsVoiceChannel || channel.IsArchived)
        {
            return false;
        }

        return _chatAuth.CanUserAccessChannel(channel, creator);
    }

    public bool CanViewGrant(ExternalShareLink grant, Employee actor)
    {
        var settings = grant.GetSettings<MeetingShareSettings>();
        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            var meeting = _meetings.GetById(grant.ResourceId);
            if (meeting == null || !meeting.IsActive)
            {
                return false;
            }

            return string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal) ||
                   MeetingAuthorizationService.CanDiscoverMeetingStatic(actor, meeting, _employees, _privacyService);
        }

        var channel = _channels.GetById(grant.ResourceId);
        if (channel == null || !channel.IsVoiceChannel || channel.IsArchived)
        {
            return false;
        }

        if (!_chatAuth.CanUserAccessChannel(channel, actor))
        {
            return false;
        }

        return string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal) ||
               actor.HasEffectivePermission(AppPermissions.Chat.ViewInviteLinks, allowSuspended: false) ||
               actor.HasEffectivePermission(AppPermissions.Chat.Moderator, allowSuspended: false);
    }

    public bool CanRevokeGrant(ExternalShareLink grant, Employee actor)
    {
        if (string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal))
        {
            return true;
        }

        var settings = grant.GetSettings<MeetingShareSettings>();
        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            return MeetingAuthorizationService.CanManageAllMeetings(actor);
        }

        var channel = _channels.GetById(grant.ResourceId);
        return channel != null &&
               channel.IsVoiceChannel &&
               _chatAuth.CanUserAccessChannel(channel, actor) &&
               actor.HasEffectivePermission(AppPermissions.Chat.Moderator, allowSuspended: false);
    }

    public bool AuthorizeAccess(
        ExternalShareLink grant,
        ExternalGuestSession session,
        string targetResourceType,
        string targetResourceId,
        string requiredCapability)
    {
        if (!string.Equals(grant.ResourceType, ResourceType, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(targetResourceType, ResourceType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Strict anti-IDOR binding: route target ID MUST match this exact share grant ID or its bound resource ID
        bool idMatches = string.Equals(targetResourceId, grant.Id, StringComparison.Ordinal) ||
                         string.Equals(targetResourceId, grant.ResourceId, StringComparison.Ordinal);
        if (!idMatches)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requiredCapability) && !grant.Capabilities.Contains(requiredCapability))
        {
            return false;
        }

        var settings = grant.GetSettings<MeetingShareSettings>();
        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            var meeting = _meetings.GetById(grant.ResourceId);
            return meeting != null && meeting.IsActive;
        }

        var channel = _channels.GetById(grant.ResourceId);
        return channel != null && channel.IsVoiceChannel && !channel.IsArchived;
    }

    public Task<PublicShareLandingDto?> BuildLandingInfoAsync(
        ExternalShareLink grant,
        Employee? authenticatedMember,
        CancellationToken cancellationToken = default)
    {
        var settings = grant.GetSettings<MeetingShareSettings>();
        var host = _employees.GetById(grant.CreatedByEmployeeId);
        string title;
        string subtitle;
        string? memberFastPath = null;

        if (settings.TargetKind == MeetingTargetKind.StandaloneMeeting)
        {
            var meeting = _meetings.GetById(grant.ResourceId);
            if (meeting == null || !meeting.IsActive)
            {
                return Task.FromResult<PublicShareLandingDto?>(null);
            }

            title = meeting.Title;
            subtitle = meeting.IsLocked ? "Meeting is currently locked" : string.Empty;
            if (authenticatedMember != null &&
                MeetingAuthorizationService.CanDiscoverMeetingStatic(authenticatedMember, meeting, _employees, _privacyService))
            {
                memberFastPath = $"/meetings/{meeting.Id}";
            }
        }
        else
        {
            var channel = _channels.GetById(grant.ResourceId);
            if (channel == null || !channel.IsVoiceChannel || channel.IsArchived)
            {
                return Task.FromResult<PublicShareLandingDto?>(null);
            }

            title = channel.Name;
            subtitle = string.Empty;
            if (authenticatedMember != null &&
                authenticatedMember.IsActiveUnsuspended &&
                _chatAuth.CanUserAccessChannel(channel, authenticatedMember))
            {
                memberFastPath = $"/chat/{channel.Id}";
            }
        }

        return Task.FromResult<PublicShareLandingDto?>(new PublicShareLandingDto
        {
            ShareId = grant.Id,
            ResourceType = ResourceType,
            Title = title,
            Subtitle = subtitle,
            HostDisplayName = host?.FullName ?? string.Empty,
            IsChannelInvite = settings.TargetKind == MeetingTargetKind.VoiceChannel,
            RequiresPasscode = grant.HasPasscode,
            RequiresLobby = settings.RequireLobby,
            DestinationPath = $"/s/app/meeting/{grant.Id}",
            MemberFastPathUrl = memberFastPath
        });
    }

    public async Task OnGrantRevokedAsync(ExternalShareLink grant, CancellationToken cancellationToken = default)
    {
        var settings = grant.GetSettings<MeetingShareSettings>();
        var roomName = MeetingService.GetLiveKitRoomName(settings.TargetKind, grant.ResourceId);
        var sysConfig = _systemConfigs.Get();
        var apiKey = sysConfig.LiveKitApiKey ?? string.Empty;
        var apiSecret = sysConfig.LiveKitApiSecret ?? string.Empty;

        // Evict ONLY guest participants belonging to this share link (never kicks server members in a VoiceChannel!)
        var sessions = _guestSessions.GetByShareLinkId(grant.Id);
        foreach (var session in sessions)
        {
            var guestIdentity = LiveKitService.GetGuestParticipantIdentity(session.Id);
            await _liveKitService.RemoveParticipantByRoomNameAsync(roomName, guestIdentity, apiKey, apiSecret, cancellationToken);
        }
    }

    public async Task OnGuestSessionRevokedAsync(
        ExternalShareLink grant,
        ExternalGuestSession session,
        CancellationToken cancellationToken = default)
    {
        var settings = grant.GetSettings<MeetingShareSettings>();
        var roomName = MeetingService.GetLiveKitRoomName(settings.TargetKind, grant.ResourceId);
        var sysConfig = _systemConfigs.Get();
        var guestIdentity = LiveKitService.GetGuestParticipantIdentity(session.Id);

        await _liveKitService.RemoveParticipantByRoomNameAsync(
            roomName,
            guestIdentity,
            sysConfig.LiveKitApiKey ?? string.Empty,
            sysConfig.LiveKitApiSecret ?? string.Empty,
            cancellationToken);
    }
}
