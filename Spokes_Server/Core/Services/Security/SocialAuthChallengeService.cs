using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Spokes_Server.Core.Services.Security;

public enum SocialAuthClientMode
{
    Web = 0,
    Mobile = 1,
    Desktop = 2
}

public sealed record SocialAuthChallenge(
    string State,
    string CodeVerifier,
    string CodeChallenge,
    string BrowserCorrelationToken,
    string Provider,
    string ReturnUrl,
    string? DeviceId,
    bool IsMobile,
    string? MobileState,
    string? InviteToken,
    bool GateSatisfied,
    bool IsReturningMemberFlow,
    DateTime ExpiresAtUtc,
    string? LinkTargetEmployeeId = null,
    string? InitiatingSessionId = null,
    string CallbackUrl = "",
    SocialAuthClientMode ClientMode = SocialAuthClientMode.Web,
    int? DesktopCallbackPort = null)
{
    public bool IsNativeExternalFlow => IsMobile || ClientMode != SocialAuthClientMode.Web;
}

public enum SocialAuthTicketPurpose
{
    Login = 0,
    SelfLink = 1
}

public sealed record MobileRelayCompletionTicket(
    string Code,
    string DeviceId,
    string MobileState,
    string Provider,
    bool IsPendingApproval,
    string? EmployeeId,
    string? OpenIdAccountId,
    string? Sub,
    string? DisplayName,
    string? Email,
    DateTime ExpiresAtUtc,
    string? LinkTargetEmployeeId = null,
    string? InitiatingSessionId = null,
    SocialAuthTicketPurpose Purpose = SocialAuthTicketPurpose.Login,
    string? ProviderSub = null,
    string? InviteToken = null,
    bool GateSatisfied = false,
    SocialAuthClientMode ClientMode = SocialAuthClientMode.Mobile,
    string ReturnUrl = "/");

/// <summary>
/// Manages short-lived, single-use OAuth challenges, browser correlation nonces,
/// mobile relay completion tickets, and per-IP rate limiting for access-code entry.
/// </summary>
public class SocialAuthChallengeService
{
    public static readonly TimeSpan DefaultChallengeTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultMobileTicketTtl = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan DefaultLocalTurnstilePassTtl = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, SocialAuthChallenge> _challenges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MobileRelayCompletionTicket> _mobileTickets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LocalTurnstilePass> _localTurnstilePasses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RateBucket> _rateBuckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public SocialAuthChallengeService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static bool IsValidDesktopCallbackPort(int? port) => port is >= 1024 and <= 65535;

    public SocialAuthChallenge CreateChallenge(
        string provider,
        string returnUrl,
        string? deviceId,
        bool isMobile,
        string? mobileState,
        string? inviteToken,
        bool gateSatisfied,
        bool isReturningMemberFlow,
        TimeSpan? ttl = null,
        string? linkTargetEmployeeId = null,
        string? initiatingSessionId = null,
        string? callbackUrl = null,
        SocialAuthClientMode? clientMode = null,
        int? desktopCallbackPort = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        PruneExpired(now);

        var resolvedClientMode = clientMode ?? (isMobile ? SocialAuthClientMode.Mobile : SocialAuthClientMode.Web);
        var resolvedDesktopPort = resolvedClientMode == SocialAuthClientMode.Desktop && IsValidDesktopCallbackPort(desktopCallbackPort)
            ? desktopCallbackPort
            : null;

        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var codeVerifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var codeChallenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(codeVerifier)));
        var correlationToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

        var challenge = new SocialAuthChallenge(
            State: state,
            CodeVerifier: codeVerifier,
            CodeChallenge: codeChallenge,
            BrowserCorrelationToken: correlationToken,
            Provider: provider.Trim().ToLowerInvariant(),
            ReturnUrl: string.IsNullOrWhiteSpace(returnUrl) ? "/" : returnUrl,
            DeviceId: string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim(),
            IsMobile: resolvedClientMode == SocialAuthClientMode.Mobile,
            MobileState: string.IsNullOrWhiteSpace(mobileState) ? null : mobileState.Trim(),
            InviteToken: string.IsNullOrWhiteSpace(inviteToken) ? null : inviteToken.Trim(),
            GateSatisfied: gateSatisfied,
            IsReturningMemberFlow: isReturningMemberFlow,
            ExpiresAtUtc: now.Add(ttl ?? DefaultChallengeTtl),
            LinkTargetEmployeeId: string.IsNullOrWhiteSpace(linkTargetEmployeeId) ? null : linkTargetEmployeeId.Trim(),
            InitiatingSessionId: string.IsNullOrWhiteSpace(initiatingSessionId) ? null : initiatingSessionId.Trim(),
            CallbackUrl: string.IsNullOrWhiteSpace(callbackUrl) ? string.Empty : callbackUrl.Trim(),
            ClientMode: resolvedClientMode,
            DesktopCallbackPort: resolvedDesktopPort);

        _challenges[state] = challenge;
        return challenge;
    }

    public bool TryConsumeChallenge(
        string? state,
        string? browserCorrelationToken,
        out SocialAuthChallenge? challenge)
    {
        challenge = null;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        PruneExpired(now);

        if (string.IsNullOrWhiteSpace(state))
        {
            return false;
        }

        if (!_challenges.TryRemove(state.Trim(), out var found))
        {
            return false;
        }

        if (now >= found.ExpiresAtUtc)
        {
            return false;
        }

        // For standard web flows, require matching HttpOnly browser correlation cookie
        // to block login-CSRF. Native external-browser flows (Mobile ASWebAuthenticationSession/AuthTabIntent
        // and Desktop RFC 8252 system-browser loopback) do not share the app WebView cookie jar
        // and instead enforce state + deviceId binding on completion-ticket exchange.
        if (!found.IsNativeExternalFlow)
        {
            if (string.IsNullOrWhiteSpace(browserCorrelationToken) ||
                !FixedEquals(found.BrowserCorrelationToken, browserCorrelationToken.Trim()))
            {
                return false;
            }
        }

        challenge = found;
        return true;
    }

    public MobileRelayCompletionTicket CreateMobileTicket(
        string deviceId,
        string mobileState,
        string provider,
        bool isPendingApproval,
        string? employeeId = null,
        string? openIdAccountId = null,
        string? sub = null,
        string? displayName = null,
        string? email = null,
        TimeSpan? ttl = null,
        string? linkTargetEmployeeId = null,
        string? initiatingSessionId = null,
        SocialAuthTicketPurpose purpose = SocialAuthTicketPurpose.Login,
        string? providerSub = null,
        string? inviteToken = null,
        bool gateSatisfied = false,
        SocialAuthClientMode clientMode = SocialAuthClientMode.Mobile,
        string? returnUrl = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        PruneExpired(now);

        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var ticket = new MobileRelayCompletionTicket(
            Code: code,
            DeviceId: deviceId.Trim(),
            MobileState: mobileState.Trim(),
            Provider: provider.Trim().ToLowerInvariant(),
            IsPendingApproval: isPendingApproval,
            EmployeeId: employeeId,
            OpenIdAccountId: openIdAccountId,
            Sub: sub,
            DisplayName: displayName,
            Email: email,
            ExpiresAtUtc: now.Add(ttl ?? DefaultMobileTicketTtl),
            LinkTargetEmployeeId: string.IsNullOrWhiteSpace(linkTargetEmployeeId) ? null : linkTargetEmployeeId.Trim(),
            InitiatingSessionId: string.IsNullOrWhiteSpace(initiatingSessionId) ? null : initiatingSessionId.Trim(),
            Purpose: purpose,
            ProviderSub: string.IsNullOrWhiteSpace(providerSub) ? null : providerSub.Trim(),
            InviteToken: string.IsNullOrWhiteSpace(inviteToken) ? null : inviteToken.Trim(),
            GateSatisfied: gateSatisfied,
            ClientMode: clientMode == SocialAuthClientMode.Web ? SocialAuthClientMode.Mobile : clientMode,
            ReturnUrl: string.IsNullOrWhiteSpace(returnUrl) ? "/" : returnUrl.Trim());

        _mobileTickets[code] = ticket;
        return ticket;
    }

    public bool TryConsumeMobileTicket(
        string? code,
        string? deviceId,
        string? mobileState,
        out MobileRelayCompletionTicket? ticket)
    {
        ticket = null;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        PruneExpired(now);

        if (string.IsNullOrWhiteSpace(code) ||
            string.IsNullOrWhiteSpace(deviceId) ||
            string.IsNullOrWhiteSpace(mobileState))
        {
            return false;
        }

        if (!_mobileTickets.TryRemove(code.Trim(), out var found))
        {
            return false;
        }

        if (now >= found.ExpiresAtUtc)
        {
            return false;
        }

        if (!FixedEquals(found.DeviceId, deviceId.Trim()) ||
            !FixedEquals(found.MobileState, mobileState.Trim()))
        {
            return false;
        }

        ticket = found;
        return true;
    }

    public string CreateLocalTurnstilePass(string siteKey, TimeSpan? ttl = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
        {
            throw new ArgumentException("Site key is required to issue a Local Turnstile pass.", nameof(siteKey));
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        PruneExpired(now);

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var pass = new LocalTurnstilePass(
            SiteKeyFingerprint: ComputeSiteKeyFingerprint(siteKey),
            ExpiresAtUtc: now.Add(ttl ?? DefaultLocalTurnstilePassTtl));

        _localTurnstilePasses[token] = pass;
        return token;
    }

    public bool HasValidLocalTurnstilePass(string? passToken, string? siteKey)
    {
        if (string.IsNullOrWhiteSpace(passToken) || string.IsNullOrWhiteSpace(siteKey))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var trimmed = passToken.Trim();
        if (!_localTurnstilePasses.TryGetValue(trimmed, out var pass))
        {
            return false;
        }

        if (now >= pass.ExpiresAtUtc)
        {
            _localTurnstilePasses.TryRemove(trimmed, out _);
            return false;
        }

        return FixedEquals(pass.SiteKeyFingerprint, ComputeSiteKeyFingerprint(siteKey));
    }

    public bool TryConsumeLocalTurnstilePass(string? passToken, string? siteKey)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        PruneExpired(now);

        if (string.IsNullOrWhiteSpace(passToken) || string.IsNullOrWhiteSpace(siteKey))
        {
            return false;
        }

        if (!_localTurnstilePasses.TryRemove(passToken.Trim(), out var pass))
        {
            return false;
        }

        if (now >= pass.ExpiresAtUtc)
        {
            return false;
        }

        return FixedEquals(pass.SiteKeyFingerprint, ComputeSiteKeyFingerprint(siteKey));
    }

    public bool TryAcquireRateLimit(string bucketKey, int maxRequests, TimeSpan window)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var bucket = _rateBuckets.GetOrAdd(bucketKey, _ => new RateBucket(now.Add(window)));

        lock (bucket)
        {
            if (now >= bucket.WindowEndUtc)
            {
                bucket.Count = 0;
                bucket.WindowEndUtc = now.Add(window);
            }

            bucket.Count++;
            return bucket.Count <= maxRequests;
        }
    }

    private void PruneExpired(DateTime utcNow)
    {
        foreach (var kv in _challenges)
        {
            if (utcNow >= kv.Value.ExpiresAtUtc)
            {
                _challenges.TryRemove(kv.Key, out _);
            }
        }

        foreach (var kv in _mobileTickets)
        {
            if (utcNow >= kv.Value.ExpiresAtUtc)
            {
                _mobileTickets.TryRemove(kv.Key, out _);
            }
        }

        foreach (var kv in _localTurnstilePasses)
        {
            if (utcNow >= kv.Value.ExpiresAtUtc)
            {
                _localTurnstilePasses.TryRemove(kv.Key, out _);
            }
        }

        if (_rateBuckets.Count > 2000)
        {
            foreach (var kv in _rateBuckets)
            {
                if (utcNow >= kv.Value.WindowEndUtc)
                {
                    _rateBuckets.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    private static string ComputeSiteKeyFingerprint(string siteKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(siteKey.Trim())));

    private static bool FixedEquals(string left, string right)
    {
        var lh = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rh = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(lh, rh);
    }

    private sealed record LocalTurnstilePass(string SiteKeyFingerprint, DateTime ExpiresAtUtc);

    private sealed class RateBucket(DateTime windowEndUtc)
    {
        public DateTime WindowEndUtc = windowEndUtc;
        public int Count;
    }
}
