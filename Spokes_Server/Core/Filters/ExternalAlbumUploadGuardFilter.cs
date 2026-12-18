using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Filters;

/// <summary>
/// Enforces external guest album upload authorization, guest rate limit, remaining guest quota,
/// demo-mode restrictions, disk-health gates, Content-Length caps, and runtime-configured FormOptions
/// BEFORE ASP.NET Core binds/buffers [FromForm] multipart streams to temp disk.
/// Runs at Order = 1000 (after DisableRequestSizeLimit = 900).
/// </summary>
public sealed class ExternalAlbumUploadGuardFilter : IAsyncResourceFilter, IOrderedFilter
{
    private readonly ExternalShareService _shareService;
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly AlbumRepository? _albums;
    private readonly IStorageHealthService? _storageHealth;
    private readonly IConfiguration? _config;

    public ExternalAlbumUploadGuardFilter(
        ExternalShareService shareService,
        CompanyProfileRepository companyProfiles,
        IStorageHealthService? storageHealth = null,
        IConfiguration? config = null,
        CommunicationContext? communicationContext = null)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _companyProfiles = companyProfiles ?? throw new ArgumentNullException(nameof(companyProfiles));
        _albums = communicationContext?.Albums;
        _storageHealth = storageHealth;
        _config = config;
    }

    public int Order => 1000;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var shareId = context.RouteData.Values["shareId"]?.ToString() ?? string.Empty;
        if (!FileHelper.IsValidPathSegment(shareId))
        {
            context.Result = new BadRequestObjectResult(SpokesResult.Failure("Invalid share parameter."));
            return;
        }

        var validated = _shareService.ValidateGuestPrincipal(context.HttpContext.User);
        if (validated == null)
        {
            context.Result = new UnauthorizedObjectResult(SpokesResult.Failure("Invalid guest session.", "UNAUTHORIZED"));
            return;
        }

        var (grant, session) = validated.Value;
        if (!_shareService.AuthorizeGuestAccess(context.HttpContext.User, ExternalShareCapabilities.ResourceTypeAlbum, shareId, ExternalShareCapabilities.Album.Upload))
        {
            context.Result = new ObjectResult(SpokesResult.Failure("Uploads are currently closed for this album link.", "UPLOADS_CLOSED"))
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        var guardError = EventAlbumMediaService.ValidateAndApplyUploadGuard(
            context.HttpContext,
            grant,
            $"guest:{session.Id}",
            _companyProfiles,
            _albums,
            _storageHealth,
            _config);
        if (guardError != null)
        {
            context.Result = guardError;
            return;
        }

        await next();
    }
}
