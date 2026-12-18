using System;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace Spokes_Server.Core.Services.Security;

public sealed record SocialUnlockGrant(
    string Kind, // "server_code" | "invite_code"
    string? InviteToken,
    long IssuedAtUnix,
    string? ServerCodeId = null);

public static class SocialUnlockCookieHelper
{
    public const string UnlockCookieName = "Spokes_Social_Unlock";
    public const string CorrelationCookieName = "Spokes_Social_Corr";
    public const string LocalTurnstilePassCookieName = "Spokes_Turnstile_Pass";
    private const string UnlockPurpose = "Spokes.SocialUnlockGrant.v1";

    public static void SetUnlockGrant(
        HttpContext context,
        IDataProtectionProvider dataProtection,
        string kind,
        string? inviteToken = null,
        string? serverCodeId = null)
    {
        var protector = dataProtection.CreateProtector(UnlockPurpose);
        var grant = new SocialUnlockGrant(kind, inviteToken, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), serverCodeId);
        var payload = JsonSerializer.Serialize(grant);
        var protectedValue = protector.Protect(payload);

        context.Response.Cookies.Append(UnlockCookieName, protectedValue, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = TimeSpan.FromMinutes(30),
            Path = "/"
        });
    }

    public static SocialUnlockGrant? TryReadUnlockGrant(HttpContext context, IDataProtectionProvider dataProtection)
    {
        if (!context.Request.Cookies.TryGetValue(UnlockCookieName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var protector = dataProtection.CreateProtector(UnlockPurpose);
            var json = protector.Unprotect(raw);
            var grant = JsonSerializer.Deserialize<SocialUnlockGrant>(json);
            if (grant == null) return null;

            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (nowUnix - grant.IssuedAtUnix > 30 * 60)
            {
                return null;
            }

            return grant;
        }
        catch
        {
            return null;
        }
    }

    public static void ClearUnlockGrant(HttpContext context)
    {
        context.Response.Cookies.Delete(UnlockCookieName, new CookieOptions { Path = "/" });
    }

    public static void SetCorrelationCookie(HttpContext context, string correlationToken)
    {
        context.Response.Cookies.Append(CorrelationCookieName, correlationToken, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = TimeSpan.FromMinutes(15),
            Path = "/"
        });
    }

    public static string? ReadCorrelationCookie(HttpContext context) =>
        context.Request.Cookies.TryGetValue(CorrelationCookieName, out var value) ? value : null;

    public static void ClearCorrelationCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(CorrelationCookieName, new CookieOptions { Path = "/" });
    }

    public static void SetLocalTurnstilePassCookie(HttpContext context, string passToken, TimeSpan? maxAge = null)
    {
        context.Response.Cookies.Append(LocalTurnstilePassCookieName, passToken, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = maxAge ?? SocialAuthChallengeService.DefaultLocalTurnstilePassTtl,
            Path = "/"
        });
    }

    public static string? ReadLocalTurnstilePassCookie(HttpContext context) =>
        context.Request.Cookies.TryGetValue(LocalTurnstilePassCookieName, out var value) ? value : null;

    public static void ClearLocalTurnstilePassCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(LocalTurnstilePassCookieName, new CookieOptions { Path = "/" });
    }
}
