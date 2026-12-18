namespace Spokes_Server.Core.Models.Core;

using System.Text.Json.Serialization;
using Spokes_Server.Core.Data;

/// <summary>
/// Represents a persistent device session (Refresh Token) for an Employee.
/// </summary>
public class DeviceSession : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is DeviceSession other && Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();

    /// <summary>
    /// The persistent ID of the physical device/browser installation.
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>
    /// The ID of the employee this session belongs to.
    /// </summary>
    public string EmployeeId { get; set; } = string.Empty;

    /// <summary>
    /// A cryptographic hash of the refresh token. 
    /// The plain text token is only ever given to the client as a cookie.
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// Identifier for the device/browser used (e.g. User-Agent).
    /// </summary>
    public string DeviceInfo { get; set; } = string.Empty;

    /// <summary>
    /// When this session was created.
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this refresh token is set to expire (e.g., 90 days from creation/renewal).
    /// </summary>
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddDays(90);

    /// <summary>
    /// When the device was last seen online.
    /// </summary>
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// If not null, this session has been explicitly revoked and should not be trusted.
    /// </summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>
    /// Whether this session has saved the vault password locally via a cookie.
    /// </summary>
    public bool HasVaultCookie { get; set; }

    /// <summary>
    /// Server-side nonce rotated whenever vault cookies are minted or revoked, binding
    /// each encrypted vault persistence cookie to a specific unlock generation.
    /// Empty only for sessions that have never minted or revoked a v2 vault cookie
    /// (including pre-v2 sessions loaded from disk prior to one-time v1 -> v2 upgrade).
    /// </summary>
    public string VaultNonce { get; set; } = string.Empty;

    /// <summary>
    /// Crash-safe staging nonce for one-time legacy v1 -> v2 vault upgrades.
    /// Assigned before sending the newly minted v2 token to the client and promoted
    /// to <see cref="VaultNonce"/> only after client persistence succeeds (or the client
    /// presents a token bound to this nonce), preventing stranded v1 clients on dropped
    /// circuits or interrupted writes.
    /// </summary>
    public string PendingVaultNonce { get; set; } = string.Empty;

    /// <summary>
    /// Canonical mutation helper that updates <see cref="HasVaultCookie"/>, rotates
    /// <see cref="VaultNonce"/> to a fresh generation, and clears any staged
    /// <see cref="PendingVaultNonce"/> so superseded v1/v2 tokens can never replay.
    /// </summary>
    public void RotateVaultNonce(bool hasVaultCookie)
    {
        HasVaultCookie = hasVaultCookie;
        VaultNonce = Guid.NewGuid().ToString("N");
        PendingVaultNonce = string.Empty;
    }

    /// <summary>
    /// The IdToken used for OIDC logout (stored here to prevent massive chunked cookies on mobile).
    /// </summary>
    public string? IdToken { get; set; }

    /// <summary>
    /// Authentication provider used to establish this session ("oidc" for Built-in Casdoor/External OIDC,
    /// or a relayed social provider key such as "google", "apple", "facebook", "discord", "microsoft").
    /// Defaults to "oidc" for backward compatibility.
    /// </summary>
    public string AuthProvider { get; set; } = "oidc";

    /// <summary>
    /// Serialized AuthenticationTicket (Base64). Stored server-side by DeviceSessionTicketStore
    /// so the browser cookie contains only a stable session reference key.
    /// </summary>
    public string? TicketData { get; set; }

    // --- Push Notification Fields (merged from PushSubscription) ---

    /// <summary>Push service endpoint URL (Web Push URL or FCM token). Null if push not enabled.</summary>
    public string? PushEndpoint { get; set; }

    /// <summary>P256DH key for Web Push encryption.</summary>
    public string PushP256dh { get; set; } = string.Empty;

    /// <summary>Auth secret for Web Push encryption.</summary>
    public string PushAuth { get; set; } = string.Empty;

    /// <summary>Type of subscription: "WebPush", "NativeRelay", or "UnifiedPush".</summary>
    public string PushSubscriptionType { get; set; } = global::Spokes_Server.Core.Models.Core.PushSubscriptionType.WebPush;

    /// <summary>RSA Public Key for NativeRelay E2EE payloads.</summary>
    public string PushPublicKey { get; set; } = string.Empty;

    /// <summary>Whether push notifications are enabled for this device.</summary>
    public bool PushEnabled { get; set; }

    /// <summary>
    /// Whether the user explicitly unsubscribed or disabled push notifications on this server session.
    /// Prevents automatic background re-subscription when the OS/app-level push token is still active for other servers.
    /// </summary>
    public bool PushExplicitlyDisabled { get; set; }

    /// <summary>When push was enabled on this device.</summary>
    public DateTime? PushSubscribedAt { get; set; }

    /// <summary>Device type: "Desktop" or "Mobile".</summary>
    public string DeviceType { get; set; } = global::Spokes_Server.Core.Models.Core.DeviceType.Desktop;

    /// <summary>User-provided friendly name (e.g., "Work Laptop", "iPhone").</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>User agent string captured during push subscription (for debugging).</summary>
    public string PushUserAgent { get; set; } = string.Empty;

    /// <summary>Whether this device is running inside the Capacitor mobile app shell.</summary>
    public bool IsCapacitor { get; set; }

    // --- Computed helpers ---

    /// <summary>Whether this device has an active push subscription.</summary>
    [JsonIgnore]
    public bool HasPush => !string.IsNullOrEmpty(PushEndpoint);

    /// <summary>Whether this device's push subscription routes through the paid Spokes Push Relay.</summary>
    [JsonIgnore]
    public bool UsesPushRelay => PushSubscriptionType == global::Spokes_Server.Core.Models.Core.PushSubscriptionType.NativeRelay;

    /// <summary>
    /// Whether this session is identified as running in the Capacitor app, either via explicit
    /// flag or legacy heuristics (NativeRelay/UnifiedPush subscription, (App) device info, Capacitor User-Agent).
    /// Desktop sessions and OS platforms (Windows, macOS, Linux) are not Capacitor apps.
    /// </summary>
    [JsonIgnore]
    public bool IsCapacitorApp => IsCapacitor
        || (!string.IsNullOrEmpty(DeviceInfo) && DeviceInfo.Contains("(App)", StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrEmpty(PushUserAgent) && PushUserAgent.Contains("Capacitor", StringComparison.OrdinalIgnoreCase))
        || ((PushSubscriptionType == global::Spokes_Server.Core.Models.Core.PushSubscriptionType.NativeRelay
             || PushSubscriptionType == global::Spokes_Server.Core.Models.Core.PushSubscriptionType.UnifiedPush)
            && !DeviceInfo.Contains("Desktop", StringComparison.OrdinalIgnoreCase)
            && !DeviceName.Contains("Desktop", StringComparison.OrdinalIgnoreCase)
            && !DeviceInfo.Contains("Windows", StringComparison.OrdinalIgnoreCase)
            && !DeviceInfo.Contains("macOS", StringComparison.OrdinalIgnoreCase)
            && !DeviceInfo.Contains("Linux", StringComparison.OrdinalIgnoreCase));
}

public static class PushSubscriptionType
{
    public const string WebPush = "WebPush";
    public const string NativeRelay = "NativeRelay";
    public const string UnifiedPush = "UnifiedPush";
    public static readonly string[] All = [WebPush, NativeRelay, UnifiedPush];
}

public static class DeviceType
{
    public const string Desktop = "Desktop";
    public const string Mobile = "Mobile";
    public static readonly string[] All = [Desktop, Mobile];
}

