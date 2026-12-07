using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Storage;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Controllers;

/// <summary>
/// Public guest media endpoint for Teams-style meetings and Voice Channel guest invites.
/// Protected strictly by the isolated <c>ExternalShare</c> authentication scheme and
/// per-resource <c>MeetingJoinPolicy</c> (which enforces route-to-grant ID matching).
/// </summary>
[ApiController]
[Route("spokesapi/public/meetings")]
[Authorize(AuthenticationSchemes = ExternalShareAuthConstants.SchemeName, Policy = ExternalShareAuthConstants.MeetingJoinPolicy)]
public class PublicMeetingController : SpokesControllerBase
{
    private readonly ExternalShareService _shareService;
    private readonly EmployeeRepository _employees;
    private readonly VoiceStateService _voiceState;
    private readonly IFileService _fileService;
    private readonly AvatarGeneratorService _avatarGenerator;

    public PublicMeetingController(
        ExternalShareService shareService,
        EmployeeRepository employees,
        VoiceStateService voiceState,
        IFileService fileService,
        AvatarGeneratorService avatarGenerator)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _employees = employees ?? throw new ArgumentNullException(nameof(employees));
        _voiceState = voiceState ?? throw new ArgumentNullException(nameof(voiceState));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _avatarGenerator = avatarGenerator ?? throw new ArgumentNullException(nameof(avatarGenerator));
    }

    /// <summary>
    /// Serves ONLY raw PNG avatar image bytes for a Spokes member who is actively connected
    /// to the exact voice room authorized by the caller's admitted guest session.
    /// Zero user profile metadata is returned, and arbitrary employee probing returns 404.
    /// </summary>
    [HttpGet("{shareId}/avatar/{participantId}")]
    public IActionResult GetActiveParticipantAvatar([FromRoute] string shareId, [FromRoute] string participantId)
    {
        var validated = _shareService.ValidateGuestPrincipal(User);
        if (validated == null) return UnauthorizedError("Invalid guest session.");

        var (grant, session) = validated.Value;
        var sessionState = session.GetState<MeetingGuestSessionState>();
        if (sessionState.LobbyStatus != MeetingLobbyStatus.Admitted)
        {
            return StatusCodeError(StatusCodes.Status403Forbidden, "Guest is not admitted to this room.", "LOBBY_PENDING");
        }

        if (string.IsNullOrWhiteSpace(participantId) ||
            LiveKitService.IsGuestParticipantIdentity(participantId) ||
            LiveKitService.IsSyntheticParticipantIdentity(participantId))
        {
            return NotFound();
        }

        var settings = grant.GetSettings<MeetingShareSettings>();
        var roomKey = MeetingService.GetRoomKey(settings.TargetKind, grant.ResourceId);
        if (string.IsNullOrWhiteSpace(roomKey) || !_voiceState.GetVoiceParticipants(roomKey).Contains(participantId))
        {
            return NotFound();
        }

        var employee = _employees.GetById(participantId);
        if (employee == null || !employee.IsActive || employee.IsBanned || employee.IsSystem)
        {
            return NotFound();
        }

        if (Response?.Headers != null)
        {
            Response.Headers["Cache-Control"] = "private, no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
        }

        if (AvatarGeneratorService.TryResolveSafeAvatarFilePath(employee, _fileService, out var avatarPath, out _))
        {
            return PhysicalFile(avatarPath!, "image/png");
        }

        var generatedPng = _avatarGenerator.GenerateAvatar(employee.FirstName, employee.LastName, employee.ProfileColor);
        return File(generatedPng, "image/png");
    }
}
