using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Localization;
using Spokes_Server.Core.Data;
using Spokes_Server.Resources;

namespace Spokes_Server.Core.Models.Core;

public enum LinkLifetimeUnit
{
    Hours = 0,
    Days = 1,
    Years = 2,
    Never = 3
}

/// <summary>
/// Configurable link lifetime duration supporting Hours, Days, Years, or Never (no expiration).
/// Used both for server-wide <see cref="ExternalShareConfig.MaxLinkLifetime"/> governance
/// and per-link expiration selection when creating external shares.
/// </summary>
public class LinkLifetimeDuration
{
    public const int MaxHours = 999;
    public const int MaxDays = 999;
    public const int MaxYears = 100;

    public int Value { get; set; } = 7;
    public LinkLifetimeUnit Unit { get; set; } = LinkLifetimeUnit.Days;

    [JsonIgnore]
    public bool IsNever => Unit == LinkLifetimeUnit.Never;

    public static int GetMaxValueForUnit(LinkLifetimeUnit unit) => unit switch
    {
        LinkLifetimeUnit.Hours => MaxHours,
        LinkLifetimeUnit.Days => MaxDays,
        LinkLifetimeUnit.Years => MaxYears,
        _ => 1
    };

    public int GetClampedValue() => Math.Clamp(Value, 1, GetMaxValueForUnit(Unit));

    /// <summary>
    /// Computes the expiration UTC timestamp relative to <paramref name="utcNow"/>,
    /// or <c>null</c> when <see cref="Unit"/> is <see cref="LinkLifetimeUnit.Never"/>.
    /// </summary>
    public DateTime? ComputeExpiryUtc(DateTime utcNow)
    {
        if (IsNever)
        {
            return null;
        }

        var val = GetClampedValue();
        return Unit switch
        {
            LinkLifetimeUnit.Hours => utcNow.AddHours(val),
            LinkLifetimeUnit.Days => utcNow.AddDays(val),
            LinkLifetimeUnit.Years => utcNow.AddYears(val),
            _ => utcNow.AddDays(val)
        };
    }

    /// <summary>
    /// Normalizes a legacy hour-based lifetime into the cleanest human-readable unit.
    /// </summary>
    public static LinkLifetimeDuration FromHours(int hours)
    {
        if (hours <= 0)
        {
            return new LinkLifetimeDuration { Value = 1, Unit = LinkLifetimeUnit.Never };
        }

        const int hoursPerYear = 24 * 365;
        if (hours % hoursPerYear == 0)
        {
            return new LinkLifetimeDuration
            {
                Value = Math.Clamp(hours / hoursPerYear, 1, MaxYears),
                Unit = LinkLifetimeUnit.Years
            };
        }

        if (hours % 24 == 0)
        {
            return new LinkLifetimeDuration
            {
                Value = Math.Clamp(hours / 24, 1, MaxDays),
                Unit = LinkLifetimeUnit.Days
            };
        }

        return new LinkLifetimeDuration
        {
            Value = Math.Clamp(hours, 1, MaxHours),
            Unit = LinkLifetimeUnit.Hours
        };
    }

    public LinkLifetimeDuration Clone() => new() { Value = Value, Unit = Unit };

    public string ToDisplayString(IStringLocalizer<AppResources>? loc = null)
    {
        if (IsNever)
        {
            return loc?["Never"].Value ?? "Never";
        }

        var val = GetClampedValue();
        var isSingular = val == 1;
        var unitText = Unit switch
        {
            LinkLifetimeUnit.Hours => isSingular ? (loc?["Hour"].Value ?? "Hour") : (loc?["Hours"].Value ?? "Hours"),
            LinkLifetimeUnit.Days => isSingular ? (loc?["Day"].Value ?? "Day") : (loc?["Days"].Value ?? "Days"),
            LinkLifetimeUnit.Years => isSingular ? (loc?["Year"].Value ?? "Year") : (loc?["Years"].Value ?? "Years"),
            _ => loc?["Days"].Value ?? "Days"
        };

        return $"{val} {unitText.ToLower(CultureInfo.CurrentUICulture)}";
    }
}

/// <summary>
/// Canonical capability constants for external share grants.
/// New resource providers may define additional domain-specific capability strings
/// following the <c>{resourceType}:{action}</c> convention.
/// </summary>
public static class ExternalShareCapabilities
{
    public const string ResourceTypeMeeting = "meeting";
    public const string ResourceTypeAlbum = "album";

    public static class Meeting
    {
        public const string Join = "meeting:join";
        public const string PublishAudio = "meeting:publish_audio";
        public const string PublishVideo = "meeting:publish_video";
        public const string ShareScreen = "meeting:share_screen";
        public const string Chat = "meeting:chat";
    }

    public static class Album
    {
        public const string Upload = "album:upload";
        public const string View = "album:view";
    }
}

/// <summary>
/// Domain-specific settings persisted inside <see cref="ExternalShareLink.Settings"/> for
/// <c>ResourceType == "album"</c> (Disposable Camera / Event Albums &amp; Published Galleries).
/// </summary>
public sealed class AlbumShareSettings
{
    /// <summary>
    /// False while collecting event uploads (guests only see their own uploads to delete mistakes).
    /// True once the album owner clicks Publish (same link reveals the curated album gallery).
    /// </summary>
    public bool IsPublished { get; set; }

    /// <summary>
    /// Controls whether guests may continue uploading (and deleting their own uploads) after
    /// <see cref="IsPublished"/> becomes true. Defaults to false (lock uploads on publish).
    /// </summary>
    public bool AllowUploadsAfterPublish { get; set; }

    /// <summary>
    /// Optional custom welcome note displayed on the guest landing gate, event page, and printable QR card.
    /// </summary>
    public string? WelcomeMessage { get; set; }

    /// <summary>
    /// Optional maximum total guest uploads allowed through this link to protect server storage.
    /// </summary>
    public int? MaxGuestUploads { get; set; }

    /// <summary>
    /// AES-256-GCM ciphertext (via <c>EncryptionService</c>) of the album's symmetric key, allowing
    /// unattended guest upload encryption and published viewing while this link is active.
    /// Never exposed in public DTOs.
    /// </summary>
    public string? EncryptedAlbumKey { get; set; }

    public DateTime? PublishedAtUtc { get; set; }

    [JsonIgnore]
    public bool AllowsGuestUploads => !IsPublished || AllowUploadsAfterPublish;
}

/// <summary>
/// Server-wide governance settings for External Sharing, stored on <see cref="CompanyProfile"/>.
/// </summary>
public class ExternalShareConfig
{
    /// <summary>
    /// Global master kill switch for all external share links across the server.
    /// </summary>
    public bool Enabled { get; set; } = true;

    private Dictionary<string, bool> _enabledResourceTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [ExternalShareCapabilities.ResourceTypeMeeting] = true,
        [ExternalShareCapabilities.ResourceTypeAlbum] = true
    };

    /// <summary>
    /// Per-resource-type enable flags keyed by <see cref="ExternalShareLink.ResourceType"/>
    /// (e.g. <c>"meeting"</c>, <c>"album"</c>, <c>"event"</c>).
    /// </summary>
    public Dictionary<string, bool> EnabledResourceTypes
    {
        get => _enabledResourceTypes;
        set
        {
            var normalized = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (value != null)
            {
                foreach (var kvp in value)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key))
                    {
                        normalized[kvp.Key.Trim()] = kvp.Value;
                    }
                }
            }
            _enabledResourceTypes = normalized;
        }
    }

    /// <summary>
    /// Whether users may create guest invite links pointing to existing server voice channels.
    /// </summary>
    public bool AllowGuestVoiceChannelInvites { get; set; } = true;

    private bool _hasExplicitMaxLinkLifetime;
    private LinkLifetimeDuration _maxLinkLifetime = new() { Value = 7, Unit = LinkLifetimeUnit.Days };

    /// <summary>
    /// Maximum allowed lifetime for newly created external share links.
    /// Supports Hours, Days, Years, or Never (no expiration cap).
    /// </summary>
    public LinkLifetimeDuration MaxLinkLifetime
    {
        get => _maxLinkLifetime ??= new() { Value = 7, Unit = LinkLifetimeUnit.Days };
        set
        {
            _hasExplicitMaxLinkLifetime = value != null;
            _maxLinkLifetime = value ?? new() { Value = 7, Unit = LinkLifetimeUnit.Days };
        }
    }

    /// <summary>
    /// Deserialization-only bridge for legacy <c>company.json</c> files persisted with <c>MaxLinkLifetimeHours</c>.
    /// Never written back to disk once migrated to <see cref="MaxLinkLifetime"/>.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("MaxLinkLifetimeHours")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal int? LegacyMaxLinkLifetimeHours
    {
        get => null;
        set
        {
            if (value.HasValue && !_hasExplicitMaxLinkLifetime)
            {
                _maxLinkLifetime = LinkLifetimeDuration.FromHours(value.Value);
            }
        }
    }

    /// <summary>
    /// Maximum concurrent interactive Blazor guest circuits allowed across all external shares
    /// to protect low-RAM self-hosted servers from memory exhaustion.
    /// </summary>
    public int MaxConcurrentExternalCircuits { get; set; } = 50;

    /// <summary>
    /// Returns true if the specified resource type switch is enabled (ignoring the global <see cref="Enabled"/> master switch).
    /// Defaults <c>"album"</c> to enabled when upgrading a legacy <c>company.json</c> that predates the key,
    /// while strictly honoring an explicit <c>false</c>.
    /// </summary>
    public bool IsResourceTypeSwitchEnabled(string? resourceType)
    {
        if (string.IsNullOrWhiteSpace(resourceType))
        {
            return false;
        }

        var normalized = resourceType.Trim();
        if (EnabledResourceTypes != null &&
            EnabledResourceTypes.TryGetValue(normalized, out var enabled))
        {
            return enabled;
        }

        return string.Equals(normalized, ExternalShareCapabilities.ResourceTypeAlbum, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if external sharing is globally enabled and the specified resource type is permitted.
    /// </summary>
    public bool IsResourceTypeEnabled(string? resourceType) =>
        Enabled && IsResourceTypeSwitchEnabled(resourceType);
}

/// <summary>
/// Universal external share grant envelope persisted via <c>ExternalShareLinkRepository</c>.
/// Stores only a SHA-256 hash of the raw capability token and delegates domain-specific options
/// to the extensible <see cref="Settings"/> JSON bag so future resource types require zero schema bloat.
/// </summary>
public class ExternalShareLink : IDataEntity
{
    private static readonly JsonSerializerOptions BagJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// SHA-256 hex hash of the raw URL token (high-entropy secret or normalized short code).
    /// Plaintext tokens are never persisted to disk.
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// AES-256-GCM ciphertext (<c>SPKENC02...</c> via <c>EncryptionService</c>) of the raw URL token,
    /// allowing only the link creator or an authorized administrator to re-display and copy the link later
    /// without ever storing plaintext tokens on disk.
    /// </summary>
    public string? EncryptedRawToken { get; set; }

    /// <summary>
    /// Optional normalized human-readable short code (e.g. <c>abc-defg</c>) when short-code mode is chosen.
    /// Strictly gated server-side on having a passcode or lobby approval enabled.
    /// </summary>
    public string? ShortCode { get; set; }

    /// <summary>
    /// Open-ended domain key identifying the owning <c>IExternalShareResourceProvider</c>
    /// (e.g. <c>"meeting"</c>, <c>"album"</c>, <c>"event"</c>, <c>"list"</c>, <c>"frame"</c>).
    /// </summary>
    public string ResourceType { get; set; } = string.Empty;

    /// <summary>
    /// Exact single target resource ID (never a wildcard).
    /// </summary>
    public string ResourceId { get; set; } = string.Empty;

    /// <summary>
    /// Explicit allowlist of granted capabilities (e.g. <c>meeting:join</c>).
    /// </summary>
    public HashSet<string> Capabilities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Human-readable label shown in the Active Shared Links management panel.
    /// </summary>
    public string Label { get; set; } = string.Empty;

    public string CreatedByEmployeeId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedByEmployeeId { get; set; }
    public DateTime? ExpiredScrubbedAtUtc { get; set; }

    /// <summary>
    /// Optional PBKDF2-SHA256 passcode hash (<c>v1.&lt;salt&gt;.&lt;hash&gt;</c>) required before redemption.
    /// </summary>
    public string? PasscodeHash { get; set; }

    public int? MaxRedemptions { get; set; }
    public int RedemptionCount { get; set; }
    public DateTime? LastAccessedAtUtc { get; set; }

    /// <summary>
    /// Extensible domain-specific configuration object owned by the resource provider.
    /// </summary>
    public JsonObject Settings { get; set; } = new();

    [JsonIgnore]
    public bool HasPasscode => !string.IsNullOrWhiteSpace(PasscodeHash);

    [JsonIgnore]
    public bool IsShortCode => !string.IsNullOrWhiteSpace(ShortCode);

    [JsonIgnore]
    public bool IsActive =>
        RevokedAtUtc == null &&
        (!ExpiresAtUtc.HasValue || ExpiresAtUtc.Value > DateTime.UtcNow);

    public bool IsActiveAt(DateTime utcNow) =>
        RevokedAtUtc == null &&
        (!ExpiresAtUtc.HasValue || ExpiresAtUtc.Value > utcNow);

    public T GetSettings<T>() where T : new()
    {
        if (Settings == null || Settings.Count == 0)
        {
            return new T();
        }

        try
        {
            return Settings.Deserialize<T>(BagJsonOptions) ?? new T();
        }
        catch
        {
            return new T();
        }
    }

    public void SetSettings<T>(T settings)
    {
        if (settings == null)
        {
            Settings = new JsonObject();
            return;
        }

        Settings = JsonSerializer.SerializeToNode(settings, BagJsonOptions)?.AsObject() ?? new JsonObject();
    }
}

/// <summary>
/// Server-backed guest session created when an external visitor redeems an <see cref="ExternalShareLink"/>.
/// Stored in <c>ExternalGuestSessionRepository</c> so revocations, kicks, and server restarts are authoritative.
/// </summary>
public class ExternalGuestSession : IDataEntity
{
    private static readonly JsonSerializerOptions BagJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ShareLinkId { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 hex hash of the opaque cookie secret held in <c>Spokes_Share_Session</c>.
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddHours(24);
    public DateTime LastSeenAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevocationReason { get; set; }

    /// <summary>
    /// Extensible domain-specific session state (e.g. lobby admission status, RSVP ID).
    /// </summary>
    public JsonObject State { get; set; } = new();

    [JsonIgnore]
    public bool IsActive => RevokedAtUtc == null && ExpiresAtUtc > DateTime.UtcNow;

    public bool IsActiveAt(DateTime utcNow) => RevokedAtUtc == null && ExpiresAtUtc > utcNow;

    public T GetState<T>() where T : new()
    {
        if (State == null || State.Count == 0)
        {
            return new T();
        }

        try
        {
            return State.Deserialize<T>(BagJsonOptions) ?? new T();
        }
        catch
        {
            return new T();
        }
    }

    public void SetState<T>(T state)
    {
        if (state == null)
        {
            State = new JsonObject();
            return;
        }

        State = JsonSerializer.SerializeToNode(state, BagJsonOptions)?.AsObject() ?? new JsonObject();
    }
}

/// <summary>
/// Allowlisted public DTO returned by <c>IExternalShareResourceProvider.BuildLandingInfoAsync</c>
/// for the Static SSR redemption gate (<c>/s/{token}</c>). Never exposes internal employee/server entities.
/// </summary>
public sealed class PublicShareLandingDto
{
    public string ShareId { get; set; } = string.Empty;
    public string ResourceType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string HostDisplayName { get; set; } = string.Empty;
    public bool IsChannelInvite { get; set; }
    public bool RequiresPasscode { get; set; }
    public bool RequiresLobby { get; set; }
    public string DestinationPath { get; set; } = string.Empty;
    public string? MemberFastPathUrl { get; set; }
    public string? AuthenticatedMemberName { get; set; }
    public bool AllowGuestDisplayNameInput { get; set; }
    public string? PrimaryActionLabel { get; set; }
    public string? EventStatusBadge { get; set; }
}
