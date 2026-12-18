using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Filters;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Controllers;

/// <summary>
/// Authenticated Spokes member API for Event Albums (<c>/albums/event/{ShareId}</c>).
/// Uses the default member <c>"Smart"</c> policy (requiring a live <c>EmployeeId</c> claim) and
/// delegates upload processing, thumbnailing, encryption, and streaming to the shared
/// <see cref="EventAlbumMediaService"/> without weakening <c>ExternalShare</c> guest isolation.
/// </summary>
[ApiController]
[Route("spokesapi/albums/event")]
[Authorize]
public sealed class MemberEventAlbumController : SpokesControllerBase
{
    private readonly ExternalShareService _shareService;
    private readonly UserService _userService;
    private readonly AlbumRepository _albums;
    private readonly AlbumService _albumService;
    private readonly EventAlbumMediaService _mediaService;

    [ActivatorUtilitiesConstructor]
    public MemberEventAlbumController(
        ExternalShareService shareService,
        UserService userService,
        CommunicationContext communicationContext,
        AlbumService albumService,
        EventAlbumMediaService mediaService)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _userService = userService ?? throw new ArgumentNullException(nameof(userService));
        _albums = communicationContext?.Albums ?? throw new ArgumentNullException(nameof(communicationContext));
        _albumService = albumService ?? throw new ArgumentNullException(nameof(albumService));
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
    }

    private bool TryResolveMemberAndGrant(
        string shareId,
        out Employee? member,
        out ExternalShareLink? grant,
        out IActionResult? errorResult)
    {
        member = _userService.GetEmployee(User);
        grant = null;
        if (member is not { IsActiveUnsuspended: true })
        {
            errorResult = ForbiddenError("Active member session required.", "FORBIDDEN");
            return false;
        }

        grant = _shareService.GetValidShareLinkById(shareId);
        if (grant == null ||
            !string.Equals(grant.ResourceType, ExternalShareCapabilities.ResourceTypeAlbum, StringComparison.OrdinalIgnoreCase))
        {
            errorResult = NotFoundError("This event album link is no longer active.", "LINK_INVALID");
            return false;
        }

        errorResult = null;
        return true;
    }

    [HttpPost("{shareId}/upload")]
    [DisableRequestSizeLimit]
    [TypeFilter(typeof(MemberEventAlbumUploadGuardFilter))]
    public Task<IActionResult> UploadMediaAsync(
        [FromRoute] string shareId,
        [FromForm] IFormFileCollection files,
        [FromForm] string? metadataJson = null)
    {
        if (!TryResolveMemberAndGrant(shareId, out var member, out var grant, out var errorResult) ||
            member == null ||
            grant == null)
        {
            return Task.FromResult(errorResult!);
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!grant.Capabilities.Contains(ExternalShareCapabilities.Album.Upload) || !settings.AllowsGuestUploads)
        {
            return Task.FromResult<IActionResult>(ForbiddenError("Uploads are currently closed for this album link.", "UPLOADS_CLOSED"));
        }

        return _mediaService.ProcessUploadBatchAsync(
            ControllerContext?.HttpContext,
            grant,
            files,
            metadataJson,
            actorRateKey: $"member:{member.Id}",
            auditUserId: member.Id,
            commitMedia: (album, mediaItems, plainKey) =>
                _albumService.AddMemberEventMedia(
                    album.Id,
                    member.Id,
                    grant.Id,
                    mediaItems,
                    plainAlbumKey: plainKey),
            buildMediaUrl: m =>
                $"/spokesapi/albums/event/{Uri.EscapeDataString(grant.Id)}/media/{Uri.EscapeDataString(m.Id)}");
    }

    [HttpPost("{shareId}/thumbnail/{mediaId}")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 10 * 1024 * 1024, ValueCountLimit = 8)]
    public Task<IActionResult> UploadVideoThumbnailAsync(
        [FromRoute] string shareId,
        [FromRoute] string mediaId,
        [FromForm] IFormFile file)
    {
        if (!TryResolveMemberAndGrant(shareId, out var member, out var grant, out var errorResult) ||
            member == null ||
            grant == null)
        {
            return Task.FromResult(errorResult!);
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!grant.Capabilities.Contains(ExternalShareCapabilities.Album.Upload) || !settings.AllowsGuestUploads)
        {
            return Task.FromResult<IActionResult>(ForbiddenError("Uploads are currently closed for this album link.", "UPLOADS_CLOSED"));
        }

        var album = _albums.GetById(grant.ResourceId);
        var media = album?.Media.FirstOrDefault(m =>
            string.Equals(m.Id, mediaId, StringComparison.Ordinal) &&
            string.Equals(m.AddedByUserId, member.Id, StringComparison.Ordinal) &&
            string.Equals(m.AddedByShareLinkId, grant.Id, StringComparison.Ordinal));
        if (album == null || media == null)
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        return _mediaService.ProcessVideoThumbnailAsync(
            grant,
            album,
            media,
            file,
            markHasThumbnail: () => _albumService.MarkMemberEventMediaHasThumbnail(album.Id, member.Id, grant.Id, media.Id));
    }

    [HttpDelete("{shareId}/media/{mediaId}")]
    public async Task<IActionResult> DeleteOwnMediaAsync([FromRoute] string shareId, [FromRoute] string mediaId)
    {
        if (!TryResolveMemberAndGrant(shareId, out var member, out var grant, out var errorResult) ||
            member == null ||
            grant == null)
        {
            return errorResult!;
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!grant.Capabilities.Contains(ExternalShareCapabilities.Album.Upload) || !settings.AllowsGuestUploads)
        {
            return ForbiddenError("Uploads are currently closed for this album link.", "UPLOADS_CLOSED");
        }

        var result = await _albumService.RemoveMemberEventMediaAsync(grant.ResourceId, member.Id, grant.Id, mediaId);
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
        if (!TryResolveMemberAndGrant(shareId, out var member, out var grant, out _))
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        return _mediaService.StreamPublishedAlbumZipAsync(
            HttpContext,
            grant!,
            clientRateKey: $"member:{member!.Id}",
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
        ServeMemberMediaCoreAsync(shareId, mediaId, thumb: false, smallThumb: false, forceDownload: download, cancellationToken);

    [HttpGet("{shareId}/media/{mediaId}/thumb")]
    [HttpHead("{shareId}/media/{mediaId}/thumb")]
    public Task<IActionResult> GetMediaThumbnailAsync(
        [FromRoute] string shareId,
        [FromRoute] string mediaId,
        [FromQuery] string? s = null,
        CancellationToken cancellationToken = default) =>
        ServeMemberMediaCoreAsync(
            shareId,
            mediaId,
            thumb: true,
            smallThumb: string.Equals(s, "sm", StringComparison.OrdinalIgnoreCase),
            forceDownload: false,
            cancellationToken);

    private Task<IActionResult> ServeMemberMediaCoreAsync(
        string shareId,
        string mediaId,
        bool thumb,
        bool smallThumb,
        bool forceDownload,
        CancellationToken cancellationToken)
    {
        if (!TryResolveMemberAndGrant(shareId, out var member, out var grant, out _))
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        var album = _albums.GetById(grant!.ResourceId);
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
        bool isOwnUpload = string.Equals(media.AddedByUserId, member!.Id, StringComparison.Ordinal);
        bool isAlbumOwner = string.Equals(album.OwnerId, member.Id, StringComparison.Ordinal);
        bool canView = settings.IsPublished || isOwnUpload || isAlbumOwner;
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
}
