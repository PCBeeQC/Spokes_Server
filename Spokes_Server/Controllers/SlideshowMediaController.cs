namespace Spokes_Server.Controllers;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;

/// <summary>
/// Dedicated controller acting as a secure bridge for active, paired TV slideshow sessions.
/// This controller has NO access to the database or filesystem directly.
/// Media requests are fulfilled exclusively through the active user-scoped session bridge via FileController.
/// When the session ends or expires, all media access immediately ceases.
/// </summary>
[Route("spokesapi/slideshow")]
[ApiController]
[AllowAnonymous]
[Microsoft.AspNetCore.Cors.EnableCors("AllowPublicApi")]
public class SlideshowMediaController : SpokesControllerBase
{
    private readonly ISlideshowSessionService _sessionService;
    private readonly ILogger<SlideshowMediaController> _logger;
    private readonly UserService? _userService;
    private readonly Spokes_Server.Core.Data.Repositories.Core.CompanyProfileRepository? _companyProfiles;

    public SlideshowMediaController(
        ISlideshowSessionService sessionService,
        ILogger<SlideshowMediaController> logger,
        UserService? userService = null,
        Spokes_Server.Core.Data.Repositories.Core.CompanyProfileRepository? companyProfiles = null)
    {
        _sessionService = sessionService;
        _logger = logger;
        _userService = userService;
        _companyProfiles = companyProfiles;
    }

    [HttpGet("{sessionId}/media/{mediaId}")]
    public Task<IActionResult> GetMedia(string sessionId, string mediaId, [FromQuery] string? st = null, CancellationToken cancellationToken = default)
        => ServeBridgeMediaAsync(sessionId, mediaId, thumb: false, st: st, cancellationToken: cancellationToken);

    [HttpGet("{sessionId}/media/{mediaId}/thumb")]
    public Task<IActionResult> GetMediaThumb(string sessionId, string mediaId, [FromQuery] string? st = null, CancellationToken cancellationToken = default)
        => ServeBridgeMediaAsync(sessionId, mediaId, thumb: true, st: st, cancellationToken: cancellationToken);

    private async Task<IActionResult> ServeBridgeMediaAsync(string sessionId, string mediaId, bool thumb, string? st, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(mediaId))
        {
            return BadRequestError("Invalid session or media identifier.");
        }

        if (_companyProfiles?.Get()?.IsAlbumsEnabled == false)
        {
            _sessionService.EndSession(sessionId);
            return ForbiddenError("Albums are disabled by the server administrator.");
        }

        // 1. Validate active slideshow session and active user bridge
        var session = _sessionService.GetSessionById(sessionId);
        if (session == null || !session.IsPaired || session.FileBridge == null)
        {
            _logger.LogWarning("Unauthorized slideshow media request: session {SessionId} not active or bridge missing", sessionId);
            return ForbiddenError("Slideshow session is not active.");
        }

        // 2. Verify per-session capability secret (?st=...) or authenticated presenter cookie
        bool hasValidSecret = SlideshowSessionService.SecretsMatch(session.TvSecret, st);
        bool isAuthenticatedHost = !hasValidSecret && IsAuthenticatedSessionHost(session.HostUserId);
        if (!hasValidSecret && !isAuthenticatedHost)
        {
            _logger.LogWarning("Rejected slideshow media request for session {SessionId}: invalid or missing capability token", sessionId);
            return ForbiddenError("Invalid or missing slideshow capability token.");
        }

        // 3. Delegate directly to the user-scoped bridge (which invokes FileController)
        IActionResult result = session.FileBridge is UserScopedSlideshowBridge userBridge
            ? await userBridge.GetMediaAsync(mediaId, thumb, ControllerContext, cancellationToken)
            : await session.FileBridge.GetMediaAsync(mediaId, thumb, cancellationToken);

        bool unauthorizedOrForbidden = result is ForbidResult or UnauthorizedResult or UnauthorizedObjectResult ||
            (result is StatusCodeResult sc && (sc.StatusCode == 401 || sc.StatusCode == 403)) ||
            (result is ObjectResult obj && (obj.StatusCode == 401 || obj.StatusCode == 403));
        if (!unauthorizedOrForbidden)
        {
            // Keep session alive ONLY after live authorization & media dispatch succeed
            _sessionService.RecordActivity(sessionId);
        }

        return result;
    }

    private bool IsAuthenticatedSessionHost(string? hostUserId)
    {
        if (string.IsNullOrEmpty(hostUserId) || User?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (_userService != null)
        {
            var employee = _userService.GetEmployee(User);
            return employee is { IsActiveUnsuspended: true } &&
                   string.Equals(employee.Id, hostUserId, StringComparison.OrdinalIgnoreCase);
        }

        string? claimEmployeeId = User.FindFirst("EmployeeId")?.Value;
        return !string.IsNullOrEmpty(claimEmployeeId) &&
               string.Equals(claimEmployeeId, hostUserId, StringComparison.OrdinalIgnoreCase);
    }
}
