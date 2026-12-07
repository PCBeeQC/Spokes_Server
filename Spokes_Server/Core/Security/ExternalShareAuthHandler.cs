using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Security;

public class ExternalShareAuthOptions : AuthenticationSchemeOptions { }

/// <summary>
/// Dedicated, physically isolated ASP.NET Core authentication handler for external guest share sessions.
/// Never registered inside the default <c>"Smart"</c> scheme, guaranteeing fail-closed isolation
/// from all internal <c>[Authorize]</c> pages and APIs.
/// </summary>
public class ExternalShareAuthHandler : AuthenticationHandler<ExternalShareAuthOptions>
{
    public ExternalShareAuthHandler(
        IOptionsMonitor<ExternalShareAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? rawSessionToken = Request.Headers[ExternalShareAuthConstants.HeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawSessionToken))
        {
            Request.Cookies.TryGetValue(ExternalShareAuthConstants.CookieName, out rawSessionToken);
        }

        if (string.IsNullOrWhiteSpace(rawSessionToken))
        {
            Logger.LogWarning("[ExternalShare] No guest session cookie/header on {Path} (IsHttps={IsHttps})", Request.Path, Request.IsHttps);
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var shareService = Context.RequestServices.GetRequiredService<ExternalShareService>();
        var validated = shareService.ValidateGuestSession(rawSessionToken);
        if (validated == null)
        {
            Logger.LogWarning("[ExternalShare] Rejected invalid/expired/revoked guest session cookie on {Path}", Request.Path);
            return Task.FromResult(AuthenticateResult.Fail("External share session is invalid, expired, or revoked."));
        }

        var (link, session) = validated.Value;
        var identity = shareService.BuildGuestIdentity(link, session);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var path = Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/spokesapi/public", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        Response.Redirect("/s/expired");
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        var path = Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/spokesapi/public", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        Response.Redirect("/s/expired");
        return Task.CompletedTask;
    }
}
