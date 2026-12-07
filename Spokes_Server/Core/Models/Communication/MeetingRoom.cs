using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Models.Communication;

public enum MeetingTargetKind
{
    StandaloneMeeting = 0,
    VoiceChannel = 1
}

public enum MeetingLobbyStatus
{
    NotRequested = 0,
    Pending = 1,
    Admitted = 2,
    Denied = 3,
    Kicked = 4
}

/// <summary>
/// Standalone temporary Teams-style meeting room using an isolated LiveKit room (<c>meeting-{Id}</c>).
/// Never stored in <c>ChatChannelRepository</c> so private server channels remain completely separate.
/// </summary>
public class MeetingRoom : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string HostEmployeeId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ScheduledStartUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public bool IsLocked { get; set; }
    public string PrimaryShareLinkId { get; set; } = string.Empty;

    /// <summary>
    /// Optional idle auto-close window (in minutes) after the last participant leaves.
    /// Null disables empty-room auto-close (the meeting stays open until manually ended or expired).
    /// </summary>
    public int? AutoCloseWhenEmptyMinutes { get; set; } = 30;

    public bool HasEverHadParticipant { get; set; }
    public DateTime? LastEmptySinceUtc { get; set; }

    [JsonIgnore]
    public bool IsActive => EndedAtUtc == null;
}

/// <summary>
/// Domain-specific settings serialized inside <c>ExternalShareLink.Settings</c> for <c>ResourceType == "meeting"</c>.
/// </summary>
public class MeetingShareSettings
{
    public MeetingTargetKind TargetKind { get; set; } = MeetingTargetKind.StandaloneMeeting;
    public bool RequireLobby { get; set; } = true;
    public bool AllowGuestCamera { get; set; } = true;
    public bool AllowGuestScreenShare { get; set; } = true;
    public bool AllowGuestChat { get; set; } = true;
    public bool AllowAnyMemberToAdmit { get; set; } = true;
    public int? AutoCloseWhenEmptyMinutes { get; set; } = 30;
}

/// <summary>
/// Domain-specific guest session state serialized inside <c>ExternalGuestSession.State</c>.
/// </summary>
public class MeetingGuestSessionState
{
    public MeetingLobbyStatus LobbyStatus { get; set; } = MeetingLobbyStatus.NotRequested;
    public DateTime? RequestedJoinAtUtc { get; set; }
    public DateTime? AdmittedAtUtc { get; set; }
    public string? AdmittedByEmployeeId { get; set; }
}

public sealed record MeetingLobbyEntry(
    string GuestSessionId,
    string ShareLinkId,
    string RoomKey,
    string DisplayName,
    DateTime RequestedAtUtc,
    MeetingLobbyStatus Status);

/// <summary>
/// Allowlisted public meeting state DTO returned to external guests.
/// </summary>
public sealed class PublicMeetingStateDto
{
    public string ShareId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string HostDisplayName { get; set; } = string.Empty;
    public bool IsVoiceChannelInvite { get; set; }
    public bool RequireLobby { get; set; }
    public bool IsLocked { get; set; }
    public bool AllowGuestCamera { get; set; }
    public bool AllowGuestScreenShare { get; set; }
    public bool AllowGuestChat { get; set; }
    public string GuestSessionId { get; set; } = string.Empty;
    public string GuestIdentity { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public MeetingLobbyStatus LobbyStatus { get; set; }
    public string LiveKitUrl { get; set; } = string.Empty;
}

public sealed class PublicMeetingJoinTokenDto
{
    public string Token { get; set; } = string.Empty;
    public string LiveKitUrl { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string GuestIdentity { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

public sealed class MeetingChatMessageDto
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SenderIdentity { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public bool IsGuest { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;
}
