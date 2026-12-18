using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Filters;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Controllers;

/// <summary>
/// Fail-closed guest API for External Album / "Disposable Camera" Event Links.
/// Protected strictly by the isolated <c>ExternalShare</c> authentication scheme and
/// <see cref="ExternalShareAuthConstants.AlbumSharePolicy"/> (route-to-grant ID binding).
/// Delegates upload processing, thumbnailing, AES encryption, and byte-range streaming to
/// the shared <see cref="EventAlbumMediaService"/>.
/// </summary>
[ApiController]
[Route("spokesapi/public/albums")]
[Authorize(AuthenticationSchemes = ExternalShareAuthConstants.SchemeName, Policy = ExternalShareAuthConstants.AlbumSharePolicy)]
public sealed class PublicAlbumController : SpokesControllerBase
{
    private readonly ExternalShareService _shareService;
    private readonly AlbumRepository _albums;
    private readonly AlbumService _albumService;
    private readonly EventAlbumMediaService _mediaService;

    [ActivatorUtilitiesConstructor]
    public PublicAlbumController(
        ExternalShareService shareService,
        CommunicationContext communicationContext,
        AlbumService albumService,
        EventAlbumMediaService mediaService)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _albums = communicationContext?.Albums ?? throw new ArgumentNullException(nameof(communicationContext));
        _albumService = albumService ?? throw new ArgumentNullException(nameof(albumService));
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
    }

    [HttpPost("{shareId}/upload")]
    [DisableRequestSizeLimit]
    [TypeFilter(typeof(ExternalAlbumUploadGuardFilter))]
    public Task<IActionResult> UploadMediaAsync(
        [FromRoute] string shareId,
        [FromForm] IFormFileCollection files,
        [FromForm] string? metadataJson = null)
    {
        var validated = _shareService.ValidateGuestPrincipal(User);
        if (validated == null) return Task.FromResult<IActionResult>(UnauthorizedError("Invalid guest session."));

        var (grant, session) = validated.Value;
        if (!_shareService.AuthorizeGuestAccess(User, ExternalShareCapabilities.ResourceTypeAlbum, shareId, ExternalShareCapabilities.Album.Upload))
        {
            return Task.FromResult<IActionResult>(ForbiddenError("Uploads are currently closed for this album link.", "UPLOADS_CLOSED"));
        }

        return _mediaService.ProcessUploadBatchAsync(
            ControllerContext?.HttpContext,
            grant,
            files,
            metadataJson,
            actorRateKey: $"guest:{session.Id}",
            auditUserId: $"guest:{session.Id}",
            commitMedia: (album, mediaItems, plainKey) =>
                _albumService.AddGuestMedia(
                    album.Id,
                    session.Id,
                    grant.Id,
                    session.DisplayName,
                    mediaItems,
                    plainAlbumKey: plainKey),
            buildMediaUrl: m =>
                $"/spokesapi/public/albums/{Uri.EscapeDataString(grant.Id)}/media/{Uri.EscapeDataString(m.Id)}");
    }

    [HttpPost("{shareId}/thumbnail/{mediaId}")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 10 * 1024 * 1024, ValueCountLimit = 8)]
    public Task<IActionResult> UploadVideoThumbnailAsync(
        [FromRoute] string shareId,
        [FromRoute] string mediaId,
        [FromForm] IFormFile file)
    {
        var validated = _shareService.ValidateGuestPrincipal(User);
        if (validated == null) return Task.FromResult<IActionResult>(UnauthorizedError("Invalid guest session."));

        var (grant, session) = validated.Value;
        if (!_shareService.AuthorizeGuestAccess(User, ExternalShareCapabilities.ResourceTypeAlbum, shareId, ExternalShareCapabilities.Album.Upload))
        {
            return Task.FromResult<IActionResult>(ForbiddenError("Uploads are currently closed for this album link.", "UPLOADS_CLOSED"));
        }

        var album = _albums.GetById(grant.ResourceId);
        var media = album?.Media.FirstOrDefault(m =>
            string.Equals(m.Id, mediaId, StringComparison.Ordinal) &&
            string.Equals(m.AddedByGuestSessionId, session.Id, StringComparison.Ordinal));
        if (album == null || media == null)
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        return _mediaService.ProcessVideoThumbnailAsync(
            grant,
            album,
            media,
            file,
            markHasThumbnail: () => _albumService.MarkGuestMediaHasThumbnail(album.Id, session.Id, media.Id));
    }

    [HttpDelete("{shareId}/media/{mediaId}")]
    public async Task<IActionResult> DeleteOwnMediaAsync([FromRoute] string shareId, [FromRoute] string mediaId)
    {
        var validated = _shareService.ValidateGuestPrincipal(User);
        if (validated == null) return UnauthorizedError("Invalid guest session.");

        var (grant, session) = validated.Value;
        if (!_shareService.AuthorizeGuestAccess(User, ExternalShareCapabilities.ResourceTypeAlbum, shareId, ExternalShareCapabilities.Album.Upload))
        {
            return ForbiddenError("Uploads are currently closed for this album link.", "UPLOADS_CLOSED");
        }

        var result = await _albumService.RemoveGuestMediaAsync(grant.ResourceId, session.Id, mediaId);
        if (!result.IsSuccess)
        {
            return NotFound();
        }

        return Ok(new { deleted = true, mediaId });
    }

    [HttpGet("{shareId}/download")]
    public Task<IActionResult> DownloadPublishedAlbumZipAsync(
        [FromRoute] string shareId,
        [FromQuery] string? dl = null,
        CancellationToken cancellationToken = default)
    {
        var validated = _shareService.ValidateGuestPrincipal(User);
        if (validated == null) return Task.FromResult<IActionResult>(UnauthorizedError("Invalid guest session."));

        var (grant, session) = validated.Value;
        if (!_shareService.AuthorizeGuestAccess(User, ExternalShareCapabilities.ResourceTypeAlbum, shareId, requiredCapability: null))
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        return _mediaService.StreamPublishedAlbumZipAsync(
            HttpContext,
            grant,
            clientRateKey: $"guest:{session.Id}",
            cancellationToken,
            downloadAttemptId: dl);
    }

    [HttpGet("{shareId}/media/{mediaId}")]
    [HttpHead("{shareId}/media/{mediaId}")]
    public Task<IActionResult> GetMediaAsync(
        [FromRoute] string shareId,
        [FromRoute] string mediaId,
        [FromQuery] bool download = false,
        CancellationToken cancellationToken = default) =>
        ServeGuestMediaCoreAsync(shareId, mediaId, thumb: false, smallThumb: false, forceDownload: download, cancellationToken);

    [HttpGet("{shareId}/media/{mediaId}/thumb")]
    [HttpHead("{shareId}/media/{mediaId}/thumb")]
    public Task<IActionResult> GetMediaThumbnailAsync(
        [FromRoute] string shareId,
        [FromRoute] string mediaId,
        [FromQuery] string? s = null,
        CancellationToken cancellationToken = default) =>
        ServeGuestMediaCoreAsync(
            shareId,
            mediaId,
            thumb: true,
            smallThumb: string.Equals(s, "sm", StringComparison.OrdinalIgnoreCase),
            forceDownload: false,
            cancellationToken);

    private Task<IActionResult> ServeGuestMediaCoreAsync(
        string shareId,
        string mediaId,
        bool thumb,
        bool smallThumb,
        bool forceDownload,
        CancellationToken cancellationToken)
    {
        var validated = _shareService.ValidateGuestPrincipal(User);
        if (validated == null) return Task.FromResult<IActionResult>(UnauthorizedError("Invalid guest session."));

        var (grant, session) = validated.Value;
        if (!_shareService.AuthorizeGuestAccess(User, ExternalShareCapabilities.ResourceTypeAlbum, shareId, requiredCapability: null))
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        var album = _albums.GetById(grant.ResourceId);
        if (album == null)
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        var media = album.Media.FirstOrDefault(m => string.Equals(m.Id, mediaId, StringComparison.Ordinal));
        if (media == null)
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        bool canView = settings.IsPublished ||
                       string.Equals(media.AddedByGuestSessionId, session.Id, StringComparison.Ordinal);
        if (!canView)
        {
            // Strict fail-closed: return 404 (no existence oracle) for any other photo while Collecting.
            return Task.FromResult<IActionResult>(NotFound());
        }

        return _mediaService.ServeMediaAsync(
            ControllerContext?.HttpContext,
            grant,
            album,
            media,
            thumb,
            smallThumb,
            forceDownload,
            cancellationToken);
    }

    internal static bool IsAllowedGuestMedia(string? contentType, string fileName) =>
        EventAlbumMediaService.IsAllowedEventMedia(contentType, fileName);

    internal static bool IsUploadRateLimited(string sessionId) =>
        EventAlbumMediaService.IsUploadRateLimited($"guest:{sessionId}");
}

public sealed class PublicAlbumUploadResultDto
{
    public string MediaId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public bool HasThumbnail { get; set; }
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }
    public double? DurationSeconds { get; set; }
    public string Category { get; set; } = "albums";
    public string ContextId { get; set; } = string.Empty;
}
