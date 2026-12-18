using System;
using System.Net;
using Microsoft.AspNetCore.Http;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Security;

/// <summary>
/// Canonical authentication recovery reason codes and transport/scheme mismatch diagnostics
/// shared across middleware, SSO endpoints, Blazor boot config, and the Static SSR
/// <c>/session-expired</c> recovery page.
/// </summary>
public static class AuthRecoveryDiagnostics
{
    public const string ReasonSessionExpired = "session_expired";
    public const string ReasonHttpRequired = "http_required";
    public const string ReasonWsAuthMissing = "ws_auth_missing";
    public const string ReasonCookieLoop = "cookie_loop";
    public const string ReasonSsoError = "sso_error";

    /// <summary>
    /// Normalizes a query-string reason parameter to one of the canonical recovery reason codes.
    /// Unknown or missing values fall back to <see cref="ReasonSessionExpired"/>.
    /// </summary>
    public static string NormalizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return ReasonSessionExpired;
        }

        return reason.Trim().ToLowerInvariant() switch
        {
            ReasonHttpRequired => ReasonHttpRequired,
            ReasonWsAuthMissing => ReasonWsAuthMissing,
            ReasonCookieLoop => ReasonCookieLoop,
            ReasonSsoError => ReasonSsoError,
            _ => ReasonSessionExpired
        };
    }

    /// <summary>
    /// Returns <c>true</c> for active diagnostic failure reasons where <c>/session-expired</c>
    /// must remain visible and never auto-redirect back to the app root even if the HTTP request
    /// carries an authenticated session cookie.
    /// </summary>
    public static bool IsDiagnosticErrorReason(string? reason)
    {
        var normalized = NormalizeReason(reason);
        return normalized is ReasonHttpRequired or ReasonWsAuthMissing or ReasonCookieLoop or ReasonSsoError;
    }

    /// <summary>
    /// Builds a relative <c>/session-expired</c> URL with optional canonical <c>reason</c>
    /// and safe <c>returnUrl</c> query parameters.
    /// </summary>
    public static string BuildSessionExpiredUrl(string? reason, string? safeReturnUrl)
    {
        var normalizedReason = NormalizeReason(reason);
        bool includeReason = !string.Equals(normalizedReason, ReasonSessionExpired, StringComparison.Ordinal);
        bool includeReturnUrl = !string.IsNullOrWhiteSpace(safeReturnUrl) && !string.Equals(safeReturnUrl, "/", StringComparison.Ordinal);

        if (!includeReason && !includeReturnUrl)
        {
            return "/session-expired";
        }

        if (includeReason && includeReturnUrl)
        {
            return $"/session-expired?reason={Uri.EscapeDataString(normalizedReason)}&returnUrl={Uri.EscapeDataString(safeReturnUrl!)}";
        }

        if (includeReason)
        {
            return $"/session-expired?reason={Uri.EscapeDataString(normalizedReason)}";
        }

        return $"/session-expired?returnUrl={Uri.EscapeDataString(safeReturnUrl!)}";
    }

    /// <summary>
    /// Parses <paramref name="serverPublicUrl"/> if and only if it is an absolute <c>https://</c> URI.
    /// </summary>
    public static Uri? TryGetHttpsPublicUri(string? serverPublicUrl)
    {
        if (string.IsNullOrWhiteSpace(serverPublicUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(serverPublicUrl.Trim(), UriKind.Absolute, out var publicUri))
        {
            return null;
        }

        return string.Equals(publicUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? publicUri
            : null;
    }

    /// <summary>
    /// Returns <c>true</c> when a non-loopback client connects over plain HTTP (without HTTPS
    /// transport or <c>X-Forwarded-Proto: https</c>) to a configured server whose
    /// <see cref="SystemConfig.ServerPublicUrl"/> requires HTTPS—a state in which browsers
    /// silently drop <c>Secure</c> session cookies and enter auth redirect loops.
    /// </summary>
    public static bool IsHttpsTransportMismatch(HttpContext? context, SystemConfig? sysConfig)
    {
        if (context == null || sysConfig == null)
        {
            return false;
        }

        bool transportIsHttps = context.Items.TryGetValue("Spokes.TransportIsHttps", out var transportObj) && transportObj is bool flag
            ? flag
            : (context.Request.IsHttps ||
               string.Equals(context.Request.Headers["X-Forwarded-Proto"].ToString(), Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

        var rawIp = context.Items.TryGetValue("Spokes.RawRemoteIp", out var ipObj) && ipObj is IPAddress ip
            ? ip
            : context.Connection.RemoteIpAddress;

        return IsHttpsTransportMismatch(
            transportIsHttps,
            rawIp,
            context.Request.Host.Host,
            sysConfig.ServerPublicUrl,
            sysConfig.IsSetupComplete);
    }

    /// <summary>
    /// Pure overload of <see cref="IsHttpsTransportMismatch(HttpContext?, SystemConfig?)"/> for unit testing.
    /// </summary>
    public static bool IsHttpsTransportMismatch(
        bool transportIsHttps,
        IPAddress? rawRemoteIp,
        string? requestHost,
        string? serverPublicUrl,
        bool isSetupComplete)
    {
        if (!isSetupComplete || transportIsHttps)
        {
            return false;
        }

        if (TryGetHttpsPublicUri(serverPublicUrl) == null)
        {
            return false;
        }

        if (IsLoopbackHost(requestHost))
        {
            return false;
        }

        if (rawRemoteIp == null || IPAddress.IsLoopback(rawRemoteIp))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Builds a safe absolute <c>https://</c> destination URL pointing to the configured
    /// <see cref="SystemConfig.ServerPublicUrl"/> origin plus <paramref name="safeReturnUrl"/>.
    /// </summary>
    public static string? BuildHttpsUpgradeUrl(SystemConfig? sysConfig, string? safeReturnUrl)
    {
        var publicUri = TryGetHttpsPublicUri(sysConfig?.ServerPublicUrl);
        if (publicUri == null)
        {
            return null;
        }

        var origin = publicUri.GetLeftPart(UriPartial.Authority);
        var path = !string.IsNullOrWhiteSpace(safeReturnUrl) && safeReturnUrl.StartsWith('/') && !safeReturnUrl.StartsWith("//")
            ? safeReturnUrl
            : "/";

        return path == "/" ? origin : origin + path;
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var trimmed = host.Trim().Trim('[', ']');
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out var ip) && IPAddress.IsLoopback(ip);
    }
}
