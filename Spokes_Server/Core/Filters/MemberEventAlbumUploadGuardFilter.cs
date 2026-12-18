using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Filters;

/// <summary>
/// Enforces authenticated member Event Album upload authorization, rate limit, remaining quota,
/// demo-mode restrictions, disk-health gates, Content-Length caps, and runtime-configured FormOptions
/// BEFORE ASP.NET Core binds/buffers [FromForm] multipart streams to temp disk.
/// Runs at Order = 1000 (after DisableRequestSizeLimit = 900).
/// </summary>
public sealed class MemberEventAlbumUploadGuardFilter : IAsyncResourceFilter, IOrderedFilter
{
    private readonly ExternalShareService _shareService;
    private readonly UserService _userService;
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly AlbumRepository? _albums;
    private readonly IStorageHealthService? _storageHealth;
    private readonly IConfiguration? _config;

    public MemberEventAlbumUploadGuardFilter(
        ExternalShareService shareService,
        UserService userService,
        CompanyProfileRepository companyProfiles,
        IStorageHealthService? storageHealth = null,
        IConfiguration? config = null,
        CommunicationContext? communicationContext = null)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _userService = userService ?? throw new ArgumentNullException(nameof(userService));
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

        var member = _userService.GetEmployee(context.HttpContext.User);
        if (member is not { IsActiveUnsuspended: true })
        {
            context.Result = new ObjectResult(SpokesResult.Failure("Active member session required.", "FORBIDDEN"))
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        var grant = _shareService.GetValidShareLinkById(shareId);
        if (grant == null ||
            !string.Equals(grant.ResourceType, ExternalShareCapabilities.ResourceTypeAlbum, StringComparison.OrdinalIgnoreCase))
        {
            context.Result = new NotFoundObjectResult(SpokesResult.Failure("This event album link is no longer active.", "LINK_INVALID"));
            return;
        }

        var guardError = EventAlbumMediaService.ValidateAndApplyUploadGuard(
            context.HttpContext,
            grant,
            $"member:{member.Id}",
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
