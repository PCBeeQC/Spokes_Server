using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Exceptions;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Logging;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;

namespace Spokes_Server.Core.Services.Communication.Notifications.WebPush;

/// <summary>
/// Service for sending Web Push notifications to users' browsers and mobile devices.
/// Uses VAPID for authentication and coordinates with NativeRelayDispatcher and PushPayloadBuilder.
/// Reads VAPID keys from CompanyProfile and supports device-tier-aware routing based on user presence.
/// </summary>
public class WebPushService : IWebPushService
{
    private readonly DeviceSessionRepository _sessions;
    private readonly EmployeeRepository _employees;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly ServerConfigRepository _serverConfigs;
    private readonly IPushDecisionService _presenceState;
    private readonly NotificationQueueService _notificationQueue;
    private readonly ILogger<WebPushService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISystemLogService _systemLog;
    private readonly LicenseValidationService _licenseValidation;

    private readonly PushTokenService _pushTokenService;
    private readonly PushPayloadBuilder _payloadBuilder;
    private readonly NativeRelayDispatcher _relayDispatcher;

    [ActivatorUtilitiesConstructor]
    public WebPushService(
        CoreContext coreContext,
        HrContext hrContext,
        IPushDecisionService presenceState,
        NotificationQueueService notificationQueue,
        ILogger<WebPushService> logger,
        IHttpClientFactory httpClientFactory,
        ISystemLogService systemLog,
        LicenseValidationService licenseValidation,
        PushTokenService? pushTokenService = null,
        PushPayloadBuilder? payloadBuilder = null,
        NativeRelayDispatcher? relayDispatcher = null,
        Microsoft.Extensions.Options.IOptions<Spokes_Server.Core.Configuration.SpokesOptions>? spokesOptions = null,
        IDataProtectionProvider? dataProtection = null)
    {
        ArgumentNullException.ThrowIfNull(coreContext);
        ArgumentNullException.ThrowIfNull(hrContext);

        _sessions = coreContext.DeviceSessions;
        _employees = hrContext.Employees;
        _companyProfile = coreContext.CompanyProfile;
        _systemConfigs = coreContext.SystemConfigs;
        _serverConfigs = coreContext.ServerConfigs;
        _presenceState = presenceState;
        _notificationQueue = notificationQueue;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _systemLog = systemLog;
        _licenseValidation = licenseValidation;
        _pushTokenService = pushTokenService ?? new PushTokenService(dataProtection ?? new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        _payloadBuilder = payloadBuilder ?? new PushPayloadBuilder();
        _relayDispatcher = relayDispatcher ?? new NativeRelayDispatcher(
            new SpokesRelayClient(httpClientFactory, spokesOptions, trialTicketService: new RelayTrialTicketService(coreContext.ServerConfigs)),
            coreContext.DeviceSessions,
            systemLog);
    }

    public string GetVapidPublicKey()
        => _companyProfile.Get()?.VapidPublicKey ?? string.Empty;

    public bool IsConfigured
    {
        get
        {
            var profile = _companyProfile.Get();
            return !string.IsNullOrEmpty(profile?.VapidPublicKey) &&
                   !string.IsNullOrEmpty(profile?.VapidPrivateKey);
        }
    }

    public Task SendNotificationAsync(PushNotificationRequest request) =>
        SendNotificationAsync(request, CancellationToken.None);

    public async Task SendNotificationAsync(PushNotificationRequest request, CancellationToken cancellationToken)
    {
        var profile = _companyProfile.Get();
        if (profile == null || string.IsNullOrEmpty(profile.VapidPublicKey) || string.IsNullOrEmpty(profile.VapidPrivateKey))
        {
            _logger.LogDebug("Push notifications not configured, skipping send");
            return;
        }

        var employee = _employees.GetById(request.UserId);
        if (!CanReceivePush(employee, request.Category))
        {
            _logger.LogDebug("User {UserId} is ineligible for push notifications (category={Category})", request.UserId, request.Category);
            return;
        }

        if (!_notificationQueue.IsWithinSchedule(employee!))
        {
            _notificationQueue.Enqueue(new QueuedNotification(request));
            _logger.LogDebug("User {UserId} outside schedule, notification queued", request.UserId);
            return;
        }

        await SendPushToSubscriptionsAsync(request, profile, cancellationToken);
    }

    public Task SendClearNotificationAsync(string userId, string threadId) =>
        SendClearNotificationAsync(userId, threadId, CancellationToken.None);

    public async Task SendClearNotificationAsync(string userId, string threadId, CancellationToken cancellationToken)
    {
        var profile = _companyProfile.Get();
        if (profile == null || string.IsNullOrEmpty(profile.VapidPublicKey) || string.IsNullOrEmpty(profile.VapidPrivateKey))
            return;

        var employee = _employees.GetById(userId);
        if (!CanReceivePush(employee, "clear_notification"))
            return;

        await SendPushToSubscriptionsAsync(new PushNotificationRequest
        {
            UserId = userId,
            Title = "",
            Body = "",
            Tier = PresenceTier.All,
            Category = "clear_notification",
            ThreadId = threadId
        }, profile, cancellationToken);
    }

    public Task SendNotificationDirectAsync(PushNotificationRequest request) =>
        SendNotificationDirectAsync(request, CancellationToken.None);

    public async Task SendNotificationDirectAsync(PushNotificationRequest request, CancellationToken cancellationToken)
    {
        var profile = _companyProfile.Get();
        if (profile == null || string.IsNullOrEmpty(profile.VapidPublicKey) || string.IsNullOrEmpty(profile.VapidPrivateKey))
            return;

        var employee = _employees.GetById(request.UserId);
        if (!CanReceivePush(employee, request.Category))
            return;

        await SendPushToSubscriptionsAsync(request, profile, cancellationToken);
    }

    private static bool CanReceivePush(Spokes_Server.Core.Models.HR.Employee? employee, string? category)
    {
        if (employee == null || !employee.IsActive || employee.IsBanned || !employee.PushNotificationsEnabled)
            return false;

        if (string.Equals(category, NotificationCategories.Calendar, StringComparison.OrdinalIgnoreCase)
            && !Spokes_Server.Core.Services.HR.CalendarService.HasCalendarViewAccess(employee)
            && !Spokes_Server.Core.Services.HR.CalendarService.HasCalendarAdminOverride(employee))
        {
            return false;
        }

        return true;
    }

    private List<DeviceSession> GetSubscriptionsForTier(string userId, PresenceTier? tier)
    {
        if (tier == PresenceTier.DesktopOnly)
        {
            var subs = _sessions.GetPushEnabledByEmployeeId(userId, DeviceType.Desktop);
            _logger.LogDebug("Sending desktop-only push to {Count} subscriptions for user {UserId}", subs.Count, userId);
            return subs;
        }

        if (tier == PresenceTier.MobileOnly)
        {
            var subs = _sessions.GetPushEnabledByEmployeeId(userId, DeviceType.Mobile);
            _logger.LogDebug("Sending mobile-only push to {Count} subscriptions for user {UserId}", subs.Count, userId);
            return subs;
        }

        var allSubs = _sessions.GetPushEnabledByEmployeeId(userId);
        _logger.LogDebug("Sending push to all {Count} enabled subscriptions for user {UserId}", allSubs.Count, userId);
        return allSubs;
    }

    private async Task SendPushToSubscriptionsAsync(PushNotificationRequest request, CompanyProfile profile, CancellationToken cancellationToken = default)
    {
        var subscriptions = GetSubscriptionsForTier(request.UserId, request.Tier);
        if (request.ExcludedSessionIds is { Count: > 0 })
        {
            var excludedSet = request.ExcludedSessionIds as ISet<string>
                ?? new HashSet<string>(request.ExcludedSessionIds, StringComparer.Ordinal);
            subscriptions = subscriptions.Where(s => !excludedSet.Contains(s.Id)).ToList();
        }
        if (!subscriptions.Any())
        {
            _logger.LogDebug("No matching push subscriptions found for user {UserId}", request.UserId);
            return;
        }

        var defaultIcon = _pushTokenService.GetDefaultIconUrl(request.UserId);
        var payloadJson = _payloadBuilder.BuildWebPushPayloadJson(request, profile, defaultIcon);

        var pushClient = new PushServiceClient(_httpClientFactory.CreateClient("WebPush"));
        var vapidAuth = new VapidAuthentication(profile.VapidPublicKey, profile.VapidPrivateKey)
        {
            Subject = profile.VapidSubject
        };

        var serverConfig = _serverConfigs.GetOrCreateGlobalConfig();
        var nativePushStatus = GetNativePushStatus();
        bool isNativeRelayBlocked = !nativePushStatus.IsAvailable;

        var rawPublicUrl = _systemConfigs.Get().ServerPublicUrl;
        string? originUrl = string.IsNullOrWhiteSpace(rawPublicUrl) ? null : rawPublicUrl.TrimEnd('/');
        bool isUserInVoiceCall = _presenceState?.IsUserInVoiceCall(request.UserId) == true &&
            !string.Equals(request.Category, NotificationCategories.Call, StringComparison.OrdinalIgnoreCase);

        var pushTasks = subscriptions.Select(async sub =>
        {
            try
            {
                if ((string.Equals(request.Category, "clear_notification", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(request.Category, "clear_call_notification", StringComparison.OrdinalIgnoreCase))
                    && sub.PushSubscriptionType == PushSubscriptionType.WebPush)
                {
                    _logger.LogDebug("Skipping {Category} for WebPush subscription {SubscriptionId} ({DeviceType}) as browser clients do not support silent data pushes", request.Category, sub.Id, sub.DeviceType);
                    return;
                }

                // Check device vault authorization for encrypted messages and voice call sound suppression on mobile
                var effectiveBody = request.GetEffectiveBodyForDevice(sub.HasVaultCookie);
                bool silenceForMobileVoiceCall = isUserInVoiceCall &&
                    string.Equals(sub.DeviceType, DeviceType.Mobile, StringComparison.OrdinalIgnoreCase);
                bool effectiveIsSilent = request.IsSilent || silenceForMobileVoiceCall;
                string? effectiveSound = silenceForMobileVoiceCall ? null : request.Sound;

                var deviceRequest = (request.Body == effectiveBody && request.IsSilent == effectiveIsSilent && request.Sound == effectiveSound)
                    ? request
                    : new PushNotificationRequest
                    {
                        UserId = request.UserId,
                        Title = request.Title,
                        Body = effectiveBody,
                        Url = request.Url,
                        Icon = request.Icon,
                        Tier = request.Tier,
                        ExcludedSessionIds = request.ExcludedSessionIds,
                        Tag = request.Tag,
                        Actions = request.Actions,
                        Category = request.Category,
                        ThreadId = request.ThreadId,
                        ServerName = request.ServerName,
                        ChannelName = request.ChannelName,
                        IsGroupChat = request.IsGroupChat,
                        Badge = request.Badge,
                        IsSilent = effectiveIsSilent,
                        Sound = effectiveSound,
                        SentAtUtc = request.SentAtUtc,
                        TtlSeconds = request.TtlSeconds,
                        IsEncrypted = request.IsEncrypted,
                        MaskedBody = request.MaskedBody
                    };

                if (sub.PushSubscriptionType == PushSubscriptionType.NativeRelay)
                {
                    if (isNativeRelayBlocked)
                    {
                        _logger.LogDebug("Skipping NativeRelay push for {SubscriptionId} because local license status is {Status}.", sub.Id, nativePushStatus.Status);
                        return;
                    }

                    var relayContext = new PushRelayContext(profile, serverConfig, defaultIcon, originUrl);
                    var relayPayload = _payloadBuilder.BuildRelayPayload(deviceRequest, sub, relayContext);
                    await _relayDispatcher.DispatchRelayPushAsync(relayPayload, sub, cancellationToken);
                }
                else if (sub.PushSubscriptionType == PushSubscriptionType.UnifiedPush)
                {
                    if (!SafeExternalHttpHandler.IsSafeExternalUrl(sub.PushEndpoint, requireHttps: true))
                    {
                        _logger.LogWarning("Skipping UnifiedPush delivery to unsafe endpoint on subscription {SubscriptionId}", sub.Id);
                        return;
                    }

                    var relayContext = new PushRelayContext(profile, serverConfig, defaultIcon, originUrl);
                    var upPayloadJson = _payloadBuilder.BuildUnifiedPushPayloadJson(deviceRequest, relayContext);
                    await SendWebPushDeliveryAsync(pushClient, vapidAuth, sub, upPayloadJson, deviceRequest, cancellationToken);
                    _logger.LogDebug("UnifiedPush notification sent to subscription {SubscriptionId} ({DeviceType})",
                        sub.Id, sub.DeviceType);
                }
                else
                {
                    if (!SafeExternalHttpHandler.IsSafeExternalUrl(sub.PushEndpoint, requireHttps: true))
                    {
                        _logger.LogWarning("Skipping WebPush delivery to unsafe endpoint on subscription {SubscriptionId}", sub.Id);
                        return;
                    }

                    var devicePayloadJson = (deviceRequest == request)
                        ? payloadJson
                        : _payloadBuilder.BuildWebPushPayloadJson(deviceRequest, profile, defaultIcon);
                    await SendWebPushDeliveryAsync(pushClient, vapidAuth, sub, devicePayloadJson, deviceRequest, cancellationToken);
                    _logger.LogDebug("Push notification sent to subscription {SubscriptionId} ({DeviceType})",
                        sub.Id, sub.DeviceType);
                }
            }
            catch (PushServiceClientException ex) when (ex.StatusCode == HttpStatusCode.Gone ||
                                                       ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogInformation("Removing expired push subscription {SubscriptionId}", sub.Id);
                _sessions.ClearPushFields(sub);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send push notification to subscription {SubscriptionId}", sub.Id);
                _systemLog.LogError("Notifications", $"Failed to send push notification to {sub.DeviceType}", ex.ToString());
            }
        });

        await Task.WhenAll(pushTasks);
    }

    public async Task<TestNotificationResult> SendDeviceTestNotificationAsync(DeviceTestNotificationRequest request, CancellationToken cancellationToken = default)
    {
        var profile = _companyProfile.Get();
        if (profile == null || string.IsNullOrEmpty(profile.VapidPublicKey) || string.IsNullOrEmpty(profile.VapidPrivateKey))
            throw new DomainException("VAPID keys not configured on server.", "VAPID_NOT_CONFIGURED");

        var sub = _sessions.GetById(request.SubscriptionId);
        if (sub == null || !sub.HasPush || sub.EmployeeId != request.UserId)
            throw new DomainException("Subscription not found or not owned by user.", "SUBSCRIPTION_NOT_FOUND");

        var defaultIcon = _pushTokenService.GetDefaultIconUrl(request.UserId);
        var employee = _employees.GetById(request.UserId);
        var userSoundChoice = employee?.GetNotificationSound(request.Category);
        var pushSound = NotificationSoundCatalog.GetEffectivePushSound(request.Category, userSoundChoice);

        var testRequest = new PushNotificationRequest
        {
            UserId = request.UserId,
            Title = request.Title,
            Body = request.Body,
            Icon = request.Icon ?? defaultIcon,
            Tag = "test-push",
            Actions = [new { action = "open", title = "Open App" }],
            Category = request.Category,
            Sound = pushSound,
            Url = "/"
        };

        var rawPublicUrl = _systemConfigs.Get().ServerPublicUrl;
        string? originUrl = string.IsNullOrWhiteSpace(rawPublicUrl) ? null : rawPublicUrl.TrimEnd('/');

        if (sub.PushSubscriptionType == PushSubscriptionType.NativeRelay)
        {
            var nativePushStatus = GetNativePushStatus();
            if (!nativePushStatus.IsAvailable)
            {
                var message = $"Cannot send test notification: {nativePushStatus.Message}";
                if (nativePushStatus.Status != nameof(LicenseStatus.Expired))
                {
                    throw new DomainException(message, "LICENSE_INVALID");
                }
                throw new LicenseExpiredException(message, string.IsNullOrEmpty(profile.LicensePayload) ? "TRIAL_EXPIRED" : "LICENSE_EXPIRED");
            }

            var serverConfig = _serverConfigs.GetOrCreateGlobalConfig();
            var relayContext = new PushRelayContext(profile, serverConfig, defaultIcon, originUrl);
            var relayPayload = _payloadBuilder.BuildRelayPayload(testRequest, sub, relayContext);
            await _relayDispatcher.DispatchRelayPushOrThrowAsync(relayPayload, sub, cancellationToken);
            bool isPayloadEncrypted = relayPayload.IsEncrypted;
            return TestNotificationResult.Success(isPayloadEncrypted);
        }
        else if (sub.PushSubscriptionType == PushSubscriptionType.UnifiedPush)
        {
            if (!SafeExternalHttpHandler.IsSafeExternalUrl(sub.PushEndpoint, requireHttps: true))
            {
                throw new DomainException("Invalid push endpoint URL. Only public HTTPS push endpoints are allowed.", "INVALID_ENDPOINT");
            }

            var serverConfig = _serverConfigs.GetOrCreateGlobalConfig();
            var relayContext = new PushRelayContext(profile, serverConfig, defaultIcon, originUrl);
            var payloadJson = _payloadBuilder.BuildUnifiedPushPayloadJson(testRequest, relayContext);
            var pushClient = new PushServiceClient(_httpClientFactory.CreateClient("WebPush"));
            var vapidAuth = new VapidAuthentication(profile.VapidPublicKey, profile.VapidPrivateKey)
            {
                Subject = profile.VapidSubject
            };

            await SendWebPushDeliveryAsync(pushClient, vapidAuth, sub, payloadJson, testRequest, cancellationToken);
            return TestNotificationResult.Success(isPayloadEncrypted: true);
        }
        else
        {
            if (!SafeExternalHttpHandler.IsSafeExternalUrl(sub.PushEndpoint, requireHttps: true))
            {
                throw new DomainException("Invalid push endpoint URL. Only public HTTPS push endpoints are allowed.", "INVALID_ENDPOINT");
            }

            var payloadJson = _payloadBuilder.BuildWebPushPayloadJson(testRequest, profile, defaultIcon);
            var pushClient = new PushServiceClient(_httpClientFactory.CreateClient("WebPush"));
            var vapidAuth = new VapidAuthentication(profile.VapidPublicKey, profile.VapidPrivateKey)
            {
                Subject = profile.VapidSubject
            };

            await SendWebPushDeliveryAsync(pushClient, vapidAuth, sub, payloadJson, testRequest, cancellationToken);
            return TestNotificationResult.Success(isPayloadEncrypted: false);
        }
    }

    private Task SendWebPushDeliveryAsync(
        PushServiceClient pushClient,
        VapidAuthentication vapidAuth,
        DeviceSession sub,
        string payloadJson,
        PushNotificationRequest request,
        CancellationToken cancellationToken)
    {
        var pushSubscription = new PushSubscription
        {
            Endpoint = sub.PushEndpoint,
            Keys = new Dictionary<string, string>
            {
                ["p256dh"] = sub.PushP256dh,
                ["auth"] = sub.PushAuth
            }
        };
        var message = new PushMessage(payloadJson)
        {
            Urgency = PushMessageUrgency.High,
            TimeToLive = _payloadBuilder.GetEffectiveTtlSeconds(request),
            Topic = _payloadBuilder.GetWebPushTopic(request)
        };
        return pushClient.RequestPushMessageDeliveryAsync(pushSubscription, message, vapidAuth, cancellationToken);
    }

    public bool IsNativePushAllowed() => GetNativePushStatus().IsAvailable;

    public NativePushAvailability GetNativePushStatus() =>
        PushLicenseEligibilityService.EvaluateNativePushStatus(_companyProfile, _serverConfigs, _licenseValidation);

    public static (string publicKey, string privateKey) GenerateVapidKeys()
    {
        using var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var ecParams = ecdsa.ExportParameters(includePrivateParameters: true);

        var publicKeyBytes = new byte[65];
        publicKeyBytes[0] = 0x04;
        Buffer.BlockCopy(ecParams.Q.X!, 0, publicKeyBytes, 1, 32);
        Buffer.BlockCopy(ecParams.Q.Y!, 0, publicKeyBytes, 33, 32);

        var privateKeyBytes = ecParams.D!;

        return (
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(publicKeyBytes),
            Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(privateKeyBytes)
        );
    }
}
