using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spokes_Server.Core.Configuration;

[JsonConverter(typeof(PrimaryLoginButtonModeConverter))]
public enum PrimaryLoginButtonMode
{
    PrimaryIdp = 0,
    DemotedLink = 2,
    Hidden = 3
}

/// <summary>
/// Tolerates legacy configs saved with the removed CustomUrl (1 / "CustomUrl") mode
/// by safely falling back to <see cref="PrimaryLoginButtonMode.PrimaryIdp"/>.
/// </summary>
public sealed class PrimaryLoginButtonModeConverter : JsonConverter<PrimaryLoginButtonMode>
{
    public override PrimaryLoginButtonMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var intVal))
        {
            return intVal switch
            {
                (int)PrimaryLoginButtonMode.DemotedLink => PrimaryLoginButtonMode.DemotedLink,
                (int)PrimaryLoginButtonMode.Hidden => PrimaryLoginButtonMode.Hidden,
                _ => PrimaryLoginButtonMode.PrimaryIdp
            };
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = reader.GetString()?.Trim();
            if (Enum.TryParse<PrimaryLoginButtonMode>(raw, ignoreCase: true, out var parsed) &&
                Enum.IsDefined(parsed))
            {
                return parsed;
            }
            return PrimaryLoginButtonMode.PrimaryIdp;
        }

        return PrimaryLoginButtonMode.PrimaryIdp;
    }

    public override void Write(Utf8JsonWriter writer, PrimaryLoginButtonMode value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue((int)value);
    }
}

public enum SocialAuthGateMode
{
    Open = 0,
    CodeRequired = 1,
    InviteLinkRequired = 2,
    InviteLinkOrCode = 3
}

public static class SocialAuthProviders
{
    public const string Google = "google";
    public const string Apple = "apple";
    public const string Facebook = "facebook";
    public const string Discord = "discord";
    public const string Microsoft = "microsoft";

    public static readonly IReadOnlyList<(string Id, string DisplayName)> Catalog =
    [
        (Google, "Google"),
        (Apple, "Apple"),
        (Facebook, "Facebook"),
        (Discord, "Discord"),
        (Microsoft, "Microsoft")
    ];

    public static bool IsSupported(string? providerId) =>
        !string.IsNullOrWhiteSpace(providerId) &&
        Catalog.Any(p => string.Equals(p.Id, providerId.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string GetDisplayName(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return "SSO";
        var normalized = providerId.Trim();
        var match = Catalog.FirstOrDefault(p => string.Equals(p.Id, normalized, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(match.DisplayName)) return match.DisplayName;
        if (string.Equals(normalized, "oidc", StringComparison.OrdinalIgnoreCase)) return "OIDC";
        return char.ToUpperInvariant(normalized[0]) + (normalized.Length > 1 ? normalized[1..] : string.Empty);
    }
}

public class LandingPageConfig
{
    /// <summary>
    /// Custom label for the primary top login button (empty = localized default "Sign In").
    /// </summary>
    public string PrimaryButtonLabel { get; set; } = string.Empty;

    /// <summary>
    /// Optional custom welcome subtitle displayed below the server name on the landing page.
    /// </summary>
    public string WelcomeSubtitle { get; set; } = string.Empty;

    /// <summary>
    /// Optional custom plain-text footer displayed at the bottom of the sign-in landing page
    /// (empty = default "© {Year} {ServerDisplayName}").
    /// </summary>
    public string FooterText { get; set; } = string.Empty;

    /// <summary>
    /// Controls what the primary button does and where it appears.
    /// </summary>
    public PrimaryLoginButtonMode PrimaryButtonMode { get; set; } = PrimaryLoginButtonMode.PrimaryIdp;

    /// <summary>
    /// When Social Login has no active providers, automatically redirect desktop browsers
    /// directly to the configured Casdoor/OIDC provider (preserving zero-click SSO behavior
    /// while keeping customized labels/subtitle/footer for mobile, ?no_auto=1, and active Social Login).
    /// </summary>
    public bool AutoRedirectWhenSocialDisabled { get; set; } = true;

    /// <summary>
    /// Canonical desktop landing-page gate. Always shows the landing page when at least one
    /// social login provider is active or Local Turnstile is active; otherwise follows
    /// <see cref="AutoRedirectWhenSocialDisabled"/> directly regardless of customized text or button settings.
    /// </summary>
    public bool ShouldShowLandingPage(int activeSocialProviderCount, bool localTurnstileActive = false) =>
        activeSocialProviderCount > 0 || localTurnstileActive || !AutoRedirectWhenSocialDisabled;
}

public sealed class ServerAccessCode
{
    public const string LegacyId = "legacy";

    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string CodeHash { get; set; } = string.Empty;
    public string EncryptedCode { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class SocialAuthConfig
{
    /// <summary>
    /// Enables Spokes Pass Relayed Social Identity Provider login on the server landing page.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// List of enabled provider IDs from <see cref="SocialAuthProviders.Catalog"/>.
    /// </summary>
    public List<string> EnabledProviders { get; set; } =
    [
        SocialAuthProviders.Google,
        SocialAuthProviders.Apple,
        SocialAuthProviders.Facebook,
        SocialAuthProviders.Discord,
        SocialAuthProviders.Microsoft
    ];

    /// <summary>
    /// Controls whether social login buttons are publicly visible or gated behind invite links and/or access codes.
    /// </summary>
    public SocialAuthGateMode GateMode { get; set; } = SocialAuthGateMode.Open;

    /// <summary>
    /// When true and gated, displays a subtle "Already a member?" toggle so existing linked users can sign in on new devices.
    /// Unlinked accounts using this path are rejected without creating moderation requests.
    /// </summary>
    public bool AllowReturningMembersBypassGate { get; set; } = true;

    /// <summary>
    /// Reusable server-wide access codes that unlock social sign-in on the login landing page.
    /// </summary>
    public List<ServerAccessCode> ServerAccessCodes { get; set; } = [];

    /// <summary>
    /// Legacy single-code SHA-256 hex hash retained for automatic backward-compatible migration
    /// from older <c>server-v*</c> configurations into <see cref="ServerAccessCodes"/>.
    /// </summary>
    public string ServerAccessCodeHash { get; set; } = string.Empty;

    /// <summary>
    /// Legacy single-code AES-256-GCM encrypted copy retained for automatic backward-compatible migration.
    /// </summary>
    public string EncryptedServerAccessCode { get; set; } = string.Empty;

    /// <summary>
    /// When true (default), signed-in members can link additional enabled social providers
    /// and unlink their own social providers (except their last sign-in method) from User Settings.
    /// </summary>
    public bool AllowUserSelfLinking { get; set; } = true;

    /// <summary>
    /// Optional explicit on/off toggle for local landing-page Cloudflare Turnstile protection.
    /// Nullable for backward-compatible upgrades: when omitted (<c>null</c>) in legacy configs
    /// that already have keys saved, <see cref="IsLocalTurnstileEnabled"/> defaults to <c>true</c>.
    /// </summary>
    public bool? LocalTurnstileEnabled { get; set; }

    /// <summary>
    /// Optional admin-supplied Cloudflare Turnstile Site Key for running Turnstile directly on this server's landing page.
    /// </summary>
    public string LocalTurnstileSiteKey { get; set; } = string.Empty;

    /// <summary>
    /// AES-256-GCM encrypted admin-supplied Cloudflare Turnstile Secret Key.
    /// </summary>
    public string EncryptedLocalTurnstileSecretKey { get; set; } = string.Empty;

    public bool IsProviderEnabled(string? providerId) =>
        !string.IsNullOrWhiteSpace(providerId) &&
        EnabledProviders != null &&
        EnabledProviders.Any(p => string.Equals(p, providerId.Trim(), StringComparison.OrdinalIgnoreCase));

    [JsonIgnore]
    public bool HasLocalTurnstileConfigured =>
        !string.IsNullOrWhiteSpace(LocalTurnstileSiteKey) &&
        !string.IsNullOrWhiteSpace(EncryptedLocalTurnstileSecretKey);

    /// <summary>
    /// Effective admin toggle state for Local Turnstile. Preserves enabled behavior for legacy configs
    /// that saved keys prior to the explicit toggle while allowing toggling off without losing saved credentials.
    /// </summary>
    [JsonIgnore]
    public bool IsLocalTurnstileEnabled
    {
        get => LocalTurnstileEnabled ?? HasLocalTurnstileConfigured;
        set => LocalTurnstileEnabled = value;
    }

    /// <summary>
    /// Canonical runtime check: Local Turnstile is enforced only when both toggled ON and valid keys are saved.
    /// </summary>
    [JsonIgnore]
    public bool IsLocalTurnstileActive => IsLocalTurnstileEnabled && HasLocalTurnstileConfigured;

    /// <summary>
    /// Canonical runtime check: access-code unlocking (server-wide or invite-attached) is active only when
    /// Social Login is enabled and <see cref="GateMode"/> accepts access codes.
    /// </summary>
    [JsonIgnore]
    public bool IsAccessCodeGateActive =>
        Enabled && GateMode is SocialAuthGateMode.CodeRequired or SocialAuthGateMode.InviteLinkOrCode;

    [JsonIgnore]
    public bool HasServerAccessCode => GetEffectiveServerAccessCodes().Count > 0;

    /// <summary>
    /// Returns all active reusable server-wide access codes, seamlessly including an unmigrated legacy
    /// single <see cref="ServerAccessCodeHash"/> entry when present from an older server configuration.
    /// </summary>
    public IReadOnlyList<ServerAccessCode> GetEffectiveServerAccessCodes()
    {
        var list = new List<ServerAccessCode>();
        if (ServerAccessCodes != null)
        {
            foreach (var entry in ServerAccessCodes)
            {
                if (entry != null && !string.IsNullOrWhiteSpace(entry.CodeHash))
                {
                    list.Add(entry);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(ServerAccessCodeHash) &&
            !list.Any(c => string.Equals(c.CodeHash.Trim(), ServerAccessCodeHash.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(new ServerAccessCode
            {
                Id = ServerAccessCode.LegacyId,
                Label = string.Empty,
                CodeHash = ServerAccessCodeHash.Trim(),
                EncryptedCode = EncryptedServerAccessCode ?? string.Empty,
                CreatedAtUtc = DateTime.MinValue
            });
        }

        return list;
    }

    /// <summary>
    /// Migrates any legacy single <see cref="ServerAccessCodeHash"/> / <see cref="EncryptedServerAccessCode"/>
    /// into <see cref="ServerAccessCodes"/> in-place and clears the legacy fields.
    /// Returns <c>true</c> if migration modified the object.
    /// </summary>
    public bool MigrateLegacyServerAccessCodeIfNeeded(DateTime? migratedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(ServerAccessCodeHash))
        {
            return false;
        }

        ServerAccessCodes ??= [];
        var normalizedHash = ServerAccessCodeHash.Trim();
        if (!ServerAccessCodes.Any(c => c != null && string.Equals(c.CodeHash.Trim(), normalizedHash, StringComparison.OrdinalIgnoreCase)))
        {
            ServerAccessCodes.Add(new ServerAccessCode
            {
                Id = Guid.NewGuid().ToString("N"),
                Label = string.Empty,
                CodeHash = normalizedHash,
                EncryptedCode = EncryptedServerAccessCode ?? string.Empty,
                CreatedAtUtc = migratedAtUtc ?? DateTime.UtcNow
            });
        }

        ServerAccessCodeHash = string.Empty;
        EncryptedServerAccessCode = string.Empty;
        return true;
    }

    /// <summary>
    /// Verifies whether a <c>server_code</c> unlock grant is still backed by an active reusable server access code.
    /// When <paramref name="serverCodeId"/> is present, that specific code must still exist (deleting a code
    /// immediately revokes its unlock cookies); legacy grants without an ID remain valid while any server code exists.
    /// </summary>
    public bool IsServerAccessCodeGrantValid(string? serverCodeId)
    {
        var effective = GetEffectiveServerAccessCodes();
        if (effective.Count == 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(serverCodeId))
        {
            return true;
        }

        return effective.Any(c => string.Equals(c.Id, serverCodeId.Trim(), StringComparison.Ordinal));
    }
}

public class AuthConfig
{
    public bool AutoCreateEmployeeOnFirstLogin { get; set; } = true;

    private LandingPageConfig _landingPage = new();
    public LandingPageConfig LandingPage { get => _landingPage ??= new(); set => _landingPage = value ?? new(); }

    private SocialAuthConfig _socialAuth = new();
    public SocialAuthConfig SocialAuth { get => _socialAuth ??= new(); set => _socialAuth = value ?? new(); }
}
