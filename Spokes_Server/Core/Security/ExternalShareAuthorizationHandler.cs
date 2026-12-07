using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Security;

public sealed class ExternalShareRequirement : IAuthorizationRequirement
{
    public string? TargetResourceType { get; }
    public string? RequiredCapability { get; }
    public string? RouteIdKey { get; }

    public ExternalShareRequirement(
        string? targetResourceType = null,
        string? requiredCapability = null,
        string? routeIdKey = null)
    {
        TargetResourceType = targetResourceType;
        RequiredCapability = requiredCapability;
        RouteIdKey = routeIdKey;
    }
}

/// <summary>
/// Evaluates <see cref="ExternalShareRequirement"/> against live <see cref="ExternalShareService"/> state
/// and dispatches resource-ID and capability checks to the owning <c>IExternalShareResourceProvider</c>.
/// </summary>
public sealed class ExternalShareAuthorizationHandler : AuthorizationHandler<ExternalShareRequirement>
{
    private readonly ExternalShareService _shareService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ExternalShareAuthorizationHandler(
        ExternalShareService shareService,
        IHttpContextAccessor httpContextAccessor)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
    }

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        ExternalShareRequirement requirement)
    {
        var validated = _shareService.ValidateGuestPrincipal(context.User);
        if (validated == null)
        {
            return Task.CompletedTask;
        }

        var (grant, session) = validated.Value;

        if (!string.IsNullOrWhiteSpace(requirement.RequiredCapability) &&
            !grant.Capabilities.Contains(requirement.RequiredCapability))
        {
            return Task.CompletedTask;
        }

        // Resolve optional route-bound resource ID (from HTTP route values when available)
        string? routeTargetId = null;
        if (!string.IsNullOrWhiteSpace(requirement.RouteIdKey))
        {
            var httpContext = context.Resource as HttpContext ?? _httpContextAccessor.HttpContext;
            if (httpContext?.Request.RouteValues.TryGetValue(requirement.RouteIdKey, out var rawVal) == true && rawVal != null)
            {
                routeTargetId = rawVal.ToString();
            }
        }

        // If a specific target resource type or route ID is required, delegate strictly to the owning provider
        if (!string.IsNullOrWhiteSpace(requirement.TargetResourceType) || !string.IsNullOrWhiteSpace(routeTargetId))
        {
            if (!_shareService.AuthorizeGuestAccess(
                    context.User,
                    requirement.TargetResourceType ?? grant.ResourceType,
                    routeTargetId ?? grant.Id,
                    requirement.RequiredCapability))
            {
                return Task.CompletedTask;
            }
        }
        else if (!_shareService.TryGetProvider(grant.ResourceType, out _))
        {
            // Fail closed if no provider is registered for this resource type
            return Task.CompletedTask;
        }

        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
