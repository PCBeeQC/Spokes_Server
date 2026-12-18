using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Hubs;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Synchronizes active paired TV slideshow sessions whenever an album is updated
/// (including live uploads from Event Album guest links or member uploads/deletions),
/// updating bridge allowlists and pushing refreshed playlists without interrupting the active slide.
/// </summary>
public sealed class SlideshowAlbumSyncService : IHostedService
{
    private readonly AlbumService _albumService;
    private readonly ISlideshowSessionService _sessionService;
    private readonly Database _db;
    private readonly IHubContext<SlideshowHub>? _hubContext;
    private readonly IServiceProvider? _serviceProvider;
    private readonly ILogger<SlideshowAlbumSyncService>? _logger;

    public SlideshowAlbumSyncService(
        AlbumService albumService,
        ISlideshowSessionService sessionService,
        Database db,
        IHubContext<SlideshowHub>? hubContext = null,
        ILogger<SlideshowAlbumSyncService>? logger = null,
        IServiceProvider? serviceProvider = null)
    {
        _albumService = albumService ?? throw new ArgumentNullException(nameof(albumService));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _hubContext = hubContext;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _albumService.OnAlbumUpdated += HandleAlbumUpdated;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _albumService.OnAlbumUpdated -= HandleAlbumUpdated;
        return Task.CompletedTask;
    }

    internal void HandleAlbumUpdated(string albumId)
    {
        if (string.IsNullOrWhiteSpace(albumId)) return;

        var activeSessions = _sessionService.GetActiveSessionsForAlbum(albumId);
        if (activeSessions.Count == 0) return;

        var liveAlbum = _db.Albums.GetById(albumId);
        if (liveAlbum == null)
        {
            foreach (var session in activeSessions)
            {
                EndAndNotifySession(session);
            }
            return;
        }

        foreach (var session in activeSessions)
        {
            try
            {
                if (!SlideshowSessionService.ValidateLiveHostSessionAccess(
                        _serviceProvider,
                        session.HostUserId,
                        albumId,
                        session.HostDeviceSessionId,
                        requiresUnlockedVault: session.RequiresUnlockedVault,
                        out _,
                        employeeRepo: _db.Employees,
                        deviceSessionRepo: _db.DeviceSessions,
                        albumRepo: _db.Albums,
                        albumService: _albumService,
                        companyProfileRepo: _db.CompanyProfile))
                {
                    EndAndNotifySession(session);
                    continue;
                }

                string? plainKey = null;
                if (session.FileBridge is UserScopedSlideshowBridge userBridge)
                {
                    userBridge.RefreshAllowedMedia(liveAlbum);
                    plainKey = userBridge.PlainAlbumKey;
                }

                // Preserve the currently displayed media item's index whenever it still exists
                int preservedIndex = ResolvePreservedIndex(session, liveAlbum);
                var decryptedMetadata = _albumService.DecryptAllMediaMetadata(liveAlbum, plainKey);
                var updatedPayload = SlideshowStagePayload.Create(
                    session.SessionId,
                    session.TvSecret,
                    liveAlbum,
                    preservedIndex,
                    SlideshowSessionService.AppendSecretQuery,
                    decryptedMetadata,
                    showCaptions: session.ShowCaptionsOnTv);

                _sessionService.NotifyPlaylistUpdated(session.SessionId, updatedPayload);

                if (_hubContext != null && !string.IsNullOrWhiteSpace(session.TvConnectionId))
                {
                    _ = _hubContext.Clients
                        .Client(session.TvConnectionId)
                        .SendAsync("PlaylistUpdated", updatedPayload);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[SlideshowSync] Failed to refresh active slideshow session {SessionId} for album {AlbumId}", session.SessionId, albumId);
            }
        }
    }

    private void EndAndNotifySession(SlideshowSession session)
    {
        if (_hubContext != null && !string.IsNullOrWhiteSpace(session.TvConnectionId))
        {
            _ = _hubContext.Clients
                .Client(session.TvConnectionId)
                .SendAsync("SessionEnded");
        }
        _sessionService.EndSession(session.SessionId);
    }

    internal static int ResolvePreservedIndex(SlideshowSession session, Album liveAlbum)
    {
        if (liveAlbum.Media == null || liveAlbum.Media.Count == 0)
        {
            return 0;
        }

        string? currentMediaId = null;
        var prevItems = session.StagePayload?.Items;
        if (prevItems != null && session.CurrentIndex >= 0 && session.CurrentIndex < prevItems.Count)
        {
            currentMediaId = prevItems[session.CurrentIndex].Id;
        }

        if (!string.IsNullOrWhiteSpace(currentMediaId))
        {
            for (int i = 0; i < liveAlbum.Media.Count; i++)
            {
                if (string.Equals(liveAlbum.Media[i].Id, currentMediaId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        return Math.Clamp(session.CurrentIndex, 0, liveAlbum.Media.Count - 1);
    }
}
