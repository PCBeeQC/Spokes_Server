namespace Spokes_Server.Hubs;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;

/// <summary>
/// Real-time SignalR Hub for TV slideshow presentation sync, pairing, and remote control.
/// </summary>
public class SlideshowHub : Hub
{
    private readonly ISlideshowSessionService _sessionService;
    private readonly Database _db;
    private readonly AlbumService _albumService;
    private readonly UserService _userService;
    private readonly ScopedKeystoreService _keystoreService;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SlideshowHub> _logger;

    public SlideshowHub(
        ISlideshowSessionService sessionService,
        Database db,
        AlbumService albumService,
        UserService userService,
        ScopedKeystoreService keystoreService,
        IServiceProvider serviceProvider,
        ILogger<SlideshowHub> logger)
    {
        _sessionService = sessionService;
        _db = db;
        _albumService = albumService;
        _userService = userService;
        _keystoreService = keystoreService;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>
    /// Called by a TV or external display upon opening /slideshow/pair or Cast Receiver.
    /// Generates a random, rate-limited pairing code and binds the TV connection.
    /// </summary>
    [AllowAnonymous]
    public async Task<SlideshowSession> RequestPairingCode()
    {
        if (_db.CompanyProfile?.Get()?.IsAlbumsEnabled == false)
        {
            throw new HubException("Albums are disabled by the server administrator.");
        }

        string? creatorIp = Context.Features?
            .Get<Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature>()?
            .HttpContext?.Connection.RemoteIpAddress?.ToString();

        foreach (var oldSessionId in _sessionService.GetUnpairedSessionIdsByTvConnection(Context.ConnectionId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"session_{oldSessionId}");
        }

        SlideshowSession session;
        try
        {
            session = _sessionService.CreateSession(Context.ConnectionId, SlideshowDisplayKind.SignalRCastReceiver, creatorIp);
        }
        catch (InvalidOperationException ex)
        {
            throw new HubException(ex.Message);
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"session_{session.SessionId}");
        return session;
    }

    /// <summary>
    /// Rebinds a TV connection after automatic reconnect without disturbing the paired presentation session.
    /// Requires the per-session TvSecret capability token issued during RequestPairingCode.
    /// </summary>
    [AllowAnonymous]
    public async Task<bool> RebindTvConnection(string sessionId, string tvSecret)
    {
        if (_db.CompanyProfile?.Get()?.IsAlbumsEnabled == false)
        {
            return false;
        }

        if (!_sessionService.RebindTvConnection(sessionId, Context.ConnectionId, tvSecret))
        {
            return false;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"session_{sessionId}");
        return true;
    }

    /// <summary>
    /// Called by the presenter's phone to pair with the TV screen.
    /// Requires authentication and validates album access permissions.
    /// </summary>
    [Authorize(Policy = AppPermissions.Albums.View)]
    public async Task<SpokesResult<string>> PairWithTv(string pin, string albumId, int initialIndex = 0)
    {
        if (_db.CompanyProfile?.Get()?.IsAlbumsEnabled == false)
        {
            return SpokesResult<string>.Failure("Albums are disabled by the server administrator.", "ALBUMS_DISABLED");
        }

        var employee = Context.User == null ? null : _userService.GetEmployee(Context.User);
        if (employee == null)
        {
            return SpokesResult<string>.Failure("Authentication required.", "UNAUTHORIZED");
        }

        if (!employee.IsActiveUnsuspended)
        {
            return SpokesResult<string>.Failure("User account is not permitted to present.", "FORBIDDEN");
        }

        if (!employee.HasPermission(AppPermissions.Albums.View))
        {
            _logger.LogWarning("User {UserId} missing Albums.View permission to present album {AlbumId}", employee.Id, albumId);
            return SpokesResult<string>.Failure("You do not have permission to view or present this album.", "FORBIDDEN");
        }

        var album = _db.Albums.GetById(albumId);
        if (album == null)
        {
            return SpokesResult<string>.Failure("Album not found.", "NOT_FOUND");
        }

        if (!_albumService.CanUserViewAlbum(album, employee.Id))
        {
            _logger.LogWarning("User {UserId} unauthorized to present album {AlbumId}", employee.Id, albumId);
            return SpokesResult<string>.Failure("You do not have permission to view or present this album.", "FORBIDDEN");
        }

        string? plainAlbumKey = null;
        bool requiresUnlockedVault = false;
        if (album.IsEncrypted)
        {
            string? privateKey = _keystoreService.IsUnlocked ? _keystoreService.GetPrivateKey() : null;
            var keyResolution = _albumService.ResolveAlbumKey(album, employee.Id, privateKey);
            plainAlbumKey = keyResolution.PlainAlbumKey;
            requiresUnlockedVault = keyResolution.RequiresPersonalVault;
            if (string.IsNullOrEmpty(plainAlbumKey))
            {
                return SpokesResult<string>.Failure("Unlock your Vault before presenting an encrypted album.", "VAULT_LOCKED");
            }
        }

        string? hostDeviceSessionId = Context.User?.FindFirst("SessionId")?.Value;
        if (!_sessionService.TryPair(
            pin,
            employee.Id,
            Context.ConnectionId,
            albumId,
            out var session,
            out var error,
            fileBridge: null,
            hostDeviceSessionId: hostDeviceSessionId,
            requiresUnlockedVault: requiresUnlockedVault))
        {
            return SpokesResult<string>.Failure(error ?? "Failed to pair with TV.", "PAIRING_FAILED");
        }

        UserScopedSlideshowBridge.AttachToSession(
            _serviceProvider,
            _sessionService,
            employee,
            album,
            plainAlbumKey,
            session!.SessionId,
            hostDeviceSessionId,
            requiresUnlockedVault);

        await Groups.AddToGroupAsync(Context.ConnectionId, $"session_{session.SessionId}");

        var decryptedMetadata = _albumService.DecryptAllMediaMetadata(album, plainAlbumKey);
        var stagePayload = SlideshowStagePayload.Create(
            session.SessionId,
            session.TvSecret,
            album,
            initialIndex,
            SlideshowSessionService.AppendSecretQuery,
            decryptedMetadata,
            showCaptions: session.ShowCaptionsOnTv);

        // Notify in-memory and SignalR clients
        _sessionService.NotifySessionStarted(session.SessionId, stagePayload);
        await Clients.Client(session.TvConnectionId).SendAsync("SessionStarted", stagePayload);

        return SpokesResult<string>.Success(session.SessionId);
    }

    /// <summary>
    /// Changes the active slide on the TV stage. Strictly limited to the session host.
    /// </summary>
    public Task NavigateSlide(string sessionId, int targetIndex) =>
        BroadcastSlideChangeAsync(sessionId, targetIndex, "Unauthorized to navigate this session.");

    private async Task<SlideshowSession?> ValidateLiveHostCommandAsync(string sessionId)
    {
        if (!_sessionService.ValidateHostCommand(sessionId, Context.ConnectionId, out var session) || session == null)
        {
            return null;
        }

        var emp = GetCurrentEmployee();
        if (emp == null ||
            !string.Equals(emp.Id, session.HostUserId, StringComparison.OrdinalIgnoreCase) ||
            !SlideshowSessionService.ValidateLiveHostSessionAccess(
                _serviceProvider,
                emp.Id,
                session.AlbumId,
                session.HostDeviceSessionId,
                requiresUnlockedVault: session.RequiresUnlockedVault,
                out _,
                fallbackUser: emp,
                employeeRepo: _db.Employees,
                deviceSessionRepo: _db.DeviceSessions,
                albumRepo: _db.Albums,
                albumService: _albumService,
                companyProfileRepo: _db.CompanyProfile))
        {
            if (!string.IsNullOrEmpty(session.TvConnectionId))
            {
                await Clients.Client(session.TvConnectionId).SendAsync("SessionEnded");
            }
            _sessionService.EndSession(sessionId);
            return null;
        }

        return session;
    }

    private async Task BroadcastSlideChangeAsync(string sessionId, int targetIndex, string unauthorizedMessage)
    {
        var session = await ValidateLiveHostCommandAsync(sessionId);
        if (session == null)
        {
            throw new HubException(unauthorizedMessage);
        }

        _sessionService.NotifySlideChanged(sessionId, targetIndex);
        await Clients.Client(session.TvConnectionId).SendAsync("SlideChanged", targetIndex);
    }

    /// <summary>
    /// Broadcasts synchronized pinch-to-zoom / pan coordinates to the TV stage.
    /// </summary>
    public async Task SyncZoom(string sessionId, double scale, double x, double y, bool isPanning = false)
    {
        var session = await ValidateLiveHostCommandAsync(sessionId);
        if (session == null)
        {
            return;
        }

        _sessionService.NotifyZoomUpdated(sessionId, scale, x, y, isPanning);
        await Clients.Client(session.TvConnectionId).SendAsync("ZoomUpdated", scale, x, y, isPanning);
    }

    /// <summary>
    /// Broadcasts video playback controls (play/pause, seek, mute, loop) to the TV stage.
    /// </summary>
    public async Task SyncVideoControl(string sessionId, bool isPlaying, double currentTime, bool isMuted, bool isLooping = true)
    {
        var session = await ValidateLiveHostCommandAsync(sessionId);
        if (session == null)
        {
            return;
        }

        _sessionService.NotifyVideoControlUpdated(sessionId, isPlaying, currentTime, isMuted, isLooping);
        await Clients.Client(session.TvConnectionId).SendAsync("VideoControlUpdated", isPlaying, currentTime, isMuted, isLooping);
    }

    private bool TryValidateActiveTvTelemetrySender(string sessionId, string tvSecret)
    {
        if (_db.CompanyProfile?.Get()?.IsAlbumsEnabled == false)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrEmpty(tvSecret) || string.IsNullOrEmpty(Context.ConnectionId))
        {
            return false;
        }

        var session = _sessionService.GetSessionById(sessionId);
        if (session == null ||
            !session.IsPaired ||
            session.DisplayKind != SlideshowDisplayKind.SignalRCastReceiver ||
            !string.Equals(session.TvConnectionId, Context.ConnectionId, StringComparison.Ordinal) ||
            !SlideshowSessionService.SecretsMatch(session.TvSecret, tvSecret))
        {
            return false;
        }

        if (!SlideshowSessionService.ValidateLiveHostSessionAccess(
                _serviceProvider,
                session.HostUserId,
                session.AlbumId,
                session.HostDeviceSessionId,
                requiresUnlockedVault: session.RequiresUnlockedVault,
                out _,
                employeeRepo: _db.Employees,
                deviceSessionRepo: _db.DeviceSessions,
                albumRepo: _db.Albums,
                albumService: _albumService,
                companyProfileRepo: _db.CompanyProfile))
        {
            _sessionService.EndSession(sessionId);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reports known video duration from an active SignalR Cast TV receiver back to the host remote.
    /// </summary>
    [AllowAnonymous]
    public Task ReportTvVideoDuration(string sessionId, string tvSecret, double duration)
    {
        if (!TryValidateActiveTvTelemetrySender(sessionId, tvSecret) || !double.IsFinite(duration) || duration <= 0)
        {
            return Task.CompletedTask;
        }

        _sessionService.NotifyTvVideoDurationKnown(sessionId, duration);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reports current video playback time and play state from an active SignalR Cast TV receiver back to the host remote.
    /// </summary>
    [AllowAnonymous]
    public Task ReportTvVideoTime(string sessionId, string tvSecret, double currentTime, bool isPlaying, double duration)
    {
        if (!TryValidateActiveTvTelemetrySender(sessionId, tvSecret) ||
            !double.IsFinite(currentTime) || currentTime < 0 ||
            !double.IsFinite(duration) || duration < 0)
        {
            return Task.CompletedTask;
        }

        _sessionService.NotifyTvVideoTimeUpdated(sessionId, currentTime, isPlaying, duration);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reports non-looping video completion from an active SignalR Cast TV receiver back to the host remote.
    /// </summary>
    [AllowAnonymous]
    public Task ReportTvVideoEnded(string sessionId, string tvSecret)
    {
        if (!TryValidateActiveTvTelemetrySender(sessionId, tvSecret))
        {
            return Task.CompletedTask;
        }

        _sessionService.NotifyTvVideoEnded(sessionId);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Ends an active slideshow session and clears the TV screen.
    /// </summary>
    public async Task EndSession(string sessionId)
    {
        var session = _sessionService.GetSessionById(sessionId);
        if (session != null)
        {
            var callerEmployee = GetCurrentEmployee();
            bool isHostUser = callerEmployee != null && !string.IsNullOrEmpty(session.HostUserId) &&
                              string.Equals(callerEmployee.Id, session.HostUserId, StringComparison.OrdinalIgnoreCase);

            bool isHostConn = !string.IsNullOrEmpty(session.HostConnectionId) &&
                              !string.IsNullOrEmpty(Context.ConnectionId) &&
                              session.HostConnectionId == Context.ConnectionId;
            bool isTvConn = !string.IsNullOrEmpty(session.TvConnectionId) &&
                            !string.IsNullOrEmpty(Context.ConnectionId) &&
                            session.TvConnectionId == Context.ConnectionId;

            if (isHostConn || isTvConn || isHostUser)
            {
                if (!string.IsNullOrEmpty(session.TvConnectionId))
                {
                    await Clients.Client(session.TvConnectionId).SendAsync("SessionEnded");
                }
                if (!string.IsNullOrEmpty(session.HostConnectionId))
                {
                    await Clients.Client(session.HostConnectionId).SendAsync("SessionEnded");
                }
                _sessionService.EndSession(sessionId);
            }
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var session = _sessionService.HandleDisconnect(Context.ConnectionId);
        if (session != null && session.IsPaired)
        {
            string remainingConnection = session.TvConnectionId == Context.ConnectionId 
                ? session.HostConnectionId 
                : session.TvConnectionId;

            if (!string.IsNullOrEmpty(remainingConnection))
            {
                await Clients.Client(remainingConnection).SendAsync("SessionEnded");
            }
        }

        await base.OnDisconnectedAsync(exception);
    }

    private Employee? GetCurrentEmployee()
    {
        var emp = Context.User == null ? null : _userService.GetEmployee(Context.User);
        return emp is { IsActiveUnsuspended: true } ? emp : null;
    }
}
