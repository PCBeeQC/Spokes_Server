using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;

namespace Spokes_Server.Controllers;

[ApiController]
[Route("spokesapi/auth")]
public class MobileAuthController : SpokesControllerBase
{
    public const string AllowedMobileRedirectUri = "spokes://auth-callback";

    private readonly CoreContext _coreContext;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SessionService _sessionService;
    private readonly UserService _userService;
    private readonly ILogger<MobileAuthController>? _logger;
    private readonly IConfigurationManager<OpenIdConnectConfiguration>? _configurationManager;
    private readonly IOpenIdConfigurationProvider? _openIdConfigurationProvider;
    private readonly MobileOAuthChallengeService? _challengeService;
    private readonly SocialAuthService? _socialAuthService;
    private readonly ISiloJoinService? _siloJoinService;

    [ActivatorUtilitiesConstructor]
    public MobileAuthController(
        CoreContext coreContext,
        IHttpClientFactory httpClientFactory,
        SessionService sessionService,
        UserService userService,
        ILogger<MobileAuthController>? logger = null,
        IOptionsMonitor<OpenIdConnectOptions>? oidcOptionsMonitor = null,
        IConfigurationManager<OpenIdConnectConfiguration>? configurationManager = null,
        IOpenIdConfigurationProvider? openIdConfigurationProvider = null,
        MobileOAuthChallengeService? challengeService = null,
        SocialAuthService? socialAuthService = null,
        ISiloJoinService? siloJoinService = null)
    {
        _coreContext = coreContext ?? throw new ArgumentNullException(nameof(coreContext));
        _httpClientFactory = httpClientFactory;
        _sessionService = sessionService;
        _userService = userService ?? throw new ArgumentNullException(nameof(userService));
        _logger = logger;
        _configurationManager = configurationManager;
        _openIdConfigurationProvider = openIdConfigurationProvider
            ?? (configurationManager != null || oidcOptionsMonitor != null
                ? new OpenIdConfigurationProvider(httpClientFactory, oidcOptionsMonitor, configurationManager)
                : OpenIdConfigurationProvider.Shared);
        _challengeService = challengeService;
        _socialAuthService = socialAuthService;
        _siloJoinService = siloJoinService;
    }

    private IConfigurationManager<OpenIdConnectConfiguration> GetConfigurationManager(string authority)
    {
        if (_configurationManager != null)
        {
            return _configurationManager;
        }

        var provider = _openIdConfigurationProvider ?? OpenIdConfigurationProvider.Shared;
        return provider.GetConfigurationManager(authority, _httpClientFactory);
    }

    [HttpGet("mobile/config")]
    [AllowAnonymous]
    public async Task<IActionResult> GetConfig()
    {
        var sysConfig = _coreContext.SystemConfigs.Get();
        var authority = sysConfig.Authority?.TrimEnd('/');

        // Discover the authorization endpoint via OIDC Discovery.
        // This works with any standards-compliant provider (Authentik, Casdoor, Keycloak, etc.)
        string authorizationEndpoint;
        try
        {
            using var http = _httpClientFactory.CreateClient();
            var discoRes = await http.GetStringAsync($"{authority}/.well-known/openid-configuration");
            var discoDoc = JsonDocument.Parse(discoRes);
            authorizationEndpoint = discoDoc.RootElement
                .GetProperty("authorization_endpoint").GetString()
                ?? $"{authority}/login/oauth/authorize";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to discover OIDC authorization endpoint from authority {Authority}. Falling back to default: {Fallback}", authority, $"{authority}/login/oauth/authorize");
            authorizationEndpoint = $"{authority}/login/oauth/authorize";
        }

        return Ok(new MobileDiscoveryResponse(
            authorizationEndpoint,
            sysConfig.ClientId,
            "openid profile email"));
    }

    public class MobileChallengeRequest
    {
        public string? DeviceId { get; set; }
        public string? TurnstileToken { get; set; }
    }

    public record MobileChallengeResponse(
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("nonce")] string Nonce);

    [HttpPost("mobile/challenge")]
    [AllowAnonymous]
    public async Task<IActionResult> CreateChallenge([FromBody] MobileChallengeRequest? req, CancellationToken cancellationToken = default)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.DeviceId) || req.DeviceId.Trim().Length > MobileOAuthChallengeService.MaxDeviceIdLength)
        {
            return BadRequestError("DeviceId is required to initiate mobile authentication.");
        }

        if (_coreContext.CompanyProfile.Get().Auth.SocialAuth.IsLocalTurnstileActive)
        {
            var socialAuth = _socialAuthService ?? HttpContext?.RequestServices?.GetService<SocialAuthService>();
            var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
            if (socialAuth == null ||
                !await socialAuth.VerifyLocalTurnstileOrConsumePassAsync(HttpContext, req.TurnstileToken, clientIp, cancellationToken))
            {
                return BadRequestError("Security verification failed.", "TURNSTILE_FAILED");
            }
        }

        var challengeSvc = _challengeService ?? HttpContext?.RequestServices?.GetService<MobileOAuthChallengeService>();
        if (challengeSvc == null)
        {
            return StatusCodeError(500, "Mobile OAuth challenge service is not available.");
        }

        var challenge = challengeSvc.CreateChallenge(req.DeviceId);
        return Ok(new MobileChallengeResponse(challenge.State, challenge.Nonce));
    }

    public static bool IsValidPkceCodeVerifier(string? verifier)
    {
        if (string.IsNullOrEmpty(verifier) || verifier.Length < 43 || verifier.Length > 128)
        {
            return false;
        }

        foreach (char c in verifier)
        {
            bool isUnreserved = (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '-' || c == '.' || c == '_' || c == '~';
            if (!isUnreserved)
            {
                return false;
            }
        }

        return true;
    }

    public class MobileExchangeRequest
    {
        public string Code { get; set; } = string.Empty;
        public string CodeVerifier { get; set; } = string.Empty;
        public string RedirectUri { get; set; } = string.Empty;
        public string? DeviceId { get; set; }
        public string State { get; set; } = string.Empty;
        public string? InviteToken { get; set; }
    }

    [HttpPost("mobile/exchange")]
    [AllowAnonymous]
    public async Task<IActionResult> Exchange([FromBody] MobileExchangeRequest req)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.DeviceId))
        {
            return BadRequestError("DeviceId is required for mobile token exchange.");
        }

        if (req.DeviceId.Trim().Length > MobileOAuthChallengeService.MaxDeviceIdLength)
        {
            return BadRequestError("DeviceId exceeds maximum length.");
        }

        var sysConfig = _coreContext.SystemConfigs.Get();
        var authority = sysConfig.Authority?.TrimEnd('/');
        if (string.IsNullOrEmpty(authority)) return BadRequestError("Authority not configured");

        if (string.IsNullOrWhiteSpace(req.Code))
        {
            return BadRequestError("Authorization code is required.");
        }

        if (!string.Equals(req.RedirectUri, AllowedMobileRedirectUri, StringComparison.Ordinal))
        {
            return BadRequestError("Invalid mobile redirect URI.");
        }

        if (!IsValidPkceCodeVerifier(req.CodeVerifier))
        {
            return BadRequestError("Invalid PKCE code verifier.");
        }

        var challengeSvc = _challengeService ?? HttpContext?.RequestServices?.GetService<MobileOAuthChallengeService>();
        if (challengeSvc == null || !challengeSvc.TryConsumeChallenge(req.State, req.DeviceId, out var expectedNonce))
        {
            return BadRequestError("Invalid, expired, or already-used OAuth state challenge.");
        }

        // 1. Exchange the code at the IDP's Token Endpoint
        var tokenEndpoint = $"{authority}/api/login/oauth/access_token";
        if (sysConfig.ProviderType != IdpType.BuiltInCasdoor)
        {
            try
            {
                using var discoveryClient = _httpClientFactory.CreateClient();
                var discoRes = await discoveryClient.GetStringAsync($"{authority}/.well-known/openid-configuration");
                var discoDoc = JsonNode.Parse(discoRes);
                tokenEndpoint = discoDoc?["token_endpoint"]?.ToString() ?? tokenEndpoint;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to discover OIDC token endpoint from authority {Authority}. Falling back to default: {Fallback}", authority, tokenEndpoint);
            }
        }

        using var http = _httpClientFactory.CreateClient();
        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("client_id", sysConfig.ClientId ?? ""),
            new KeyValuePair<string, string>("client_secret", sysConfig.ClientSecret ?? ""),
            new KeyValuePair<string, string>("code", req.Code),
            new KeyValuePair<string, string>("redirect_uri", AllowedMobileRedirectUri),
            new KeyValuePair<string, string>("code_verifier", req.CodeVerifier)
        });

        var tokenRes = await http.PostAsync(tokenEndpoint, content);
        if (!tokenRes.IsSuccessStatusCode)
        {
            var err = await tokenRes.Content.ReadAsStringAsync();
            return BadRequestError($"Failed to exchange code: {err}");
        }

        var tokenJson = await tokenRes.Content.ReadAsStringAsync();
        var tokenData = JsonNode.Parse(tokenJson);
        var idToken = tokenData?["id_token"]?.ToString();

        if (string.IsNullOrEmpty(idToken))
        {
            return BadRequestError("IDP did not return an id_token");
        }

        // 2. Parse and Cryptographically Validate the ID Token
        var handler = new JwtSecurityTokenHandler();
        if (!handler.CanReadToken(idToken)) return BadRequestError("Invalid id_token format");

        System.Security.Claims.ClaimsPrincipal principal;
        try
        {
            var configManager = GetConfigurationManager(authority);
            var openIdConfig = await configManager.GetConfigurationAsync(HttpContext?.RequestAborted ?? CancellationToken.None);

            var validIssuers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            static void AddIssuerVariants(HashSet<string> set, string? rawIssuer)
            {
                if (string.IsNullOrWhiteSpace(rawIssuer)) return;
                var trimmed = rawIssuer.Trim().TrimEnd('/');
                if (!string.IsNullOrEmpty(trimmed))
                {
                    set.Add(trimmed);
                    set.Add(trimmed + "/");
                }
            }

            AddIssuerVariants(validIssuers, openIdConfig.Issuer);
            AddIssuerVariants(validIssuers, authority);
            AddIssuerVariants(validIssuers, sysConfig.ServerPublicUrl);
            if (sysConfig.ProviderType == IdpType.BuiltInCasdoor)
            {
                AddIssuerVariants(validIssuers, "http://127.0.0.1:8000");
                AddIssuerVariants(validIssuers, "http://localhost:8000");
            }

            var validationParams = new TokenValidationParameters
            {
                ValidateIssuer = validIssuers.Count > 0,
                ValidIssuers = validIssuers,
                ValidateAudience = true,
                ValidAudience = sysConfig.ClientId,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = openIdConfig.SigningKeys,
                ValidateLifetime = true,
                // Accept expired X.509 certificates as long as the cryptographic signature matches one of the IdP's configured public keys
                IssuerSigningKeyValidator = (issuerSigningKey, securityToken, validationParameters) =>
                {
                    if (issuerSigningKey == null || openIdConfig.SigningKeys == null || openIdConfig.SigningKeys.Count == 0)
                        return false;

                    foreach (var trustedKey in openIdConfig.SigningKeys)
                    {
                        if (ReferenceEquals(issuerSigningKey, trustedKey))
                            return true;

                        if (issuerSigningKey is RsaSecurityKey rsaCandidate &&
                            trustedKey is RsaSecurityKey rsaTrusted)
                        {
                            var p1 = rsaCandidate.Rsa != null ? rsaCandidate.Rsa.ExportParameters(false) : rsaCandidate.Parameters;
                            var p2 = rsaTrusted.Rsa != null ? rsaTrusted.Rsa.ExportParameters(false) : rsaTrusted.Parameters;
                            if (p1.Modulus != null && p2.Modulus != null &&
                                p1.Exponent != null && p2.Exponent != null &&
                                p1.Modulus.AsSpan().SequenceEqual(p2.Modulus) &&
                                p1.Exponent.AsSpan().SequenceEqual(p2.Exponent))
                            {
                                return true;
                            }
                        }
                        else if (issuerSigningKey is X509SecurityKey x509Candidate &&
                                 trustedKey is X509SecurityKey x509Trusted)
                        {
                            if (string.Equals(x509Candidate.Certificate.Thumbprint, x509Trusted.Certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
                            {
                                return true;
                            }
                        }
                        else if (!string.IsNullOrEmpty(issuerSigningKey.KeyId) &&
                                 string.Equals(issuerSigningKey.KeyId, trustedKey.KeyId, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    return false;
                }
            };

            principal = handler.ValidateToken(idToken, validationParams, out _);
        }
        catch (Exception ex)
        {
            return BadRequestError($"Token validation failed: {ex.Message}");
        }

        var tokenNonce = principal.FindFirst("nonce")?.Value;
        if (string.IsNullOrEmpty(tokenNonce))
        {
            return BadRequestError("id_token missing required nonce claim.");
        }

        var tokenNonceHash = SHA256.HashData(Encoding.UTF8.GetBytes(tokenNonce));
        var expectedNonceHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedNonce));
        if (!CryptographicOperations.FixedTimeEquals(tokenNonceHash, expectedNonceHash))
        {
            return BadRequestError("id_token nonce mismatch.");
        }

        var sub = principal.FindFirst("sub")?.Value 
                  ?? principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var name = principal.FindFirst("name")?.Value ?? "Unknown User";
        var email = principal.FindFirst("email")?.Value 
                    ?? principal.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value 
                    ?? "";

        if (string.IsNullOrEmpty(sub)) return BadRequestError("id_token missing sub claim");

        var joinService = _siloJoinService ?? HttpContext?.RequestServices?.GetService<ISiloJoinService>();
        var rawInviteToken = string.IsNullOrWhiteSpace(req.InviteToken) ? null : req.InviteToken.Trim();
        bool hasApprovalInvite = false;
        if (!string.IsNullOrWhiteSpace(rawInviteToken) && joinService != null)
        {
            var inviteValidation = joinService.ValidateInviteToken(rawInviteToken);
            hasApprovalInvite = inviteValidation.IsSuccess && inviteValidation.Value.Link.RequireApproval;
        }

        // 3. Look up or auto-create the OpenIdAccount & Employee (strict sub -> LinkedEmployeeId binding)
        var (openIdAccount, existingUser, _) = _userService.ProvisionOrSyncOidcUser(
            sub, name, email, allowAutoCreate: !hasApprovalInvite);

        if (existingUser == null)
        {
            if (joinService != null)
            {
                await joinService.SubmitForOpenIdAccountAsync(rawInviteToken, openIdAccount, "oidc", HttpContext?.RequestAborted ?? CancellationToken.None);
            }
            return UnauthorizedError("Account is inactive, banned, or pending approval.");
        }

        if (!existingUser.IsActive || existingUser.IsBanned)
        {
            return UnauthorizedError("Account is inactive, banned, or pending approval.");
        }

        if (!string.IsNullOrWhiteSpace(rawInviteToken) && joinService != null)
        {
            await joinService.RedeemForEmployeeAsync(rawInviteToken, existingUser.Id, HttpContext?.RequestAborted ?? CancellationToken.None);
        }

        // 4. Issue a DeviceSession (Refresh Token) natively
        var (session, rawToken) = _sessionService.CreateSession(HttpContext!, existingUser.Id, req.DeviceId, issueCookie: false, idToken: idToken);
        if (session != null)
        {
            session.IsCapacitor = true;
            session.DeviceType = DeviceType.Mobile;
            _coreContext.DeviceSessions.Save(session);
        }

        if (string.IsNullOrEmpty(rawToken))
        {
            return StatusCodeError(500, "Failed to issue session token.");
        }

        return Ok(new MobileExchangeResponse(rawToken));
    }

    [HttpGet("force-logout")]
    [AllowAnonymous]
    public async Task<IActionResult> ForceLogout([FromQuery] string? client = null)
    {
        var session = _sessionService.GetActiveSession(HttpContext, allowRevoked: true);
        if (session == null || session.RevokedAt == null)
        {
            // If not revoked, this might be a CSRF attempt, just bounce them to home.
            return Redirect("/");
        }

        var isMobile = client == "mobile" ? true : (bool?)null;
        var handoff = await _sessionService.InitiateLogoutAsync(
            HttpContext,
            session: session,
            revokeActiveSession: false,
            isMobileExplicit: isMobile,
            redirectUri: "/sso/login");

        return ProcessLogoutHandoff(handoff);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> RefreshSession([FromBody] MobileRefreshRequest body)
    {
        if (body == null || string.IsNullOrWhiteSpace(body.RefreshToken) || string.IsNullOrWhiteSpace(body.DeviceId))
            return BadRequestError("RefreshToken and DeviceId are required.");

        var result = _sessionService.ValidateToken(body.RefreshToken, body.DeviceId);
        if (result == null)
            return UnauthorizedError("Invalid refresh token or device.");

        await _sessionService.SignInAndExtendAsync(HttpContext, result.Value.Session, result.Value.Employee, body.DeviceId);
        _logger?.LogDebug("[AUTH-REFRESH] Session refresh successful for: {FullName} (device: {DeviceId})", result.Value.Employee.FullName, result.Value.Session.DeviceId);

        var userScope = FileTokenService.ComputeUserMediaScope(result.Value.Employee.Id);
        var hasVaultKey = result.Value.Session.HasVaultCookie;
        return Ok(new MobileSessionRefreshResponse(90 * 86400, userScope, hasVaultKey));
    }

    [HttpGet("current-session")]
    [AllowAnonymous]
    public IActionResult CurrentSession([FromQuery] string? strict = null)
    {
        var isStrict = strict == "1" || Request.Query["strict"] == "1";
        if (isStrict)
        {
            if (User.Identity?.IsAuthenticated == true)
            {
                var sId = User.FindFirst("SessionId")?.Value ?? "active";
                return Ok(new MobileSessionStatusResponse(true, sId));
            }
            return NotFoundError("No active session found.", "SESSION_NOT_FOUND");
        }

        var session = _sessionService.GetActiveSession(HttpContext);
        if (session != null)
        {
            return Ok(new MobileSessionStatusResponse(true, session.Id));
        }
        return NotFoundError("No active session found.", "SESSION_NOT_FOUND");
    }
}

public record MobileDiscoveryResponse(
    [property: JsonPropertyName("authorizationEndpoint")] string AuthorizationEndpoint,
    [property: JsonPropertyName("clientId")] string ClientId,
    [property: JsonPropertyName("scope")] string Scope);

public record MobileExchangeResponse(
    [property: JsonPropertyName("refreshToken")] string RefreshToken);

public record MobileSessionRefreshResponse(
    [property: JsonPropertyName("expiresInSeconds")] int ExpiresInSeconds,
    [property: JsonPropertyName("userScope")] string? UserScope = null,
    [property: JsonPropertyName("hasVaultKey")] bool HasVaultKey = false);

public record MobileSessionStatusResponse(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("sessionId")] string? SessionId);
