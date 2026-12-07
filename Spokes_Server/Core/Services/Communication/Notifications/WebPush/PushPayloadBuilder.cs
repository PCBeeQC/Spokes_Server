using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Licensing;

namespace Spokes_Server.Core.Services.Communication.Notifications.WebPush;

public record PushRelayContext(
    CompanyProfile Profile,
    ServerConfig ServerConfig,
    string DefaultIcon,
    string? OriginUrl);

public class PushPayloadBuilder
{
    public const int CallTtlSeconds = 60;
    public const int CalendarTtlSeconds = 2 * 3600;
    public const int ClearNotificationTtlSeconds = 24 * 3600;
    public const int DefaultTtlSeconds = 7 * 24 * 3600;
    public const int MinRsaPublicKeyBits = 2048;
    public const int MaxUnifiedPushPayloadBytes = 3500;

    public static bool TryValidateRsaPublicKey(string? base64PublicKey, out RSA? rsa, out string? error)
    {
        rsa = null;
        error = null;

        if (string.IsNullOrWhiteSpace(base64PublicKey))
        {
            error = "Push encryption public key is required for NativeRelay subscriptions.";
            return false;
        }

        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(base64PublicKey.Trim());
        }
        catch (FormatException)
        {
            error = "Push encryption public key is not valid Base64.";
            return false;
        }

        RSA? candidate = null;
        try
        {
            candidate = RSA.Create();
            try
            {
                candidate.ImportSubjectPublicKeyInfo(keyBytes, out int bytesRead);
                if (bytesRead != keyBytes.Length)
                {
                    candidate.Dispose();
                    error = "Push encryption public key contains trailing bytes.";
                    return false;
                }
            }
            catch (CryptographicException)
            {
                candidate.Dispose();
                candidate = RSA.Create();
                candidate.ImportRSAPublicKey(keyBytes, out int bytesRead);
                if (bytesRead != keyBytes.Length)
                {
                    candidate.Dispose();
                    error = "Push encryption public key contains trailing bytes.";
                    return false;
                }
            }

            if (candidate.KeySize < MinRsaPublicKeyBits)
            {
                candidate.Dispose();
                error = $"Push encryption RSA key must be at least {MinRsaPublicKeyBits} bits.";
                return false;
            }

            rsa = candidate;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            candidate?.Dispose();
            error = "Push encryption public key is not a valid RSA SubjectPublicKeyInfo or RSAPublicKey.";
            return false;
        }
    }

    public static bool IsValidRsaPublicKey(string? base64PublicKey)
    {
        if (!TryValidateRsaPublicKey(base64PublicKey, out var rsa, out _))
            return false;

        rsa?.Dispose();
        return true;
    }

    public virtual string GetEffectiveServerName(PushNotificationRequest request, CompanyProfile profile)
    {
        return !string.IsNullOrWhiteSpace(request.ServerName)
            ? request.ServerName
            : (!string.IsNullOrWhiteSpace(profile?.CompanyName) ? profile.CompanyName : "Spokes");
    }

    public virtual string? GetEffectiveThreadId(PushNotificationRequest request)
    {
        return !string.IsNullOrWhiteSpace(request.ThreadId)
            ? request.ThreadId
            : (!string.IsNullOrWhiteSpace(request.Tag) ? request.Tag : null);
    }

    public virtual string? GetEffectiveSound(PushNotificationRequest request)
    {
        if (request.IsSilent) return null;
        return request.Sound 
            ?? NotificationCategoryRegistry.GetCategory(request.Category)?.DefaultSoundFileName 
            ?? (request.Category == "chat" ? "spokesnotif1.wav" : "default");
    }

    public virtual int GetEffectiveTtlSeconds(PushNotificationRequest request)
    {
        if (request.TtlSeconds.HasValue)
        {
            return Math.Clamp(request.TtlSeconds.Value, 0, DefaultTtlSeconds);
        }

        if (string.Equals(request.Category, "call", StringComparison.OrdinalIgnoreCase))
        {
            return CallTtlSeconds;
        }

        if (string.Equals(request.Category, "calendar", StringComparison.OrdinalIgnoreCase))
        {
            return CalendarTtlSeconds;
        }

        if (string.Equals(request.Category, "clear_notification", StringComparison.OrdinalIgnoreCase))
        {
            return ClearNotificationTtlSeconds;
        }

        return DefaultTtlSeconds;
    }

    /// <summary>
    /// Computes an RFC 8030 §5.4 compliant Topic header (&lt;= 32 URL-safe base64 chars)
    /// so WebPush servers collapse undelivered notifications within the same category and thread.
    /// </summary>
    public virtual string? GetWebPushTopic(PushNotificationRequest request)
    {
        var effectiveThreadId = GetEffectiveThreadId(request);
        if (string.IsNullOrWhiteSpace(effectiveThreadId))
        {
            return null;
        }

        var category = string.IsNullOrWhiteSpace(request.Category) ? "chat" : request.Category.ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{category}:{effectiveThreadId}"));
        // 24 bytes encodes to exact 32 base64url characters without padding
        return WebEncoders.Base64UrlEncode(hash.AsSpan(0, 24));
    }

    private static DateTime NormalizeUtc(DateTime value)
    {
        if (value == default)
        {
            return DateTime.UtcNow;
        }

        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    public virtual string BuildWebPushPayloadJson(PushNotificationRequest request, CompanyProfile profile, string defaultIcon)
    {
        var effectiveServerName = GetEffectiveServerName(request, profile);
        var effectiveThreadId = GetEffectiveThreadId(request);
        var effectiveSound = GetEffectiveSound(request);
        var sentAtUtc = NormalizeUtc(request.SentAtUtc);

        var payload = new
        {
            title = request.Title,
            body = request.Body,
            icon = request.Icon ?? defaultIcon,
            badge = defaultIcon,
            tag = request.Tag,
            category = request.Category,
            actions = request.Actions,
            isSilent = request.IsSilent,
            sound = effectiveSound,
            data = new
            {
                url = request.Url ?? (request.Category == "calendar" ? "/planning/calendar" : "/chat"),
                category = request.Category,
                threadId = effectiveThreadId,
                serverName = effectiveServerName,
                channelName = request.ChannelName,
                isGroupChat = request.IsGroupChat,
                sentAtUtc = sentAtUtc
            }
        };

        return JsonSerializer.Serialize(payload);
    }

    public virtual string BuildUnifiedPushPayloadJson(
        PushNotificationRequest request,
        PushRelayContext context)
    {
        var effectiveThreadId = GetEffectiveThreadId(request);
        if (IsClearNotificationCategory(request.Category))
        {
            return JsonSerializer.Serialize(new
            {
                Category = request.Category,
                ThreadId = effectiveThreadId,
                OriginUrl = context.OriginUrl
            });
        }

        var nativePayload = BuildNativeNotificationPayload(request, context);
        var json = JsonSerializer.Serialize(nativePayload);

        if (Encoding.UTF8.GetByteCount(json) <= MaxUnifiedPushPayloadBytes)
        {
            return json;
        }

        // Enforce RFC 8291 WebPush payload size ceiling by truncating Body safely
        var overflowBytes = Encoding.UTF8.GetByteCount(json) - MaxUnifiedPushPayloadBytes;
        var currentBody = nativePayload.Body ?? string.Empty;
        if (!string.IsNullOrEmpty(currentBody))
        {
            var bodyBytes = Encoding.UTF8.GetByteCount(currentBody);
            var targetBodyBytes = Math.Max(0, bodyBytes - overflowBytes - 16);
            nativePayload = nativePayload with { Body = TruncateUtf8WithEllipsis(currentBody, targetBodyBytes) };
            json = JsonSerializer.Serialize(nativePayload);
        }

        return json;
    }

    public virtual RelayPushPayload BuildRelayPayload(
        PushNotificationRequest request,
        DeviceSession sub,
        PushRelayContext context)
    {
        var effectiveServerName = GetEffectiveServerName(request, context.Profile);
        var effectiveThreadId = GetEffectiveThreadId(request);
        var effectiveSound = GetEffectiveSound(request);

        var payload = CreateBaseRelayPayload(request, sub, context, effectiveServerName, effectiveThreadId, effectiveSound);
        payload.TtlSeconds = GetEffectiveTtlSeconds(request);

        bool isClearNotification = IsClearNotificationCategory(request.Category);

        if (isClearNotification)
        {
            payload.Title = string.Empty;
            payload.Body = string.Empty;
            payload.ServerName = null;
            payload.ChannelName = null;
            payload.OriginUrl = null;
            payload.ServerIconUrl = null;
            payload.SentAtUtc = null;
        }
        else if (TryValidateRsaPublicKey(sub.PushPublicKey, out var rsaKey, out _))
        {
            using (rsaKey)
            {
                var innerPayload = BuildNativeNotificationPayload(request, context);
                var innerPayloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(innerPayload));
                var (encryptedKey, nonce, ciphertext, tag) = EncryptInnerPayload(innerPayloadBytes, rsaKey!);

                payload.IsEncrypted = true;
                payload.EncryptedKey = encryptedKey;
                payload.Nonce = nonce;
                payload.Ciphertext = ciphertext;
                payload.Tag = tag;

                // Clear sensitive metadata from outer envelope so relay and APNs/FCM cannot read them
                payload.ServerName = null;
                payload.ChannelName = null;
                payload.OriginUrl = null;
                payload.ServerIconUrl = null;
                payload.SentAtUtc = null;
            }
        }
        else
        {
            // Content-free wakeup fallback for legacy sessions without a valid RSA-2048+ public key (NV-8)
            payload.IsEncrypted = false;
            payload.Title = string.Equals(request.Category, NotificationCategories.Call, StringComparison.OrdinalIgnoreCase)
                ? "Incoming call"
                : "New notification";
            payload.Body = "Open Spokes to view.";
            payload.Url = null;
            payload.ImageUrl = null;
            payload.ThreadId = null;
            payload.IsGroupChat = false;
            payload.ServerName = null;
            payload.ChannelName = null;
            payload.OriginUrl = null;
            payload.ServerIconUrl = null;
            payload.SentAtUtc = null;
        }

        return payload;
    }

    private static bool IsClearNotificationCategory(string? category) =>
        string.Equals(category, "clear_notification", StringComparison.OrdinalIgnoreCase)
        || string.Equals(category, "clear_call_notification", StringComparison.OrdinalIgnoreCase);

    private NativeNotificationPayload BuildNativeNotificationPayload(
        PushNotificationRequest request,
        PushRelayContext context)
    {
        var effectiveServerName = GetEffectiveServerName(request, context.Profile);
        var effectiveThreadId = GetEffectiveThreadId(request);
        var effectiveSound = GetEffectiveSound(request);
        var sentAtUtc = NormalizeUtc(request.SentAtUtc);

        string? absoluteImageUrl = null;
        if (!string.IsNullOrEmpty(request.Icon))
        {
            // Explicitly require http/https: on Linux/POSIX, Uri.TryCreate("/path", UriKind.Absolute, ...)
            // returns true with scheme "file", which would skip prepending context.OriginUrl.
            bool isHttpAbsolute = Uri.TryCreate(request.Icon, UriKind.Absolute, out var iconUri)
                && (iconUri.Scheme == Uri.UriSchemeHttp || iconUri.Scheme == Uri.UriSchemeHttps);
            absoluteImageUrl = isHttpAbsolute
                ? request.Icon
                : (!string.IsNullOrEmpty(context.OriginUrl) ? $"{context.OriginUrl}{request.Icon}" : null);
        }

        string? serverIconUrl = !string.IsNullOrEmpty(context.OriginUrl)
            ? $"{context.OriginUrl}{context.DefaultIcon}"
            : context.DefaultIcon;

        return new NativeNotificationPayload(
            Title: request.Title,
            Body: request.Body,
            Url: request.Url ?? (request.Category == "calendar" ? "/planning/calendar" : "/chat"),
            Category: request.Category,
            ImageUrl: absoluteImageUrl,
            OriginUrl: context.OriginUrl,
            ThreadId: effectiveThreadId,
            ServerName: effectiveServerName,
            ChannelName: request.ChannelName,
            IsGroupChat: request.IsGroupChat,
            ServerIconUrl: serverIconUrl,
            Badge: request.Badge,
            IsSilent: request.IsSilent,
            Sound: effectiveSound,
            SentAtUtc: sentAtUtc);
    }

    private static string TruncateUtf8WithEllipsis(string value, int maxBytes)
    {
        const string ellipsis = "...";
        if (maxBytes <= ellipsis.Length)
        {
            return string.Empty;
        }

        int budget = maxBytes - ellipsis.Length;
        var sb = new StringBuilder();
        int usedBytes = 0;
        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(value);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            int elementBytes = Encoding.UTF8.GetByteCount(element);
            if (usedBytes + elementBytes > budget)
            {
                break;
            }
            sb.Append(element);
            usedBytes += elementBytes;
        }

        return sb.Append(ellipsis).ToString();
    }

    private sealed record NativeNotificationPayload(
        string Title,
        string Body,
        string Url,
        string? Category,
        string? ImageUrl,
        string? OriginUrl,
        string? ThreadId,
        string ServerName,
        string? ChannelName,
        bool IsGroupChat,
        string? ServerIconUrl,
        int? Badge,
        bool IsSilent,
        string? Sound,
        DateTime SentAtUtc);

    private static RelayPushPayload CreateBaseRelayPayload(
        PushNotificationRequest request,
        DeviceSession sub,
        PushRelayContext context,
        string effectiveServerName,
        string? effectiveThreadId,
        string? effectiveSound)
    {
        return new RelayPushPayload
        {
            Token = sub.PushEndpoint ?? string.Empty,
            Category = request.Category,
            Sound = effectiveSound,
            ServerId = context.ServerConfig.DatabaseCreationId,
            ServerFingerprint = RelayTrialTicketService.ComputeFingerprint(context.ServerConfig.ServerMasterRsaPublicKey),
            TrialTicket = RelayTrialTicketService.GetTicketForCurrentKey(context.ServerConfig),
            LicensePayload = context.Profile.LicensePayload,
            ThreadId = effectiveThreadId,
            ServerName = effectiveServerName,
            ChannelName = request.ChannelName,
            IsGroupChat = request.IsGroupChat,
            ServerIconUrl = context.OriginUrl != null ? $"{context.OriginUrl}{context.DefaultIcon}" : context.DefaultIcon,
            Badge = request.Badge,
            IsSilent = request.IsSilent,
            OriginUrl = context.OriginUrl
        };
    }

    private static (string EncryptedKey, string Nonce, string Ciphertext, string Tag) EncryptInnerPayload(
        byte[] innerPayloadBytes,
        RSA rsa)
    {
        var aesKey = new byte[32];
        RandomNumberGenerator.Fill(aesKey);
        using var aesGcm = new AesGcm(aesKey, 16);

        var nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = new byte[innerPayloadBytes.Length];
        var authTag = new byte[16];

        aesGcm.Encrypt(nonce, innerPayloadBytes, ciphertext, authTag);

        var encryptedKey = rsa.Encrypt(aesKey, RSAEncryptionPadding.OaepSHA1);

        return (
            Convert.ToBase64String(encryptedKey),
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(ciphertext),
            Convert.ToBase64String(authTag)
        );
    }
}
