using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Controllers;

/// <summary>
/// Generic Static SSR redemption gate for external share links (<c>POST /s/{token}/redeem</c>).
/// Validates the opaque token (and optional passcode), mints a scoped <c>Spokes_Share_Session</c>
/// HttpOnly cookie, and redirects the guest into the isolated <c>/s/app/...</c> surface.
/// </summary>
[Route("s")]
[AllowAnonymous]
public class PublicShareRedeemController : Controller
{
    private readonly ExternalShareService _shareService;
    private readonly ILogger<PublicShareRedeemController>? _logger;

    public PublicShareRedeemController(
        ExternalShareService shareService,
        ILogger<PublicShareRedeemController>? logger = null)
    {
        _shareService = shareService ?? throw new ArgumentNullException(nameof(shareService));
        _logger = logger;
    }

    private bool ResolveTransportIsHttps() =>
        HttpContext.Items.TryGetValue("Spokes.TransportIsHttps", out var raw) && raw is bool transportIsHttps
            ? transportIsHttps
            : Request.IsHttps;

    [HttpPost("{token}/redeem")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> RedeemAsync(
        [FromRoute] string token,
        [FromForm] string? passcode,
        [FromForm] string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        var activeLink = _shareService.ResolveActiveLinkByRawToken(token);
        if (activeLink != null &&
            Request.Cookies.TryGetValue(ExternalShareAuthConstants.CookieName, out var existingRawToken) &&
            !string.IsNullOrWhiteSpace(existingRawToken))
        {
            var existingSession = _shareService.TryResumeGuestSessionForLink(existingRawToken, activeLink);
            if (existingSession != null)
            {
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    _shareService.UpdateGuestDisplayName(existingSession.Id, displayName);
                }

                var resumeLanding = await _shareService.ResolveLandingAsync(token, authenticatedMember: null, cancellationToken);
                if (resumeLanding != null && !string.IsNullOrWhiteSpace(resumeLanding.DestinationPath))
                {
                    AppendGuestSessionCookie(existingRawToken, existingSession.ExpiresAtUtc);
                    return Redirect(resumeLanding.DestinationPath);
                }
            }
        }

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString();
        var result = await _shareService.RedeemAsync(
            token,
            passcode,
            remoteIp,
            initialDisplayName: displayName,
            cancellationToken: cancellationToken);
        if (!result.IsSuccess || result.Value == null)
        {
            _logger?.LogWarning(
                "[ExternalShare] Redemption failed from {RemoteIp}: code={Code}, reason={Error}",
                remoteIp ?? "unknown", result.Code ?? "UNKNOWN", result.ErrorMessage ?? string.Empty);

            var errCode = result.Code switch
            {
                "INVALID_PASSCODE" => "passcode",
                "PASSCODE_LOCKED" => "locked",
                "RATE_LIMITED" => "rate",
                "LIMIT_REACHED" => "limit",
                _ => "invalid"
            };

            if (errCode == "invalid")
            {
                return Redirect("/s/expired");
            }

            return Redirect($"/s/{Uri.EscapeDataString(token)}?err={errCode}");
        }

        var redeemed = result.Value;
        AppendGuestSessionCookie(redeemed.RawSessionToken, redeemed.Session.ExpiresAtUtc);

        return Redirect(redeemed.DestinationPath);
    }

    private void AppendGuestSessionCookie(string rawSessionToken, DateTime expiresAtUtc)
    {
        bool isSecureCookie = ResolveTransportIsHttps();
        var sessionMaxAge = expiresAtUtc - DateTime.UtcNow;
        if (sessionMaxAge < TimeSpan.FromMinutes(1))
        {
            sessionMaxAge = TimeSpan.FromMinutes(1);
        }

        Response.Cookies.Append(
            ExternalShareAuthConstants.CookieName,
            rawSessionToken,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = isSecureCookie,
                Path = "/",
                MaxAge = sessionMaxAge,
                IsEssential = true
            });
    }

    [HttpPost("logout")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> LogoutAsync(CancellationToken cancellationToken)
    {
        if (Request.Cookies.TryGetValue(ExternalShareAuthConstants.CookieName, out var rawSessionToken) &&
            !string.IsNullOrWhiteSpace(rawSessionToken))
        {
            var validated = _shareService.ValidateGuestSession(rawSessionToken);
            if (validated != null)
            {
                await _shareService.RevokeGuestSessionAsync(validated.Value.Session.Id, ExternalShareRevocationReasons.GuestSignedOut, cancellationToken);
            }
        }

        Response.Cookies.Delete(ExternalShareAuthConstants.CookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = ResolveTransportIsHttps(),
            Path = "/"
        });

        return Redirect("/s/expired");
    }
}
