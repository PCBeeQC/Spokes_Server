using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Exceptions;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Logging;
using Spokes_Server.Core.Services.Security;
using Microsoft.Extensions.Logging;
using Lib.Net.Http.WebPush;
using System.Text.Json.Serialization;

namespace Spokes_Server.Controllers;

/// <summary>
/// API controller for managing Web Push subscriptions and notification devices.
/// </summary>
[ApiController]
[Route("spokesapi/push")]
[Authorize]
[Microsoft.AspNetCore.Cors.EnableCors("AllowPublicApi")]
public class PushController : SpokesControllerBase
{
    private readonly DeviceSessionRepository _sessions;
    private readonly EmployeeRepository _employees;
    private readonly IWebPushService _webPush;
    private readonly UserService _userService;
    private readonly ILogger<PushController>? _logger;
    private readonly IPushLicenseEligibilityService _licenseEligibility;
    private readonly PushTokenService? _pushTokenService;
    private readonly ISystemLogService? _systemLog;
    private readonly INotificationRoutingService? _routingService;
    private readonly IDataProtectionProvider? _dataProtection;
    private readonly ICryptoService _crypto = new CryptoService();

    [ActivatorUtilitiesConstructor]
    public PushController(
        DeviceSessionRepository sessions,
        EmployeeRepository employees,
        IWebPushService webPush,
        UserService userService,
        IPushLicenseEligibilityService licenseEligibility,
        ILogger<PushController>? logger = null,
        IDataProtectionProvider? dataProtection = null,
        ISystemLogService? systemLog = null,
        INotificationRoutingService? routingService = null,
        PushTokenService? pushTokenService = null)
    {
        _sessions = sessions;
        _employees = employees;
        _webPush = webPush;
        _userService = userService;
        _licenseEligibility = licenseEligibility ?? throw new System.ArgumentNullException(nameof(licenseEligibility));
        _logger = logger;
        _dataProtection = dataProtection;
        _pushTokenService = pushTokenService ?? (dataProtection != null ? new PushTokenService(dataProtection) : null);
        _systemLog = systemLog;
        _routingService = routingService;
    }

    /// <summary>
    /// Subscribe to push notifications.
    /// Stamps push fields directly onto the caller's DeviceSession.
    /// </summary>
    [HttpPost("subscribe")]
    public IActionResult Subscribe([FromBody] SubscribeRequest request)
    {
        var subscriptionType = !string.IsNullOrEmpty(request.SubscriptionType) ? request.SubscriptionType : PushSubscriptionType.WebPush;
        if (!PushSubscriptionType.All.Contains(subscriptionType, StringComparer.Ordinal))
        {
            return BadRequestError("Invalid push subscription type.", "INVALID_SUBSCRIPTION_TYPE");
        }

        // For NativeRelay, P256dh and Auth might be empty; WebPush and UnifiedPush both require RFC 8291 keys.
        if (string.IsNullOrEmpty(request.Endpoint) ||
            (subscriptionType != PushSubscriptionType.NativeRelay && (string.IsNullOrEmpty(request.P256dh) || string.IsNullOrEmpty(request.Auth))))
        {
            return BadRequestError("Invalid subscription data");
        }

        _logger?.LogDebug("[Push/Subscribe] Received subscription for {DeviceType} ({SubscriptionType}). PublicKey length: {KeyLength}", request.DeviceType, subscriptionType, request.PublicKey?.Length ?? 0);

        var (userId, authError) = ResolveAuthorizedUserId(allowSuspended: false);
        if (authError != null)
        {
            return authError;
        }

        if (subscriptionType == PushSubscriptionType.UnifiedPush &&
            !SafeExternalHttpHandler.IsSafeExternalUrl(request.Endpoint, requireHttps: true))
        {
            return BadRequestError("Invalid push endpoint URL. Only public HTTPS push endpoints are allowed.");
        }

        if (subscriptionType == PushSubscriptionType.WebPush &&
            (request.Endpoint.Contains(':') || request.Endpoint.Contains('/') || request.Endpoint.Contains('.')) &&
            !SafeExternalHttpHandler.IsSafeExternalUrl(request.Endpoint, requireHttps: true))
        {
            return BadRequestError("Invalid push endpoint URL. Only public HTTPS push endpoints are allowed.");
        }

        var sessionId = User.FindFirst("SessionId")?.Value;

        // Find the caller's DeviceSession using multiple strategies
        DeviceSession? session = null;

        // Strategy 1: SessionId claim (most reliable for authenticated requests)
        if (!string.IsNullOrEmpty(sessionId))
        {
            session = _sessions.GetById(sessionId);
            // Verify session isn't revoked or expired and belongs to caller
            if (session != null && (session.RevokedAt != null || session.ExpiresAt <= DateTime.UtcNow || session.EmployeeId != userId))
            {
                session = null;
            }
        }

        // Strategy 2: DeviceId + UserId (fallback)
        if (session == null && !string.IsNullOrEmpty(request.DeviceId))
        {
            session = _sessions.GetActiveByEmployeeId(userId)
                .FirstOrDefault(s => s.DeviceId == request.DeviceId);
        }

        if (session == null)
        {
            return BadRequestError("No active session found. Please log in again.");
        }


        // Gate NativeRelay registrations: require an active Spokes Pass or valid trial ticket
        // and a valid RSA-2048+ encryption key BEFORE mutating or clearing any existing sessions.
        string? effectivePublicKey = !string.IsNullOrWhiteSpace(request.PublicKey)
            ? request.PublicKey.Trim()
            : session.PushPublicKey;

        if (subscriptionType == PushSubscriptionType.NativeRelay)
        {
            if (!_licenseEligibility.IsNativePushAllowed())
            {
                return ForbiddenError("Native push notifications require an active Spokes Pass.", "PASS_EXPIRED");
            }

            if (!PushPayloadBuilder.IsValidRsaPublicKey(effectivePublicKey))
            {
                return BadRequestError("A valid RSA-2048+ public key is required for NativeRelay push subscriptions.", "INVALID_PUSH_PUBLIC_KEY");
            }
        }

        // Security: When a session has an unlocked vault (HasVaultCookie == true), require proof of the
        // session-bound vault cookie or X-Chat-Vault-Key header before allowing push routing/encryption key changes
        // so an attacker with only a session cookie cannot redirect decrypted E2EE push previews to their own endpoint.
        var nextPushPublicKey = subscriptionType == PushSubscriptionType.NativeRelay ? effectivePublicKey! : string.Empty;
        bool pushRoutingChanging =
            !string.Equals(session.PushEndpoint ?? string.Empty, request.Endpoint, StringComparison.Ordinal) ||
            !string.Equals(session.PushP256dh ?? string.Empty, request.P256dh ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(session.PushAuth ?? string.Empty, request.Auth ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(session.PushSubscriptionType ?? string.Empty, subscriptionType, StringComparison.Ordinal) ||
            !string.Equals(session.PushPublicKey ?? string.Empty, nextPushPublicKey, StringComparison.Ordinal);

        if (session.HasVaultCookie && pushRoutingChanging && !HasValidSessionVaultProof(session, userId))
        {
            return ForbiddenError(
                "Vault verification is required to modify push endpoints on a vault-unlocked session.",
                "VAULT_VERIFICATION_REQUIRED");
        }

        // Dedup: If another session owned by the same user already has this push endpoint, clear it.
        // Never clear push endpoints on other users' sessions (prevents cross-user DoS).
        var existingWithEndpoint = _sessions.GetByPushEndpoint(request.Endpoint);
        if (existingWithEndpoint != null && existingWithEndpoint.Id != session.Id && existingWithEndpoint.EmployeeId == userId)
        {
            _sessions.ClearPushFields(existingWithEndpoint);
        }

        // Stamp push fields onto the DeviceSession
        session.PushEndpoint = request.Endpoint;
        session.PushP256dh = request.P256dh ?? string.Empty;
        session.PushAuth = request.Auth ?? string.Empty;
        session.PushSubscriptionType = subscriptionType;
        session.PushPublicKey = subscriptionType == PushSubscriptionType.NativeRelay
            ? effectivePublicKey!
            : string.Empty;
        session.PushEnabled = true;
        session.PushExplicitlyDisabled = false;
        session.PushSubscribedAt = DateTime.UtcNow;
        session.PushUserAgent = Request.Headers.UserAgent.ToString();

        bool isExplicitDesktop = (!string.IsNullOrEmpty(request.DeviceType) && request.DeviceType.Equals(DeviceType.Desktop, StringComparison.OrdinalIgnoreCase))
            || DeviceDetectionHelper.IsDesktopClient(session.PushUserAgent);

        bool isCapacitor;
        if (request.IsCapacitor == true)
        {
            isCapacitor = true;
        }
        else if (isExplicitDesktop)
        {
            isCapacitor = false;
        }
        else
        {
            isCapacitor = session.IsCapacitorApp
                || session.PushUserAgent.Contains("Capacitor", StringComparison.OrdinalIgnoreCase)
                || (subscriptionType == PushSubscriptionType.UnifiedPush && request.IsCapacitor != false)
                || (subscriptionType == PushSubscriptionType.NativeRelay && request.IsCapacitor != false && string.Equals(session.DeviceType, DeviceType.Mobile, StringComparison.OrdinalIgnoreCase));
        }

        if (isCapacitor)
        {
            session.IsCapacitor = true;
            session.DeviceType = DeviceType.Mobile;
        }
        else
        {
            session.IsCapacitor = false;
            session.DeviceType = !string.IsNullOrEmpty(request.DeviceType) ? request.DeviceType : DeviceType.Desktop;
        }

        if (!string.IsNullOrWhiteSpace(request.DeviceId))
        {
            var incomingDeviceId = request.DeviceId.Trim();
            if (string.IsNullOrEmpty(session.DeviceId)
                || (session.DeviceId.StartsWith("dev_", StringComparison.OrdinalIgnoreCase) && !incomingDeviceId.StartsWith("dev_", StringComparison.OrdinalIgnoreCase)))
            {
                session.DeviceId = incomingDeviceId;
            }
        
        }

        if (!string.IsNullOrEmpty(request.DeviceName))
            session.DeviceName = request.DeviceName;



        _sessions.Save(session);



        // Clean up stale push subscriptions from old sessions on the same device.
        // With stable device IDs (ANDROID_ID / iOS Keychain UUID), matching by deviceId
        // reliably identifies the same physical device across reinstalls.
        if (!string.IsNullOrEmpty(session.DeviceId))
        {
            var staleSessions = _sessions.GetPushEnabledByEmployeeId(userId)
                .Where(s => s.Id != session.Id
                    && s.DeviceId == session.DeviceId)
                .ToList();

            foreach (var stale in staleSessions)
            {
                _logger?.LogDebug("[Push/Subscribe] Cleaning stale push on session {SessionId} (same deviceId: {DeviceId})", stale.Id, session.DeviceId);
                _sessions.ClearPushFields(stale);
            }
        }

        return Ok(new PushSubscribeResponse("Subscribed successfully", session.Id, true));
    }

    /// <summary>
    /// Unsubscribe from push notifications.
    /// </summary>
    [HttpPost("unsubscribe")]
    [HttpDelete("unsubscribe")]
    public IActionResult Unsubscribe([FromBody] UnsubscribeRequest? request)
    {
        var sessionIdClaim = User?.FindFirst("SessionId")?.Value;
        if (string.IsNullOrEmpty(request?.Endpoint) && string.IsNullOrEmpty(sessionIdClaim))
        {
            return BadRequestError("Endpoint is required");
        }

        var (userId, authError) = ResolveAuthorizedUserId(allowSuspended: false);
        if (authError != null)
        {
            return authError;
        }

        // Security: Only allow unsubscribing sessions owned by the current user
        DeviceSession? session = null;
        if (!string.IsNullOrEmpty(request?.Endpoint))
        {
            var byEndpoint = _sessions.GetByPushEndpoint(request.Endpoint);
            if (byEndpoint != null && byEndpoint.EmployeeId == userId)
            {
                session = byEndpoint;
            }
        }

        DeviceSession? activeSession = null;
        if (!string.IsNullOrEmpty(sessionIdClaim))
        {
            var candidate = _sessions.GetById(sessionIdClaim);
            if (candidate != null && candidate.EmployeeId == userId && candidate.RevokedAt == null && candidate.ExpiresAt > DateTime.UtcNow)
            {
                activeSession = candidate;
            }
        }

        if (session == null && activeSession == null)
        {
            // Don't reveal whether the subscription exists or belongs to someone else
            return Ok(new PushMessageResponse("No subscription found"));
        }

        if (session != null)
        {
            _sessions.ClearPushFields(session, explicitlyDisabled: true);
        }

        if (activeSession != null && activeSession.Id != session?.Id)
        {
            _sessions.ClearPushFields(activeSession, explicitlyDisabled: true);
        }

        return Ok(new PushMessageResponse("Unsubscribed successfully"));
    }

    /// <summary>
    /// Get current user's subscription status.
    /// </summary>
    [HttpGet("status")]
    public IActionResult GetStatus()
    {
        var (userId, authError) = ResolveAuthorizedUserId(allowSuspended: true);
        if (authError != null)
        {
            return authError;
        }

        var sessionsWithPush = _sessions.GetPushEnabledByEmployeeId(userId);
        var employee = _employees.GetById(userId);

        var nativeStatus = _licenseEligibility.GetNativePushStatus();

        return Ok(new PushStatusResponse(
            _webPush.IsConfigured,
            employee?.PushNotificationsEnabled ?? true,
            sessionsWithPush.Count,
            new NativePushStatusResponse(nativeStatus.IsAvailable, nativeStatus.Status ?? string.Empty, nativeStatus.Message ?? string.Empty)));
    }

    // --- Device Management ---

    private bool HasValidSessionVaultProof(DeviceSession session, string userId)
    {
        if (!VaultCookieProtector.TryResolveSessionVaultPassword(_dataProtection, Request, session, userId, out var password, out _, out _))
        {
            return false;
        }

        var employee = _employees.GetById(userId);
        return employee == null ||
               string.IsNullOrEmpty(employee.EncryptedPrivateKey) ||
               VaultCookieProtector.TryVerifyVaultPassword(_crypto, employee.Id, employee.EncryptedPrivateKey, password, out _);
    }

    private bool TryGetOwnedDevice(string id, out DeviceSession? session, out IActionResult? errorResult)
    {
        session = null;
        var (userId, authError) = ResolveAuthorizedUserId(allowSuspended: false);
        if (authError != null)
        {
            errorResult = authError;
            return false;
        }

        var found = _sessions.GetById(id);
        if (found == null || found.EmployeeId != userId)
        {
            errorResult = NotFoundError("Device not found");
            return false;
        }

        session = found;
        errorResult = null;
        return true;
    }

    /// <summary>
    /// Update a notification device (rename, enable/disable).
    /// </summary>
    [HttpPut("devices/{id}")]
    public IActionResult UpdateDevice(string id, [FromBody] UpdateDeviceRequest request)
    {
        if (!TryGetOwnedDevice(id, out var session, out var errorResult))
        {
            return errorResult!;
        }

        if (request.DeviceName != null)
            session!.DeviceName = request.DeviceName;

        if (request.DeviceType != null)
            session!.DeviceType = request.DeviceType;
        if (request.IsEnabled.HasValue)
        {
            session!.PushEnabled = request.IsEnabled.Value;
            session.PushExplicitlyDisabled = !request.IsEnabled.Value;
        }

        _sessions.Save(session!);
        return Ok(new PushMessageResponse("Device updated"));
    }

    /// <summary>
    /// Delete a specific notification device (clears push data, does not revoke the session).
    /// </summary>
    [HttpDelete("devices/{id}")]
    public IActionResult DeleteDevice(string id)
    {
        if (!TryGetOwnedDevice(id, out var session, out var errorResult))
        {
            return errorResult!;
        }

        _sessions.ClearPushFields(session!, explicitlyDisabled: true);
        return Ok(new PushMessageResponse("Device deleted"));
    }

    /// <summary>
    /// Send a test notification to a specific device.
    /// </summary>
    [HttpPost("devices/{id}/test")]
    public async Task<IActionResult> SendDeviceTestNotification(string id, [FromQuery] string category = "chat")
    {
        var (userId, authError) = ResolveAuthorizedUserId(allowSuspended: false);
        if (authError != null)
        {
            return authError;
        }

        var sender = _employees.GetById(userId);
        if (sender == null) return UnauthorizedError("Authentication required.", "UNAUTHORIZED");

        var icon = _pushTokenService?.GetAvatarUrl(userId) ?? $"/spokesapi/Media/Avatar/{userId}";

        try
        {
            var testResult = await _webPush.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest
            {
                SubscriptionId = id,
                UserId = userId,
                Title = "Test Notification",
                Body = $"Rich push notification test from {sender.FirstName}",
                Icon = icon,
                Category = category
            }, HttpContext.RequestAborted);
            return Ok(new PushMessageResponse(testResult.IsPayloadEncrypted
                ? "Test notification sent (Encrypted)"
                : "Test notification sent (Content-Free Wakeup - Re-enable Push to Encrypt)"));
        }
        catch (DomainException dex) when (!string.IsNullOrEmpty(dex.ErrorCode))
        {
            _systemLog?.LogError("Notifications", $"Test push failed for device {id}", $"{dex.ErrorCode}: {dex.Message}");
            return BadRequestError(dex.Message, dex.ErrorCode);
        }
        catch (PushServiceClientException wpe)
        {
            _systemLog?.LogError("Notifications", $"Test push failed for device {id}", $"WebPush Error: {wpe.Message} (Status: {wpe.StatusCode})");
            return BadRequestError($"WebPush Error: {wpe.Message} (Status: {wpe.StatusCode})");
        }
        catch (Exception ex)
        {
            _systemLog?.LogError("Notifications", $"Test push failed for device {id}", ex.Message);
            return BadRequestError(ex.Message);
        }
    }

    /// <summary>
    /// Get the total unread badge count for the current user.
    /// </summary>
    [HttpGet("unread-count")]
    public IActionResult GetUnreadCount()
    {
        var (userId, authError) = ResolveAuthorizedUserId(allowSuspended: true);
        if (authError != null)
        {
            return authError;
        }

        if (_routingService == null)
        {
            return StatusCodeError(StatusCodes.Status500InternalServerError, "Notification routing service not available.", "SERVICE_UNAVAILABLE");
        }

        var result = _routingService.GetBadgeBreakdown(userId);
        return Ok(result);
    }


    private (string UserId, IActionResult? Error) ResolveAuthorizedUserId(bool allowSuspended)
    {
        var employee = _userService.GetEmployee(User);
        if (employee == null || !employee.IsActive || employee.IsBanned)
        {
            return (string.Empty, UnauthorizedError("Authentication required.", "UNAUTHORIZED"));
        }

        if (!allowSuspended && employee.IsSuspended)
        {
            return (string.Empty, ForbiddenError("Account is in read-only mode.", "ACCOUNT_SUSPENDED"));
        }

        return (employee.Id, null);
    }
}

public class SubscribeRequest
{
    public string Endpoint { get; set; } = string.Empty;
    public string P256dh { get; set; } = string.Empty;
    public string Auth { get; set; } = string.Empty;
    public string? SubscriptionType { get; set; }
    public string? DeviceType { get; set; }
    public string? DeviceName { get; set; }
    public bool? IsCapacitor { get; set; }
    public string? PublicKey { get; set; }
    public string? DeviceId { get; set; }
}

public class UnsubscribeRequest
{
    public string Endpoint { get; set; } = string.Empty;
}

public class UpdateDeviceRequest
{
    public string? DeviceName { get; set; }
    public string? DeviceType { get; set; }
    public bool? IsEnabled { get; set; }
}

public record PushSubscribeResponse(string Message, string Id, bool isNativePushLicensed);

public record PushMessageResponse(string Message);

public record NativePushStatusResponse(
    [property: JsonPropertyName("isAvailable")] bool isAvailable,
    [property: JsonPropertyName("status")] string status,
    [property: JsonPropertyName("message")] string message);

public record PushStatusResponse(
    [property: JsonPropertyName("isConfigured")] bool isConfigured,
    [property: JsonPropertyName("enabled")] bool enabled,
    [property: JsonPropertyName("subscriptionCount")] int subscriptionCount,
    [property: JsonPropertyName("nativePush")] NativePushStatusResponse nativePush);
