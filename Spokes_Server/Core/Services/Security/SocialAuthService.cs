using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Silos;

namespace Spokes_Server.Core.Services.Security;

public sealed record RelayProviderInfo(string Id, string DisplayName);

public sealed record RelayCapabilitiesSnapshot(
    List<RelayProviderInfo> Providers,
    bool Reachable);

public sealed record SocialAuthIdentityResult(
    string Provider,
    string ProviderSub,
    string DisplayName,
    string Email,
    bool EmailVerified);

/// <summary>
/// Canonical Spokes_Server orchestrator for Spokes Pass Relayed Social Identity Providers,
/// server-local Cloudflare Turnstile verification, and encrypted access-code/secret management.
/// </summary>
public class SocialAuthService
{
    public const string TurnstileVerifyUrl = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
    private const string RelayCapabilitiesCacheKey = "Spokes.SocialAuth.RelayCapabilities";
    private static readonly TimeSpan RelayCapabilitiesCacheTtl = TimeSpan.FromMinutes(5);

    private readonly CoreContext _coreContext;
    private readonly SpokesRelayClient _relayClient;
    private readonly LicenseValidationService _licenseService;
    private readonly EncryptionService _encryptionService;
    private readonly SocialAuthChallengeService _challengeService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SocialAuthService> _logger;

    public SocialAuthService(
        CoreContext coreContext,
        SpokesRelayClient relayClient,
        LicenseValidationService licenseService,
        EncryptionService encryptionService,
        SocialAuthChallengeService challengeService,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<SocialAuthService> logger)
    {
        _coreContext = coreContext ?? throw new ArgumentNullException(nameof(coreContext));
        _relayClient = relayClient ?? throw new ArgumentNullException(nameof(relayClient));
        _licenseService = licenseService ?? throw new ArgumentNullException(nameof(licenseService));
        _encryptionService = encryptionService ?? throw new ArgumentNullException(nameof(encryptionService));
        _challengeService = challengeService ?? throw new ArgumentNullException(nameof(challengeService));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static string BuildCanonicalSubject(string provider, string providerSub) =>
        $"relay:{provider.Trim().ToLowerInvariant()}:{providerSub.Trim()}";

    public bool IsSocialLoginLicensedAndActive(out LicenseValidationResult validation)
    {
        var profile = _coreContext.CompanyProfile.Get();
        var serverConfig = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
        validation = _licenseService.ValidateLicense(profile.LicensePayload, serverConfig);
        return LicenseValidationService.IsLicenseActive(validation.Status);
    }

    /// <summary>
    /// Single source of truth for social login providers that are both enabled on this server
    /// AND actively configured on the Spokes Relay. Fails closed (empty list) when social login
    /// is disabled, unlicensed, or the relay is unreachable / has no configured providers.
    /// </summary>
    public async Task<List<string>> GetActiveSocialProvidersAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var profile = _coreContext.CompanyProfile.Get();
        var social = profile.Auth.SocialAuth;
        if (!social.Enabled || !IsSocialLoginLicensedAndActive(out _))
        {
            return [];
        }

        var capabilities = await GetRelayCapabilitiesAsync(forceRefresh, cancellationToken);
        if (!capabilities.Reachable || capabilities.Providers.Count == 0)
        {
            return [];
        }

        var relayConfigured = capabilities.Providers
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return SocialAuthProviders.Catalog
            .Where(p => social.IsProviderEnabled(p.Id) && relayConfigured.Contains(p.Id))
            .Select(p => p.Id)
            .ToList();
    }

    public async Task<bool> ShouldShowLandingPageAsync(CancellationToken cancellationToken = default)
    {
        var profile = _coreContext.CompanyProfile.Get();
        var activeProviders = await GetActiveSocialProvidersAsync(cancellationToken: cancellationToken);
        return profile.Auth.LandingPage.ShouldShowLandingPage(
            activeProviders.Count,
            profile.Auth.SocialAuth.IsLocalTurnstileActive);
    }

    public async Task<RelayCapabilitiesSnapshot> GetRelayCapabilitiesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && _cache.TryGetValue(RelayCapabilitiesCacheKey, out RelayCapabilitiesSnapshot? cached) && cached != null)
        {
            return cached;
        }

        try
        {
            var url = _relayClient.ResolveSocialAuthProvidersUrl();
            using var res = await _relayClient.GetAsync(url, cancellationToken, timeout: TimeSpan.FromSeconds(5));
            if (res.IsSuccessStatusCode && res.Json != null)
            {
                var list = new List<RelayProviderInfo>();
                if (res.Json.RootElement.TryGetProperty("providers", out var provArray) && provArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in provArray.EnumerateArray())
                    {
                        var id = el.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        var name = el.TryGetProperty("displayName", out var nameProp) ? nameProp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            list.Add(new RelayProviderInfo(id.Trim().ToLowerInvariant(), name ?? SocialAuthProviders.GetDisplayName(id)));
                        }
                    }
                }

                var snapshot = new RelayCapabilitiesSnapshot(list, Reachable: true);
                _cache.Set(RelayCapabilitiesCacheKey, snapshot, RelayCapabilitiesCacheTtl);
                return snapshot;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[SocialAuth] Failed to query relay provider capabilities.");
        }

        var fallback = new RelayCapabilitiesSnapshot([], Reachable: false);
        _cache.Set(RelayCapabilitiesCacheKey, fallback, TimeSpan.FromSeconds(30));
        return fallback;
    }

    public async Task<SpokesResult<string>> StartRelayAuthAsync(
        string provider,
        string callbackUrl,
        string clientState,
        string codeChallenge,
        CancellationToken cancellationToken = default)
    {
        var profile = _coreContext.CompanyProfile.Get();
        var socialConfig = profile.Auth.SocialAuth;

        if (!socialConfig.Enabled)
        {
            return SpokesResult<string>.Failure("Social login is disabled on this server.", "SOCIAL_DISABLED");
        }

        if (!SocialAuthProviders.IsSupported(provider) || !socialConfig.IsProviderEnabled(provider))
        {
            return SpokesResult<string>.Failure("This sign-in provider is not enabled.", "PROVIDER_DISABLED");
        }

        if (!IsSocialLoginLicensedAndActive(out _))
        {
            return SpokesResult<string>.Failure("A Spokes Pass is required for Social Login.", "LICENSE_EXPIRED");
        }

        var serverConfig = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
        var fingerprint = RelayTrialTicketService.ComputeFingerprint(serverConfig.ServerMasterRsaPublicKey)
            ?? serverConfig.DatabaseCreationId;
        var trialTicket = RelayTrialTicketService.GetTicketForCurrentKey(serverConfig);

        var startUrl = _relayClient.ResolveSocialAuthStartUrl();
        var requestBody = new
        {
            ServerId = serverConfig.DatabaseCreationId,
            ServerFingerprint = fingerprint,
            LicensePayload = string.IsNullOrWhiteSpace(profile.LicensePayload) ? null : profile.LicensePayload,
            TrialTicket = trialTicket,
            Provider = provider.Trim().ToLowerInvariant(),
            CallbackUrl = callbackUrl,
            ClientState = clientState,
            CodeChallenge = codeChallenge
        };

        try
        {
            using var res = await _relayClient.PostJsonAsync(startUrl, requestBody, cancellationToken, timeout: TimeSpan.FromSeconds(10));
            if (res.IsSuccessStatusCode && res.TryGetString("authorizeUrl", out var authorizeUrl) && !string.IsNullOrWhiteSpace(authorizeUrl))
            {
                return SpokesResult<string>.Success(authorizeUrl);
            }

            if (SpokesRelayClient.IsLicenseProblemCode(res.Code))
            {
                return SpokesResult<string>.Failure(res.Detail ?? "Spokes Pass required for Social Login.", "LICENSE_EXPIRED");
            }

            return SpokesResult<string>.Failure(res.Detail ?? "Unable to start social sign-in via Spokes Relay.", res.Code ?? "RELAY_ERROR");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SocialAuth] Failed calling relay start endpoint for provider {Provider}.", provider);
            return SpokesResult<string>.Failure("Could not reach Spokes Relay. Please try again.", "RELAY_UNREACHABLE");
        }
    }

    public async Task<SpokesResult<SocialAuthIdentityResult>> ExchangeRelayCodeAsync(
        string exchangeCode,
        string codeVerifier,
        string callbackUrl,
        string provider,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callbackUrl) || string.IsNullOrWhiteSpace(provider))
        {
            return SpokesResult<SocialAuthIdentityResult>.Failure("Missing callback URL or provider for relay exchange.", "INVALID_EXCHANGE_REQUEST");
        }

        var profile = _coreContext.CompanyProfile.Get();
        var serverConfig = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
        var fingerprint = RelayTrialTicketService.ComputeFingerprint(serverConfig.ServerMasterRsaPublicKey)
            ?? serverConfig.DatabaseCreationId;
        var trialTicket = RelayTrialTicketService.GetTicketForCurrentKey(serverConfig);

        var exchangeUrl = _relayClient.ResolveSocialAuthExchangeUrl();
        var requestBody = new
        {
            ServerId = serverConfig.DatabaseCreationId,
            ServerFingerprint = fingerprint,
            LicensePayload = string.IsNullOrWhiteSpace(profile.LicensePayload) ? null : profile.LicensePayload,
            TrialTicket = trialTicket,
            ExchangeCode = exchangeCode,
            CodeVerifier = codeVerifier,
            CallbackUrl = callbackUrl.Trim(),
            Provider = provider.Trim().ToLowerInvariant()
        };

        try
        {
            using var res = await _relayClient.PostJsonAsync(exchangeUrl, requestBody, cancellationToken, timeout: TimeSpan.FromSeconds(10));
            if (res.IsSuccessStatusCode && res.Json != null)
            {
                var root = res.Json.RootElement;
                var returnedProvider = root.TryGetProperty("provider", out var p) ? p.GetString() ?? string.Empty : string.Empty;
                var providerSub = root.TryGetProperty("providerSub", out var s) ? s.GetString() ?? string.Empty : string.Empty;
                var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var email = root.TryGetProperty("email", out var e) ? e.GetString() ?? string.Empty : string.Empty;
                var verified = root.TryGetProperty("emailVerified", out var ev) && ev.ValueKind == JsonValueKind.True;

                if (string.IsNullOrWhiteSpace(returnedProvider) || string.IsNullOrWhiteSpace(providerSub))
                {
                    return SpokesResult<SocialAuthIdentityResult>.Failure("Relay returned an incomplete identity response.", "INVALID_RESPONSE");
                }

                return SpokesResult<SocialAuthIdentityResult>.Success(
                    new SocialAuthIdentityResult(returnedProvider.Trim().ToLowerInvariant(), providerSub.Trim(), name, email, verified));
            }

            if (SpokesRelayClient.IsLicenseProblemCode(res.Code))
            {
                return SpokesResult<SocialAuthIdentityResult>.Failure(res.Detail ?? "Spokes Pass required for Social Login.", "LICENSE_EXPIRED");
            }

            return SpokesResult<SocialAuthIdentityResult>.Failure(res.Detail ?? "Failed to complete social sign-in.", res.Code ?? "EXCHANGE_FAILED");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SocialAuth] Backchannel relay exchange failed.");
            return SpokesResult<SocialAuthIdentityResult>.Failure("Could not reach Spokes Relay to finish sign-in.", "RELAY_UNREACHABLE");
        }
    }

    public bool HasValidLocalTurnstilePass(HttpContext? httpContext)
    {
        if (httpContext == null) return false;

        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.IsLocalTurnstileActive) return false;

        var passToken = SocialUnlockCookieHelper.ReadLocalTurnstilePassCookie(httpContext);
        return _challengeService.HasValidLocalTurnstilePass(passToken, socialConfig.LocalTurnstileSiteKey);
    }

    public void IssueLocalTurnstilePass(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.IsLocalTurnstileActive) return;

        var passToken = _challengeService.CreateLocalTurnstilePass(socialConfig.LocalTurnstileSiteKey);
        SocialUnlockCookieHelper.SetLocalTurnstilePassCookie(httpContext, passToken);
    }

    public async Task<bool> VerifyLocalTurnstileOrConsumePassAsync(
        HttpContext? httpContext,
        string? token,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.IsLocalTurnstileActive)
        {
            return true;
        }

        if (httpContext != null)
        {
            var passToken = SocialUnlockCookieHelper.ReadLocalTurnstilePassCookie(httpContext);
            if (!string.IsNullOrWhiteSpace(passToken))
            {
                SocialUnlockCookieHelper.ClearLocalTurnstilePassCookie(httpContext);
                if (_challengeService.TryConsumeLocalTurnstilePass(passToken, socialConfig.LocalTurnstileSiteKey))
                {
                    return true;
                }
            }
        }

        return await VerifyLocalTurnstileIfConfiguredAsync(token, remoteIp, cancellationToken);
    }

    public async Task<bool> VerifyLocalTurnstileIfConfiguredAsync(string? token, string? remoteIp, CancellationToken cancellationToken = default)
    {
        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.IsLocalTurnstileActive)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (!_encryptionService.TryDecrypt(socialConfig.EncryptedLocalTurnstileSecretKey, out var secretKey) ||
            string.IsNullOrWhiteSpace(secretKey))
        {
            _logger.LogWarning("[SocialAuth] Local Turnstile secret key could not be decrypted.");
            return false;
        }

        try
        {
            var client = _httpClientFactory.CreateClient(SpokesRelayClient.HttpClientName);
            var form = new Dictionary<string, string>
            {
                ["secret"] = secretKey.Trim(),
                ["response"] = token.Trim()
            };
            if (!string.IsNullOrWhiteSpace(remoteIp))
            {
                form["remoteip"] = remoteIp.Trim();
            }

            using var response = await client.PostAsync(TurnstileVerifyUrl, new FormUrlEncodedContent(form), cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            return doc.RootElement.TryGetProperty("success", out var successProp) &&
                   successProp.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SocialAuth] Local Turnstile verification failed.");
            return false;
        }
    }

    // --- Admin Settings Helpers ---

    public IReadOnlyList<ServerAccessCode> GetServerAccessCodes()
    {
        var social = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        return social.GetEffectiveServerAccessCodes();
    }

    public SpokesResult<ServerAccessCode> AddServerAccessCode(string? label, string? rawCode)
    {
        var trimmedCode = rawCode?.Trim() ?? string.Empty;
        var normalized = SiloJoinService.NormalizeAccessCode(trimmedCode);
        if (normalized.Length < 4 || normalized.Length > 64)
        {
            return SpokesResult<ServerAccessCode>.Failure(
                "Access code must be between 4 and 64 alphanumeric characters.",
                "INVALID_INPUT");
        }

        var hash = SiloJoinService.ComputeAccessCodeHash(trimmedCode);
        var profile = _coreContext.CompanyProfile.Get().DeepClone();
        var social = profile.Auth.SocialAuth;
        social.MigrateLegacyServerAccessCodeIfNeeded();

        if (social.ServerAccessCodes.Any(c =>
                c != null && string.Equals(c.CodeHash.Trim(), hash, StringComparison.OrdinalIgnoreCase)))
        {
            return SpokesResult<ServerAccessCode>.Failure(
                "An active server access code already uses that code.",
                "DUPLICATE_CODE");
        }

        var existingInvite = _coreContext.SiloInviteLinks?.GetByAccessCodeHash(hash);
        if (existingInvite != null && existingInvite.IsUsableAt(DateTime.UtcNow))
        {
            return SpokesResult<ServerAccessCode>.Failure(
                "An active invite link already uses that access code.",
                "DUPLICATE_CODE");
        }

        var displayCode = trimmedCode.ToUpperInvariant();
        var created = new ServerAccessCode
        {
            Id = Guid.NewGuid().ToString("N"),
            Label = (label ?? string.Empty).Trim(),
            CodeHash = hash,
            EncryptedCode = _encryptionService.Encrypt(displayCode),
            CreatedAtUtc = DateTime.UtcNow
        };

        social.ServerAccessCodes.Add(created);
        _coreContext.CompanyProfile.Save(profile);
        return SpokesResult<ServerAccessCode>.Success(created);
    }

    public SpokesResult DeleteServerAccessCode(string? codeId)
    {
        if (string.IsNullOrWhiteSpace(codeId))
        {
            return SpokesResult.Failure("Access code not found.", "NOT_FOUND");
        }

        var targetId = codeId.Trim();
        var profile = _coreContext.CompanyProfile.Get().DeepClone();
        var social = profile.Auth.SocialAuth;

        if (string.Equals(targetId, ServerAccessCode.LegacyId, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(social.ServerAccessCodeHash))
            {
                return SpokesResult.Failure("Access code not found.", "NOT_FOUND");
            }

            social.ServerAccessCodeHash = string.Empty;
            social.EncryptedServerAccessCode = string.Empty;
            _coreContext.CompanyProfile.Save(profile);
            return SpokesResult.Success();
        }

        social.MigrateLegacyServerAccessCodeIfNeeded();
        var removed = social.ServerAccessCodes.RemoveAll(c =>
            c != null && string.Equals(c.Id, targetId, StringComparison.Ordinal));
        if (removed == 0)
        {
            return SpokesResult.Failure("Access code not found.", "NOT_FOUND");
        }

        _coreContext.CompanyProfile.Save(profile);
        return SpokesResult.Success();
    }

    public string? TryDecryptServerAccessCode(ServerAccessCode? code)
    {
        if (code == null || string.IsNullOrWhiteSpace(code.EncryptedCode)) return null;
        return _encryptionService.TryDecrypt(code.EncryptedCode, out var plain) ? plain : null;
    }

    public void SetLocalTurnstileSecret(SocialAuthConfig config, string? rawSecret)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(rawSecret))
        {
            config.EncryptedLocalTurnstileSecretKey = string.Empty;
            return;
        }

        config.EncryptedLocalTurnstileSecretKey = _encryptionService.Encrypt(rawSecret.Trim());
    }

    public void ClearLocalTurnstileCredentials(SocialAuthConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.LocalTurnstileSiteKey = string.Empty;
        config.EncryptedLocalTurnstileSecretKey = string.Empty;
        config.LocalTurnstileEnabled = false;
    }
}
