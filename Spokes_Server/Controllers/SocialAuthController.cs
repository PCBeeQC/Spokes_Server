using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;

namespace Spokes_Server.Controllers;

/// <summary>
/// Handles access-code unlocking and Spokes Pass Relayed Social Identity Provider authentication
/// (Web, Desktop, and Mobile) with backchannel PKCE-bound exchange and zero-access waiting room routing.
/// </summary>
public class SocialAuthController : SpokesControllerBase
{
    private const int UnlockCodeMaxAttemptsPer5Min = 12;
    private const int RelayStartMaxAttemptsPerMin = 30;

    private readonly CoreContext _coreContext;
    private readonly HrContext _hrContext;
    private readonly SocialAuthService _socialAuthService;
    private readonly SocialAuthChallengeService _challengeService;
    private readonly ISiloJoinService _siloJoinService;
    private readonly UserService _userService;
    private readonly SessionService _sessionService;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly ILogger<SocialAuthController> _logger;
    private readonly IConfiguration? _configuration;

    public SocialAuthController(
        CoreContext coreContext,
        HrContext hrContext,
        SocialAuthService socialAuthService,
        SocialAuthChallengeService challengeService,
        ISiloJoinService siloJoinService,
        UserService userService,
        SessionService sessionService,
        IDataProtectionProvider dataProtection,
        ILogger<SocialAuthController> logger,
        IConfiguration? configuration = null)
    {
        _coreContext = coreContext ?? throw new ArgumentNullException(nameof(coreContext));
        _hrContext = hrContext ?? throw new ArgumentNullException(nameof(hrContext));
        _socialAuthService = socialAuthService ?? throw new ArgumentNullException(nameof(socialAuthService));
        _challengeService = challengeService ?? throw new ArgumentNullException(nameof(challengeService));
        _siloJoinService = siloJoinService ?? throw new ArgumentNullException(nameof(siloJoinService));
        _userService = userService ?? throw new ArgumentNullException(nameof(userService));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _dataProtection = dataProtection ?? throw new ArgumentNullException(nameof(dataProtection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configuration = configuration;
    }

    private bool IsDemoMode => _configuration?.GetValue<bool>("Spokes_DemoMode") == true;

    [AllowAnonymous]
    [HttpPost("/sso/unlock-code")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> UnlockWithCodeAsync(
        [FromForm] string? code,
        [FromForm] string? returnUrl,
        [FromForm(Name = "cf-turnstile-response")] string? turnstileToken,
        CancellationToken cancellationToken)
    {
        var safeReturn = RedirectHelper.GetSafeRedirectUrl(returnUrl, HttpContext, "/");
        var configuredPublicUrl = _coreContext.SystemConfigs.Get()?.ServerPublicUrl;
        if (!ServerUrlResolver.IsSameOriginRequest(HttpContext, configuredPublicUrl))
        {
            return Redirect(BuildLoginErrorRedirect("csrf_rejected", safeReturn));
        }

        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.IsAccessCodeGateActive)
        {
            return Redirect(BuildLoginErrorRedirect("code_not_allowed", safeReturn));
        }

        var clientIp = ResolveClientIp();
        if (!_challengeService.TryAcquireRateLimit($"unlock_code:{clientIp}", UnlockCodeMaxAttemptsPer5Min, TimeSpan.FromMinutes(5)))
        {
            return Redirect(BuildLoginErrorRedirect("rate_limited", safeReturn));
        }

        if (!await _socialAuthService.VerifyLocalTurnstileIfConfiguredAsync(turnstileToken, clientIp, cancellationToken))
        {
            return Redirect(BuildLoginErrorRedirect("turnstile_failed", safeReturn));
        }

        var validation = _siloJoinService.ValidateAccessCode(code);
        if (!validation.IsSuccess || validation.Value == null)
        {
            return Redirect(BuildLoginErrorRedirect("invalid_code", safeReturn));
        }

        var outcome = validation.Value;
        if (outcome.IsServerWideCode)
        {
            SocialUnlockCookieHelper.SetUnlockGrant(HttpContext, _dataProtection, "server_code", serverCodeId: outcome.ServerCodeId);
        }
        else if (!string.IsNullOrWhiteSpace(outcome.RawInviteToken))
        {
            SocialUnlockCookieHelper.SetUnlockGrant(HttpContext, _dataProtection, "invite_code", outcome.RawInviteToken);
            SiloInviteCookieHelper.SetPendingInviteCookie(HttpContext, _dataProtection, outcome.RawInviteToken);
        }

        _socialAuthService.IssueLocalTurnstilePass(HttpContext);

        var target = BuildLoginUrl(safeReturn, unlocked: true);
        return Redirect(target);
    }

    [AllowAnonymous]
    [HttpPost("/sso/relay/start/{provider}")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> StartRelayAuthAsync(
        string provider,
        [FromForm] string? returnUrl,
        [FromForm] string? deviceId,
        [FromForm] string? returningMember,
        [FromForm] string? mode,
        [FromForm] string? mobileState,
        [FromForm(Name = "cf-turnstile-response")] string? turnstileToken,
        CancellationToken cancellationToken,
        [FromForm] string? inviteToken = null,
        [FromForm] int? callbackPort = null)
    {
        var clientMode = ResolveClientMode(mode);
        var isNativeApi = clientMode != SocialAuthClientMode.Web;
        var safeReturn = RedirectHelper.GetSafeRedirectUrl(returnUrl, HttpContext, "/");
        var configuredPublicUrl = _coreContext.SystemConfigs.Get()?.ServerPublicUrl;

        if (!ServerUrlResolver.IsSameOriginRequest(HttpContext, configuredPublicUrl))
        {
            return isNativeApi
                ? ForbiddenError("Cross-origin authentication requests are not permitted.", "CSRF_DETECTED")
                : Redirect(BuildLoginErrorRedirect("csrf_rejected", safeReturn));
        }

        var clientIp = ResolveClientIp();
        if (!_challengeService.TryAcquireRateLimit($"relay_start:{clientIp}", RelayStartMaxAttemptsPerMin, TimeSpan.FromMinutes(1)))
        {
            return isNativeApi
                ? StatusCodeError(429, "Too many sign-in attempts. Please wait a moment.", "RATE_LIMITED")
                : Redirect(BuildLoginErrorRedirect("rate_limited", safeReturn));
        }

        if (!await _socialAuthService.VerifyLocalTurnstileOrConsumePassAsync(HttpContext, turnstileToken, clientIp, cancellationToken))
        {
            return isNativeApi
                ? BadRequestError("Security verification failed.", "TURNSTILE_FAILED")
                : Redirect(BuildLoginErrorRedirect("turnstile_failed", safeReturn));
        }

        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.Enabled || !SocialAuthProviders.IsSupported(provider) || !socialConfig.IsProviderEnabled(provider))
        {
            return isNativeApi
                ? BadRequestError("This sign-in provider is not enabled.", "PROVIDER_DISABLED")
                : Redirect(BuildLoginErrorRedirect("provider_unavailable", safeReturn));
        }

        var isReturningFlow = string.Equals(returningMember, "1", StringComparison.Ordinal) ||
                              string.Equals(returningMember, "true", StringComparison.OrdinalIgnoreCase);

        var (gateSatisfied, activeInviteToken) = EvaluateGateState(socialConfig, inviteToken);
        if (!gateSatisfied)
        {
            if (!isReturningFlow || !socialConfig.AllowReturningMembersBypassGate)
            {
                return isNativeApi
                    ? ForbiddenError("An invite link or access code is required to sign in.", "GATE_REQUIRED")
                    : Redirect(BuildLoginErrorRedirect("invite_required", safeReturn));
            }
        }

        return await StartRelayChallengeCoreAsync(
            provider: provider,
            safeReturn: safeReturn,
            configuredPublicUrl: configuredPublicUrl,
            deviceId: deviceId,
            clientMode: clientMode,
            desktopCallbackPort: callbackPort,
            mobileState: mobileState,
            inviteToken: activeInviteToken,
            gateSatisfied: gateSatisfied,
            isReturningMemberFlow: isReturningFlow,
            linkTargetEmployeeId: null,
            initiatingSessionId: null,
            missingDeviceIdMessage: clientMode == SocialAuthClientMode.Desktop
                ? "DeviceId is required for desktop social sign-in."
                : "DeviceId is required for mobile social sign-in.",
            unconfiguredUrlLogContext: "relay start",
            unconfiguredUrlMobileMessage: "Server Public URL must be configured by an administrator before using social sign-in.",
            buildErrorRedirect: errCode => BuildLoginErrorRedirect(errCode, safeReturn),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Starts an authenticated self-service social account linking flow for the currently signed-in member.
    /// Bypasses invite/code gates because the caller is already an approved active member.
    /// </summary>
    [Authorize]
    [HttpPost("/sso/relay/link/start/{provider}")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> StartSelfLinkAsync(
        string provider,
        [FromForm] string? returnUrl,
        [FromForm] string? deviceId,
        [FromForm] string? mode,
        [FromForm] string? mobileState,
        CancellationToken cancellationToken,
        [FromForm] int? callbackPort = null)
    {
        var clientMode = ResolveClientMode(mode);
        var isNativeApi = clientMode != SocialAuthClientMode.Web;
        var safeReturn = RedirectHelper.GetSafeRedirectUrl(returnUrl, HttpContext, "/chat");
        var configuredPublicUrl = _coreContext.SystemConfigs.Get()?.ServerPublicUrl;

        if (!ServerUrlResolver.IsSameOriginRequest(HttpContext, configuredPublicUrl))
        {
            return isNativeApi
                ? ForbiddenError("Cross-origin account-linking requests are not permitted.", "CSRF_DETECTED")
                : Redirect(BuildLinkOutcomeRedirect(safeReturn, success: false, provider, "csrf_rejected"));
        }

        if (IsDemoMode)
        {
            return isNativeApi
                ? ForbiddenError("Account linking is disabled in Demo Mode.", "DEMO_MODE")
                : Redirect(BuildLinkOutcomeRedirect(safeReturn, success: false, provider, "demo_mode"));
        }

        var employee = _userService.GetEmployee(User);
        var sessionId = User.FindFirst("SessionId")?.Value;
        if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false, IsSystem: false } ||
            string.IsNullOrWhiteSpace(sessionId))
        {
            return isNativeApi
                ? ForbiddenError("Your account is not eligible to link external sign-in providers.", "ACCESS_DENIED")
                : Redirect(BuildLinkOutcomeRedirect(safeReturn, success: false, provider, "access_denied"));
        }

        var socialConfig = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialConfig.Enabled || !socialConfig.AllowUserSelfLinking)
        {
            return isNativeApi
                ? ForbiddenError("Self-service social account linking is disabled by your server administrator.", "SELF_LINK_DISABLED")
                : Redirect(BuildLinkOutcomeRedirect(safeReturn, success: false, provider, "self_link_disabled"));
        }

        if (!SocialAuthProviders.IsSupported(provider) || !socialConfig.IsProviderEnabled(provider))
        {
            return isNativeApi
                ? BadRequestError("This sign-in provider is not enabled.", "PROVIDER_DISABLED")
                : Redirect(BuildLinkOutcomeRedirect(safeReturn, success: false, provider, "provider_unavailable"));
        }

        var clientIp = ResolveClientIp();
        if (!_challengeService.TryAcquireRateLimit($"relay_link:{employee.Id}:{clientIp}", RelayStartMaxAttemptsPerMin, TimeSpan.FromMinutes(1)))
        {
            return isNativeApi
                ? StatusCodeError(429, "Too many linking attempts. Please wait a moment.", "RATE_LIMITED")
                : Redirect(BuildLinkOutcomeRedirect(safeReturn, success: false, provider, "rate_limited"));
        }

        return await StartRelayChallengeCoreAsync(
            provider: provider,
            safeReturn: safeReturn,
            configuredPublicUrl: configuredPublicUrl,
            deviceId: deviceId,
            clientMode: clientMode,
            desktopCallbackPort: callbackPort,
            mobileState: mobileState,
            inviteToken: null,
            gateSatisfied: true,
            isReturningMemberFlow: false,
            linkTargetEmployeeId: employee.Id,
            initiatingSessionId: sessionId,
            missingDeviceIdMessage: clientMode == SocialAuthClientMode.Desktop
                ? "DeviceId is required for desktop account linking."
                : "DeviceId is required for mobile account linking.",
            unconfiguredUrlLogContext: "self-link relay start",
            unconfiguredUrlMobileMessage: "Server Public URL must be configured by an administrator before linking social accounts.",
            buildErrorRedirect: errCode => BuildLinkOutcomeRedirect(safeReturn, success: false, provider, errCode),
            cancellationToken: cancellationToken);
    }

    private async Task<IActionResult> StartRelayChallengeCoreAsync(
        string provider,
        string safeReturn,
        string? configuredPublicUrl,
        string? deviceId,
        SocialAuthClientMode clientMode,
        int? desktopCallbackPort,
        string? mobileState,
        string? inviteToken,
        bool gateSatisfied,
        bool isReturningMemberFlow,
        string? linkTargetEmployeeId,
        string? initiatingSessionId,
        string missingDeviceIdMessage,
        string unconfiguredUrlLogContext,
        string unconfiguredUrlMobileMessage,
        Func<string, string> buildErrorRedirect,
        CancellationToken cancellationToken)
    {
        var isNativeApi = clientMode != SocialAuthClientMode.Web;

        if (isNativeApi && string.IsNullOrWhiteSpace(deviceId))
        {
            return BadRequestError(missingDeviceIdMessage);
        }

        if (clientMode == SocialAuthClientMode.Desktop && !SocialAuthChallengeService.IsValidDesktopCallbackPort(desktopCallbackPort))
        {
            return BadRequestError("A valid loopback callback port (1024-65535) is required for desktop social authentication.", "INVALID_CALLBACK_PORT");
        }

        var effectiveNativeState = isNativeApi
            ? (!string.IsNullOrWhiteSpace(mobileState) ? mobileState.Trim() : Guid.NewGuid().ToString("N"))
            : null;

        if (!TryResolveConfiguredCallbackUrl(configuredPublicUrl, out var callbackUrl))
        {
            _logger.LogWarning("[SocialAuth] Refusing {Context} because SystemConfig.ServerPublicUrl is unset or invalid.", unconfiguredUrlLogContext);
            return isNativeApi
                ? StatusCodeError(503, unconfiguredUrlMobileMessage, "SERVER_PUBLIC_URL_UNCONFIGURED")
                : Redirect(buildErrorRedirect("server_url_unconfigured"));
        }

        var challenge = _challengeService.CreateChallenge(
            provider: provider,
            returnUrl: safeReturn,
            deviceId: deviceId,
            isMobile: clientMode == SocialAuthClientMode.Mobile,
            mobileState: effectiveNativeState,
            inviteToken: inviteToken,
            gateSatisfied: gateSatisfied,
            isReturningMemberFlow: isReturningMemberFlow,
            linkTargetEmployeeId: linkTargetEmployeeId,
            initiatingSessionId: initiatingSessionId,
            callbackUrl: callbackUrl,
            clientMode: clientMode,
            desktopCallbackPort: desktopCallbackPort);

        var startResult = await _socialAuthService.StartRelayAuthAsync(
            provider,
            callbackUrl,
            challenge.State,
            challenge.CodeChallenge,
            cancellationToken);

        if (!startResult.IsSuccess || string.IsNullOrWhiteSpace(startResult.Value))
        {
            var errCode = MapStartRelayErrorCode(startResult.Code);
            return isNativeApi
                ? StatusCodeError(503, startResult.ErrorMessage ?? "Relay unavailable.", startResult.Code ?? "RELAY_ERROR")
                : Redirect(buildErrorRedirect(errCode));
        }

        if (isNativeApi)
        {
            return Ok(new
            {
                authorizeUrl = startResult.Value,
                state = effectiveNativeState
            });
        }

        SocialUnlockCookieHelper.SetCorrelationCookie(HttpContext, challenge.BrowserCorrelationToken);
        return Redirect(startResult.Value);
    }

    [AllowAnonymous]
    [HttpGet("/sso/relay/callback")]
    public async Task<IActionResult> RelayCallbackAsync(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken)
    {
        var correlationCookie = SocialUnlockCookieHelper.ReadCorrelationCookie(HttpContext);
        SocialUnlockCookieHelper.ClearCorrelationCookie(HttpContext);

        if (!_challengeService.TryConsumeChallenge(state, correlationCookie, out var challenge) || challenge == null)
        {
            _logger.LogWarning("[SocialAuth] Rejected callback with invalid, expired, or mismatched challenge state.");
            return Redirect(BuildLoginErrorRedirect("state_invalid", "/"));
        }

        var isSelfLinkFlow = !string.IsNullOrWhiteSpace(challenge.LinkTargetEmployeeId);

        if (!string.IsNullOrEmpty(error) || string.IsNullOrWhiteSpace(code))
        {
            return BuildRelayFailureResult(challenge, isSelfLinkFlow, challenge.Provider, string.IsNullOrWhiteSpace(error) ? "provider_cancelled" : error);
        }

        var expectedCallbackUrl = !string.IsNullOrWhiteSpace(challenge.CallbackUrl)
            ? challenge.CallbackUrl
            : (TryResolveConfiguredCallbackUrl(_coreContext.SystemConfigs.Get()?.ServerPublicUrl, out var configuredCallbackUrl)
                ? configuredCallbackUrl
                : string.Empty);

        var exchangeResult = await _socialAuthService.ExchangeRelayCodeAsync(
            code,
            challenge.CodeVerifier,
            expectedCallbackUrl,
            challenge.Provider,
            cancellationToken);
        if (!exchangeResult.IsSuccess || exchangeResult.Value == null)
        {
            var errKey = string.Equals(exchangeResult.Code, "LICENSE_EXPIRED", StringComparison.OrdinalIgnoreCase)
                ? "license_expired"
                : "exchange_failed";
            return BuildRelayFailureResult(challenge, isSelfLinkFlow, challenge.Provider, errKey);
        }

        var identity = exchangeResult.Value;
        var identityProvider = (identity.Provider ?? string.Empty).Trim().ToLowerInvariant();
        var liveSocialCfg = _coreContext.CompanyProfile.Get().Auth.SocialAuth;

        if (string.IsNullOrWhiteSpace(identityProvider) ||
            !SocialAuthProviders.IsSupported(identityProvider) ||
            !string.Equals(identityProvider, challenge.Provider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[SocialAuth] Rejected callback due to provider mismatch (expected={Expected}, actual={Actual}).", challenge.Provider, identityProvider);
            return BuildRelayFailureResult(challenge, isSelfLinkFlow, challenge.Provider, "provider_mismatch");
        }

        if (!liveSocialCfg.Enabled || !liveSocialCfg.IsProviderEnabled(identityProvider))
        {
            _logger.LogWarning("[SocialAuth] Rejected callback because provider '{Provider}' or Social Auth is disabled.", identityProvider);
            return BuildRelayFailureResult(challenge, isSelfLinkFlow, identityProvider, "provider_unavailable");
        }

        var canonicalSub = SocialAuthService.BuildCanonicalSubject(identityProvider, identity.ProviderSub);

        // --- Authenticated Self-Service Account Linking Branch ---
        if (isSelfLinkFlow)
        {
            if (IsDemoMode || !liveSocialCfg.AllowUserSelfLinking)
            {
                return BuildRelayFailureResult(challenge, isSelfLinkFlow: true, identityProvider, "self_link_disabled");
            }

            if (challenge.IsNativeExternalFlow)
            {
                var linkTicket = _challengeService.CreateMobileTicket(
                    deviceId: challenge.DeviceId ?? string.Empty,
                    mobileState: challenge.MobileState ?? string.Empty,
                    provider: identityProvider,
                    isPendingApproval: false,
                    sub: canonicalSub,
                    displayName: identity.DisplayName,
                    email: identity.Email,
                    linkTargetEmployeeId: challenge.LinkTargetEmployeeId,
                    initiatingSessionId: challenge.InitiatingSessionId,
                    purpose: SocialAuthTicketPurpose.SelfLink,
                    providerSub: identity.ProviderSub,
                    clientMode: ResolveNativeClientMode(challenge),
                    returnUrl: challenge.ReturnUrl);

                return Redirect(BuildNativeCallbackRedirect(challenge, code: linkTicket.Code, error: null, modeParam: "relay_link"));
            }

            // Re-verify live authenticated session matches the exact initiating employee & session (anti-CSRF)
            var currentEmployee = User.Identity?.IsAuthenticated == true ? _userService.GetEmployee(User) : null;
            var currentSessionId = User.FindFirst("SessionId")?.Value;
            if (currentEmployee == null ||
                !string.Equals(currentEmployee.Id, challenge.LinkTargetEmployeeId, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(currentSessionId) ||
                !string.Equals(currentSessionId, challenge.InitiatingSessionId, StringComparison.Ordinal))
            {
                _logger.LogWarning("[SocialAuth] Rejected self-link callback due to authenticated session/employee mismatch.");
                return Redirect(BuildLinkOutcomeRedirect(challenge.ReturnUrl, success: false, identityProvider, "session_mismatch"));
            }

            var linkResult = _userService.LinkSocialAccountToEmployee(
                currentEmployee.Id,
                identityProvider,
                identity.ProviderSub,
                identity.DisplayName,
                identity.Email);

            if (!linkResult.IsSuccess || linkResult.Value == null)
            {
                return Redirect(BuildLinkOutcomeRedirect(
                    challenge.ReturnUrl,
                    success: false,
                    identityProvider,
                    (linkResult.Code ?? "link_failed").ToLowerInvariant()));
            }

            _siloJoinService.DismissPendingRequestsForOpenIdAccount(linkResult.Value.Id, currentEmployee.Id);
            return Redirect(BuildLinkOutcomeRedirect(challenge.ReturnUrl, success: true, identityProvider));
        }

        // 1. Check whether this social identity is already linked to an Employee
        var existingAccount = _coreContext.OpenIdAccounts.GetBySub(canonicalSub);
        var linkedEmployee = existingAccount != null && !string.IsNullOrWhiteSpace(existingAccount.LinkedEmployeeId)
            ? _hrContext.Employees.GetById(existingAccount.LinkedEmployeeId)
            : null;

        // 2. If unlinked AND user entered via returning-member bypass without satisfying the gate:
        //    reject cleanly with ZERO database writes and ZERO moderation notifications!
        if (linkedEmployee == null && !challenge.GateSatisfied)
        {
            _logger.LogInformation("[SocialAuth] Rejected unlinked social login ({Provider}) via returning-member bypass on gated server.", identityProvider);
            return challenge.IsNativeExternalFlow
                ? Redirect(BuildNativeCallbackRedirect(challenge, code: null, error: "account_not_found", modeParam: "relay"))
                : Redirect(BuildLoginErrorRedirect("account_not_found", challenge.ReturnUrl));
        }

        if (linkedEmployee != null && !linkedEmployee.IsActive)
        {
            return challenge.IsNativeExternalFlow
                ? Redirect(BuildNativeCallbackRedirect(challenge, code: null, error: "account_inactive", modeParam: "relay"))
                : Redirect(BuildLoginErrorRedirect("account_inactive", challenge.ReturnUrl));
        }

        // Native external-browser handoff (Mobile spokes://auth-callback or Desktop 127.0.0.1 loopback)
        // via one-time server-verified completion code. Defer account provisioning and invite redemption
        // until POST /spokesapi/auth/{mobile|native}/relay-exchange proves possession of deviceId + state.
        if (challenge.IsNativeExternalFlow)
        {
            var ticket = _challengeService.CreateMobileTicket(
                deviceId: challenge.DeviceId ?? string.Empty,
                mobileState: challenge.MobileState ?? string.Empty,
                provider: identityProvider,
                isPendingApproval: linkedEmployee == null,
                employeeId: linkedEmployee?.Id,
                openIdAccountId: existingAccount?.Id,
                sub: canonicalSub,
                displayName: identity.DisplayName,
                email: identity.Email,
                purpose: SocialAuthTicketPurpose.Login,
                providerSub: identity.ProviderSub,
                inviteToken: challenge.InviteToken,
                gateSatisfied: challenge.GateSatisfied,
                clientMode: ResolveNativeClientMode(challenge),
                returnUrl: challenge.ReturnUrl);

            var nativeMode = linkedEmployee == null ? "relay_pending" : "relay";
            return Redirect(BuildNativeCallbackRedirect(challenge, code: ticket.Code, error: null, modeParam: nativeMode));
        }

        // 3. Provision/update OpenIdAccount — NEVER auto-create an Employee for relayed social login
        var provision = _userService.ProvisionOrSyncOidcUser(
            canonicalSub,
            identity.DisplayName,
            identity.Email,
            allowAutoCreate: false,
            provider: identityProvider);

        var openIdAccount = provision.Account;
        var existingUser = provision.Employee;

        if (existingUser != null && !existingUser.IsActive)
        {
            return Redirect(BuildLoginErrorRedirect("account_inactive", challenge.ReturnUrl));
        }

        // Handle Silo invite link redemption / pending moderation request submission
        if (existingUser == null)
        {
            await _siloJoinService.SubmitForOpenIdAccountAsync(
                challenge.InviteToken,
                openIdAccount,
                identityProvider: identityProvider,
                cancellationToken: cancellationToken);
            SiloInviteCookieHelper.ClearPendingInviteCookie(HttpContext);
            SocialUnlockCookieHelper.ClearUnlockGrant(HttpContext);
        }
        else if (!string.IsNullOrWhiteSpace(challenge.InviteToken))
        {
            await _siloJoinService.RedeemForEmployeeAsync(challenge.InviteToken, existingUser.Id, cancellationToken);
            SiloInviteCookieHelper.ClearPendingInviteCookie(HttpContext);
            SocialUnlockCookieHelper.ClearUnlockGrant(HttpContext);
        }

        // Web session establishment
        if (existingUser != null)
        {
            var redirectUrl = await EstablishCookieSessionForSocialLoginAsync(
                existingUser,
                challenge.DeviceId,
                identityProvider,
                challenge.ReturnUrl);
            return Redirect(redirectUrl);
        }

        // Unlinked user -> quarantined zero-access pending session -> /access-pending
        await SignInPendingSessionAsync(canonicalSub, openIdAccount.Name, openIdAccount.Email, identityProvider, challenge.DeviceId);
        return Redirect("/access-pending");
    }

    public sealed class MobileRelayExchangeRequest
    {
        public string Code { get; set; } = string.Empty;
        public string DeviceId { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
    }

    [AllowAnonymous]
    [HttpPost("/spokesapi/auth/mobile/relay-exchange")]
    [HttpPost("/spokesapi/auth/native/relay-exchange")]
    public async Task<IActionResult> MobileRelayExchangeAsync([FromBody] MobileRelayExchangeRequest? req, CancellationToken cancellationToken = default)
    {
        var clientIp = ResolveClientIp();
        if (!_challengeService.TryAcquireRateLimit($"relay_mobile_exchange:{clientIp}", RelayStartMaxAttemptsPerMin, TimeSpan.FromMinutes(1)))
        {
            return StatusCodeError(429, "Too many sign-in attempts. Please wait a moment.", "RATE_LIMITED");
        }

        if (req == null || string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.DeviceId) || string.IsNullOrWhiteSpace(req.State))
        {
            return BadRequestError("Code, DeviceId, and State are required.");
        }

        if (!_challengeService.TryConsumeMobileTicket(req.Code, req.DeviceId, req.State, out var ticket) ||
            ticket == null ||
            ticket.Purpose != SocialAuthTicketPurpose.Login ||
            !string.IsNullOrWhiteSpace(ticket.LinkTargetEmployeeId))
        {
            return BadRequestError("Invalid, expired, or already-used native social sign-in code.");
        }

        var socialCfg = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialCfg.Enabled ||
            !SocialAuthProviders.IsSupported(ticket.Provider) ||
            !socialCfg.IsProviderEnabled(ticket.Provider))
        {
            return ForbiddenError("This sign-in provider is not enabled.", "PROVIDER_DISABLED");
        }

        var isDesktopFlow = ticket.ClientMode == SocialAuthClientMode.Desktop;

        Employee? employee;
        if (!string.IsNullOrWhiteSpace(ticket.Sub) || !string.IsNullOrWhiteSpace(ticket.ProviderSub))
        {
            var canonicalSub = !string.IsNullOrWhiteSpace(ticket.Sub) && ticket.Sub.StartsWith("relay:", StringComparison.Ordinal)
                ? ticket.Sub
                : SocialAuthService.BuildCanonicalSubject(ticket.Provider, ticket.ProviderSub ?? ticket.Sub ?? string.Empty);

            var existingAccount = _coreContext.OpenIdAccounts.GetBySub(canonicalSub);
            var linkedEmployee = existingAccount != null && !string.IsNullOrWhiteSpace(existingAccount.LinkedEmployeeId)
                ? _hrContext.Employees.GetById(existingAccount.LinkedEmployeeId)
                : null;

            if (linkedEmployee == null && !ticket.GateSatisfied)
            {
                return ForbiddenError("An invite link or access code is required to sign in.", "ACCOUNT_NOT_FOUND");
            }

            var provision = _userService.ProvisionOrSyncOidcUser(
                canonicalSub,
                ticket.DisplayName ?? string.Empty,
                ticket.Email ?? string.Empty,
                allowAutoCreate: false,
                provider: ticket.Provider);

            var openIdAccount = provision.Account;
            employee = provision.Employee;

            if (employee != null && !employee.IsActive)
            {
                return UnauthorizedError("Account is inactive or banned.");
            }
            if (employee != null && employee.IsBanned && !isDesktopFlow)
            {
                return UnauthorizedError("Account is inactive or banned.");
            }

            if (employee == null)
            {
                await _siloJoinService.SubmitForOpenIdAccountAsync(
                    ticket.InviteToken,
                    openIdAccount,
                    identityProvider: ticket.Provider,
                    cancellationToken: cancellationToken);
                if (isDesktopFlow)
                {
                    SiloInviteCookieHelper.ClearPendingInviteCookie(HttpContext);
                    SocialUnlockCookieHelper.ClearUnlockGrant(HttpContext);
                }
                await SignInPendingSessionAsync(
                    canonicalSub,
                    openIdAccount.Name,
                    openIdAccount.Email,
                    ticket.Provider,
                    ticket.DeviceId);
                return isDesktopFlow
                    ? Ok(new { status = "pending", redirectUrl = "/access-pending" })
                    : Ok(new { status = "pending" });
            }

            if (!string.IsNullOrWhiteSpace(ticket.InviteToken))
            {
                await _siloJoinService.RedeemForEmployeeAsync(ticket.InviteToken, employee.Id, cancellationToken);
                if (isDesktopFlow)
                {
                    SiloInviteCookieHelper.ClearPendingInviteCookie(HttpContext);
                    SocialUnlockCookieHelper.ClearUnlockGrant(HttpContext);
                }
            }
        }
        else if (ticket.IsPendingApproval || string.IsNullOrWhiteSpace(ticket.EmployeeId))
        {
            return BadRequestError("Invalid native social sign-in ticket.");
        }
        else
        {
            employee = _hrContext.Employees.GetById(ticket.EmployeeId);
            if (employee == null || !employee.IsActive || (employee.IsBanned && !isDesktopFlow))
            {
                return UnauthorizedError("Account is inactive or banned.");
            }
        }

        if (isDesktopFlow)
        {
            var redirectUrl = await EstablishCookieSessionForSocialLoginAsync(
                employee,
                ticket.DeviceId,
                ticket.Provider,
                ticket.ReturnUrl);
            return Ok(new { status = "authenticated", redirectUrl });
        }

        var (session, rawToken) = _sessionService.CreateSession(
            HttpContext,
            employee.Id,
            ticket.DeviceId,
            issueCookie: false,
            idToken: null,
            authProvider: ticket.Provider);

        session.IsCapacitor = true;
        session.DeviceType = Core.Models.Core.DeviceType.Mobile;
        _coreContext.DeviceSessions.Save(session);

        if (string.IsNullOrEmpty(rawToken))
        {
            return StatusCodeError(500, "Failed to issue session token.");
        }

        return Ok(new { status = "authenticated", refreshToken = rawToken });
    }

    /// <summary>
    /// Completes an authenticated mobile or desktop self-service social account link flow without reloading the view.
    /// </summary>
    [Authorize]
    [HttpPost("/spokesapi/auth/mobile/relay-link")]
    [HttpPost("/spokesapi/auth/native/relay-link")]
    public IActionResult MobileRelayLinkComplete([FromBody] MobileRelayExchangeRequest? req)
    {
        if (IsDemoMode)
        {
            return ForbiddenError("Account linking is disabled in Demo Mode.", "DEMO_MODE");
        }

        if (req == null || string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.DeviceId) || string.IsNullOrWhiteSpace(req.State))
        {
            return BadRequestError("Code, DeviceId, and State are required.");
        }

        var currentEmployee = _userService.GetEmployee(User);
        var currentSessionId = User.FindFirst("SessionId")?.Value;
        if (currentEmployee is not { IsActive: true, IsSuspended: false, IsBanned: false, IsSystem: false } ||
            string.IsNullOrWhiteSpace(currentSessionId))
        {
            return ForbiddenError("Your account is not eligible to link external sign-in providers.", "ACCESS_DENIED");
        }

        var socialCfg = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialCfg.Enabled || !socialCfg.AllowUserSelfLinking)
        {
            return ForbiddenError("Self-service social account linking is disabled by your server administrator.", "SELF_LINK_DISABLED");
        }

        if (!_challengeService.TryConsumeMobileTicket(req.Code, req.DeviceId, req.State, out var ticket) ||
            ticket == null ||
            ticket.Purpose != SocialAuthTicketPurpose.SelfLink ||
            string.IsNullOrWhiteSpace(ticket.LinkTargetEmployeeId))
        {
            return BadRequestError("Invalid, expired, or already-used mobile account-linking code.");
        }

        if (!SocialAuthProviders.IsSupported(ticket.Provider) || !socialCfg.IsProviderEnabled(ticket.Provider))
        {
            return ForbiddenError("This sign-in provider is not enabled.", "PROVIDER_DISABLED");
        }

        if (!string.Equals(currentEmployee.Id, ticket.LinkTargetEmployeeId, StringComparison.Ordinal) ||
            !string.Equals(currentSessionId, ticket.InitiatingSessionId, StringComparison.Ordinal))
        {
            return ForbiddenError("Authenticated session mismatch.", "SESSION_MISMATCH");
        }

        var linkResult = _userService.LinkSocialAccountToEmployee(
            currentEmployee.Id,
            ticket.Provider,
            ticket.ProviderSub ?? ticket.Sub ?? string.Empty,
            ticket.DisplayName ?? string.Empty,
            ticket.Email ?? string.Empty);

        if (!linkResult.IsSuccess || linkResult.Value == null)
        {
            return BadRequestError(linkResult.ErrorMessage ?? "Unable to link social account.", linkResult.Code ?? "LINK_FAILED");
        }

        _siloJoinService.DismissPendingRequestsForOpenIdAccount(linkResult.Value.Id, currentEmployee.Id);
        return Ok(new
        {
            linked = true,
            provider = linkResult.Value.Provider,
            email = linkResult.Value.Email
        });
    }

    public sealed class UnlinkSocialAccountRequest
    {
        public string AccountId { get; set; } = string.Empty;
    }

    [Authorize]
    [HttpPost("/spokesapi/auth/social/unlink")]
    public IActionResult UnlinkSocialAccount([FromBody] UnlinkSocialAccountRequest? req)
    {
        var configuredPublicUrl = _coreContext.SystemConfigs.Get()?.ServerPublicUrl;
        if (!ServerUrlResolver.IsSameOriginRequest(HttpContext, configuredPublicUrl))
        {
            return ForbiddenError("Cross-origin requests are not permitted.", "CSRF_DETECTED");
        }

        if (IsDemoMode)
        {
            return ForbiddenError("Account unlinking is disabled in Demo Mode.", "DEMO_MODE");
        }

        if (req == null || string.IsNullOrWhiteSpace(req.AccountId))
        {
            return BadRequestError("AccountId is required.");
        }

        var currentEmployee = _userService.GetEmployee(User);
        if (currentEmployee is not { IsActive: true, IsSuspended: false, IsBanned: false, IsSystem: false })
        {
            return ForbiddenError("Your account is not eligible to modify sign-in providers.", "ACCESS_DENIED");
        }

        var socialCfg = _coreContext.CompanyProfile.Get().Auth.SocialAuth;
        if (!socialCfg.AllowUserSelfLinking)
        {
            return ForbiddenError("Self-service social account management is disabled by your server administrator.", "SELF_LINK_DISABLED");
        }

        var res = _userService.UnlinkSocialAccountFromEmployee(currentEmployee.Id, req.AccountId);
        if (!res.IsSuccess)
        {
            return BadRequestError(res.ErrorMessage ?? "Failed to unlink account.", res.Code ?? "UNLINK_FAILED");
        }

        return Ok(new { unlinked = true });
    }

    public sealed class PendingStatusRequest
    {
        public bool IsMobile { get; set; }
        public string? DeviceId { get; set; }
    }

    /// <summary>
    /// Checks live approval status for a user quarantined on <c>/access-pending</c>.
    /// On approval, upgrades the session cookie and — for Capacitor Mobile — mints and returns a
    /// persistent 90-day <c>DeviceSession</c> refresh/Bearer token so native uploads, badges, and
    /// long-lived mobile sessions work identically to direct logins.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("/spokesapi/auth/pending-status")]
    public async Task<IActionResult> PendingStatusAsync([FromBody] PendingStatusRequest? req = null)
    {
        var configuredPublicUrl = _coreContext.SystemConfigs.Get()?.ServerPublicUrl;
        if (!ServerUrlResolver.IsSameOriginRequest(HttpContext, configuredPublicUrl))
        {
            return ForbiddenError("Cross-origin requests are not permitted.", "CSRF_DETECTED");
        }

        if (User?.Identity?.IsAuthenticated != true ||
            string.Equals(User.Identity.AuthenticationType, ExternalShareAuthConstants.SchemeName, StringComparison.Ordinal))
        {
            return UnauthorizedError("Authentication required.");
        }

        var sessionId = User.FindFirst("SessionId")?.Value;
        var existingSession = !string.IsNullOrWhiteSpace(sessionId)
            ? _coreContext.DeviceSessions.GetById(sessionId)
            : null;
        if (existingSession == null || existingSession.RevokedAt.HasValue || existingSession.ExpiresAt <= DateTime.UtcNow)
        {
            return UnauthorizedError("Session expired.");
        }

        var provider = User.FindFirst("AuthProvider")?.Value;
        if (string.IsNullOrWhiteSpace(provider))
        {
            provider = string.IsNullOrWhiteSpace(existingSession.AuthProvider) ? "oidc" : existingSession.AuthProvider;
        }

        Employee? employee = null;
        var employeeIdClaim = User.FindFirst("EmployeeId")?.Value;
        if (!string.IsNullOrWhiteSpace(employeeIdClaim))
        {
            employee = _hrContext.Employees.GetById(employeeIdClaim);
        }

        OpenIdAccount? oidcAccount = null;
        if (employee == null)
        {
            var sub = User.FindFirst("sub")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrWhiteSpace(sub))
            {
                oidcAccount = _coreContext.OpenIdAccounts.GetBySub(sub);
                if (oidcAccount != null && !string.IsNullOrWhiteSpace(oidcAccount.LinkedEmployeeId))
                {
                    employee = _hrContext.Employees.GetById(oidcAccount.LinkedEmployeeId);
                }
            }
        }

        if (employee == null)
        {
            if (oidcAccount != null)
            {
                var latest = _siloJoinService.GetRequestsForOpenIdAccount(oidcAccount.Id).FirstOrDefault();
                if (latest != null && string.Equals(latest.Status, Core.Models.Core.SiloJoinRequestStatus.Rejected, StringComparison.OrdinalIgnoreCase))
                {
                    return Ok(new { status = "rejected" });
                }
            }
            return Ok(new { status = "pending" });
        }

        if (!employee.IsActive)
        {
            return Ok(new { status = "inactive" });
        }

        if (employee.IsBanned)
        {
            return Ok(new { status = "banned", redirectUrl = "/banned" });
        }

        var isMobile = req?.IsMobile == true;
        if (isMobile)
        {
            var incomingDeviceId = (req?.DeviceId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(incomingDeviceId))
            {
                return BadRequestError("DeviceId is required for mobile session claim.");
            }

            if (!string.IsNullOrWhiteSpace(existingSession.DeviceId) &&
                !string.Equals(existingSession.DeviceId, incomingDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return ForbiddenError("Device mismatch.", "DEVICE_MISMATCH");
            }

            var (mobileSession, rawToken) = _sessionService.CreateSession(
                HttpContext,
                employee.Id,
                incomingDeviceId,
                issueCookie: false,
                idToken: existingSession.IdToken,
                authProvider: provider);

            mobileSession.IsCapacitor = true;
            mobileSession.DeviceType = Core.Models.Core.DeviceType.Mobile;
            _coreContext.DeviceSessions.Save(mobileSession);

            // Revoke the superseded pending session record if CreateSession created a distinct record
            if (!string.Equals(existingSession.Id, mobileSession.Id, StringComparison.Ordinal))
            {
                existingSession.RevokedAt = DateTime.UtcNow;
                _coreContext.DeviceSessions.Save(existingSession);
            }

            var mobileIdentity = _sessionService.BuildIdentity(employee, mobileSession.Id);
            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(mobileIdentity),
                new AuthenticationProperties
                {
                    IsPersistent = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1)
                });

            Response.Cookies.Delete("Spokes_SSO_Attempt");
            return Ok(new
            {
                status = "approved",
                refreshToken = rawToken,
                redirectUrl = "/chat?client=mobile"
            });
        }

        var (webSession, _) = _sessionService.CreateSession(
            HttpContext,
            employee.Id,
            existingSession.DeviceId,
            issueCookie: true,
            idToken: existingSession.IdToken,
            authProvider: provider);

        if (!string.Equals(existingSession.Id, webSession.Id, StringComparison.Ordinal))
        {
            existingSession.RevokedAt = DateTime.UtcNow;
            _coreContext.DeviceSessions.Save(existingSession);
        }

        var webIdentity = _sessionService.BuildIdentity(employee, webSession.Id);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(webIdentity),
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1)
            });

        Response.Cookies.Delete("Spokes_SSO_Attempt");
        var resolvedTarget = RedirectHelper.ResolveTargetWithLandingPage(
            "/", employee, _coreContext.CompanyProfile.Get()?.Edition);
        return Ok(new { status = "approved", redirectUrl = resolvedTarget });
    }

    private async Task SignInPendingSessionAsync(
        string sub,
        string displayName,
        string email,
        string provider,
        string? deviceId)
    {
        var pendingIdentity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
        pendingIdentity.AddClaim(new Claim("sub", sub));
        pendingIdentity.AddClaim(new Claim("name", displayName));
        pendingIdentity.AddClaim(new Claim("email", email));
        pendingIdentity.AddClaim(new Claim("AuthProvider", provider));
        pendingIdentity.AddClaim(new Claim("PendingApproval", "true"));

        var (session, _) = _sessionService.CreateSession(
            HttpContext,
            sub,
            deviceId,
            issueCookie: false,
            idToken: null,
            authProvider: provider);
        pendingIdentity.AddClaim(new Claim("SessionId", session.Id));

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(pendingIdentity),
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1)
            });

        Response.Cookies.Delete("Spokes_SSO_Attempt");
    }

    private (bool GateSatisfied, string? ValidInviteToken) EvaluateGateState(SocialAuthConfig socialConfig, string? formInviteToken = null)
    {
        string? validInviteToken = null;
        if (!string.IsNullOrWhiteSpace(formInviteToken))
        {
            var formCheck = _siloJoinService.ValidateInviteToken(formInviteToken);
            if (formCheck.IsSuccess)
            {
                validInviteToken = formInviteToken.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(validInviteToken))
        {
            var pendingInviteCookie = SiloInviteCookieHelper.TryReadPendingInviteCookie(HttpContext, _dataProtection);
            if (!string.IsNullOrWhiteSpace(pendingInviteCookie))
            {
                var inviteCheck = _siloJoinService.ValidateInviteToken(pendingInviteCookie);
                if (inviteCheck.IsSuccess)
                {
                    validInviteToken = pendingInviteCookie;
                }
            }
        }

        var unlockGrant = SocialUnlockCookieHelper.TryReadUnlockGrant(HttpContext, _dataProtection);
        bool hasServerCodeUnlock = unlockGrant != null &&
                                   string.Equals(unlockGrant.Kind, "server_code", StringComparison.Ordinal) &&
                                   socialConfig.IsServerAccessCodeGrantValid(unlockGrant.ServerCodeId);
        bool hasInviteCodeUnlock = false;
        if (unlockGrant != null &&
            string.Equals(unlockGrant.Kind, "invite_code", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(unlockGrant.InviteToken))
        {
            var check = _siloJoinService.ValidateInviteToken(unlockGrant.InviteToken);
            if (check.IsSuccess)
            {
                hasInviteCodeUnlock = true;
                validInviteToken ??= unlockGrant.InviteToken;
            }
        }

        bool hasInviteLink = !string.IsNullOrWhiteSpace(validInviteToken);
        bool hasCode = hasServerCodeUnlock || hasInviteCodeUnlock;

        bool satisfied = socialConfig.GateMode switch
        {
            SocialAuthGateMode.Open => true,
            SocialAuthGateMode.CodeRequired => hasCode,
            SocialAuthGateMode.InviteLinkRequired => hasInviteLink,
            SocialAuthGateMode.InviteLinkOrCode => hasInviteLink || hasCode,
            _ => true
        };

        return (satisfied, validInviteToken);
    }

    private string ResolveClientIp() =>
        HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string BuildLoginUrl(string safeReturn, bool unlocked = false)
    {
        var query = $"?returnUrl={Uri.EscapeDataString(safeReturn)}";
        if (unlocked) query += "&unlocked=1";
        return $"/authentication/login{query}";
    }

    private static string MapStartRelayErrorCode(string? serviceErrorCode) =>
        (serviceErrorCode ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "LICENSE_EXPIRED" => "license_expired",
            "PROVIDER_NOT_CONFIGURED" => "provider_not_configured",
            "PROVIDER_DISABLED" => "provider_unavailable",
            _ => "relay_unavailable"
        };

    private static bool TryResolveConfiguredCallbackUrl(string? configuredPublicUrl, out string callbackUrl)
    {
        var parsedPublicUri = ServerUrlResolver.TryParseHttpAuthorityUri(configuredPublicUrl);
        if (parsedPublicUri == null)
        {
            callbackUrl = string.Empty;
            return false;
        }
        callbackUrl = $"{parsedPublicUri.GetLeftPart(UriPartial.Authority).TrimEnd('/')}/sso/relay/callback";
        return true;
    }

    private async Task<string> EstablishCookieSessionForSocialLoginAsync(
        Employee employee,
        string? deviceId,
        string identityProvider,
        string returnUrl)
    {
        var (session, _) = _sessionService.CreateSession(
            HttpContext,
            employee.Id,
            deviceId,
            issueCookie: !employee.IsBanned,
            idToken: null,
            authProvider: identityProvider);

        if (employee.IsBanned)
        {
            var claimsIdentity = _sessionService.BuildIdentity(employee, session.Id);
            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(claimsIdentity),
                new AuthenticationProperties
                {
                    IsPersistent = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1)
                });
            Response.Cookies.Delete("Spokes_SSO_Attempt");
            return "/banned";
        }

        await _sessionService.SignInAndExtendAsync(HttpContext, session, employee, deviceId);
        Response.Cookies.Delete("Spokes_SSO_Attempt");
        return RedirectHelper.ResolveTargetWithLandingPage(
            returnUrl, employee, _coreContext.CompanyProfile.Get()?.Edition);
    }

    private static SocialAuthClientMode ResolveClientMode(string? mode)
    {
        if (string.Equals(mode, "mobile", StringComparison.OrdinalIgnoreCase))
        {
            return SocialAuthClientMode.Mobile;
        }
        if (string.Equals(mode, "desktop", StringComparison.OrdinalIgnoreCase))
        {
            return SocialAuthClientMode.Desktop;
        }
        return SocialAuthClientMode.Web;
    }

    private static SocialAuthClientMode ResolveNativeClientMode(SocialAuthChallenge challenge) =>
        challenge.ClientMode == SocialAuthClientMode.Desktop
            ? SocialAuthClientMode.Desktop
            : SocialAuthClientMode.Mobile;

    private static string BuildNativeCallbackRedirect(
        SocialAuthChallenge challenge,
        string? code,
        string? error,
        string modeParam)
    {
        var baseUrl = challenge.ClientMode == SocialAuthClientMode.Desktop &&
                      SocialAuthChallengeService.IsValidDesktopCallbackPort(challenge.DesktopCallbackPort)
            ? $"http://127.0.0.1:{challenge.DesktopCallbackPort!.Value}/auth-callback"
            : "spokes://auth-callback";

        var state = Uri.EscapeDataString(challenge.MobileState ?? string.Empty);
        var mode = Uri.EscapeDataString(modeParam);
        if (!string.IsNullOrEmpty(error))
        {
            return $"{baseUrl}?error={Uri.EscapeDataString(error)}&state={state}&mode={mode}";
        }

        return $"{baseUrl}?code={Uri.EscapeDataString(code ?? string.Empty)}&state={state}&mode={mode}";
    }

    private IActionResult BuildRelayFailureResult(SocialAuthChallenge challenge, bool isSelfLinkFlow, string provider, string errorKey)
    {
        if (challenge.IsNativeExternalFlow)
        {
            var modeParam = isSelfLinkFlow ? "relay_link" : "relay";
            return Redirect(BuildNativeCallbackRedirect(challenge, code: null, error: errorKey, modeParam: modeParam));
        }

        return isSelfLinkFlow
            ? Redirect(BuildLinkOutcomeRedirect(challenge.ReturnUrl, success: false, provider, errorKey))
            : Redirect(BuildLoginErrorRedirect(errorKey, challenge.ReturnUrl));
    }

    private static string BuildLoginErrorRedirect(string errorCode, string safeReturn) =>
        $"/authentication/login?returnUrl={Uri.EscapeDataString(safeReturn)}&auth_error={Uri.EscapeDataString(errorCode)}";

    private static string BuildLinkOutcomeRedirect(string safeReturn, bool success, string provider, string? reason = null)
    {
        var baseTarget = string.IsNullOrWhiteSpace(safeReturn) ? "/chat" : safeReturn;
        var sep = baseTarget.Contains('?') ? "&" : "?";
        if (success)
        {
            return $"{baseTarget}{sep}social_link=success&provider={Uri.EscapeDataString(provider)}";
        }
        return $"{baseTarget}{sep}social_link=error&provider={Uri.EscapeDataString(provider)}&reason={Uri.EscapeDataString(reason ?? "link_failed")}";
    }
}
