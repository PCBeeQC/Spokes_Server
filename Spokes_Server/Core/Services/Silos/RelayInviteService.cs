using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Licensing;

namespace Spokes_Server.Core.Services.Silos;

public sealed record RegisteredRelayInvite(string Code, string FormattedCode, string JoinUrl);

/// <summary>
/// Canonical <c>Spokes_Server</c> service for minting and revoking <c>join.spokes.sh</c> short invite links
/// and 8-character verbal join codes via <see cref="SpokesRelayClient"/>.
/// Gated strictly by Spokes Pass or active Trial.
/// </summary>
public class RelayInviteService
{
    public const string DefaultJoinBaseUrl = "https://join.spokes.sh";

    private readonly CoreContext _coreContext;
    private readonly SpokesRelayClient _relayClient;
    private readonly LicenseValidationService _licenseService;
    private readonly SiloStateService? _siloState;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<RelayInviteService>? _logger;

    public RelayInviteService(
        CoreContext coreContext,
        SpokesRelayClient relayClient,
        LicenseValidationService licenseService,
        SiloStateService? siloState = null,
        IConfiguration? configuration = null,
        ILogger<RelayInviteService>? logger = null)
    {
        _coreContext = coreContext ?? throw new ArgumentNullException(nameof(coreContext));
        _relayClient = relayClient ?? throw new ArgumentNullException(nameof(relayClient));
        _licenseService = licenseService ?? throw new ArgumentNullException(nameof(licenseService));
        _siloState = siloState;
        _configuration = configuration;
        _logger = logger;
    }

    public bool CanUseRelayInvites(out LicenseValidationResult validation)
    {
        var profile = _coreContext.CompanyProfile.Get();
        var serverConfig = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
        validation = _licenseService.ValidateLicense(profile.LicensePayload, serverConfig);
        return LicenseValidationService.IsLicenseActive(validation.Status);
    }

    public string BuildJoinUrl(string formattedOrRawCode)
    {
        var baseUrl = (_configuration?["Spokes:JoinBaseUrl"] ?? DefaultJoinBaseUrl).Trim().TrimEnd('/');
        var cleaned = (formattedOrRawCode ?? string.Empty).Trim();
        return $"{baseUrl}/{Uri.EscapeDataString(cleaned)}";
    }

    public async Task<SpokesResult<RegisteredRelayInvite>> TryRegisterRelayInviteAsync(
        SiloInviteLink link,
        string rawToken,
        string? siloName = null,
        string? fallbackServerOrigin = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return SpokesResult<RegisteredRelayInvite>.Failure("Invite token is required.", "INVALID_INPUT");
        }

        if (!CanUseRelayInvites(out _))
        {
            return SpokesResult<RegisteredRelayInvite>.Failure(
                "A Spokes Pass is required to create join.spokes.sh mobile invite links.",
                "LICENSE_EXPIRED");
        }

        var serverUrl = ResolvePublicServerOrigin(fallbackServerOrigin);
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            return SpokesResult<RegisteredRelayInvite>.Failure(
                "Server Public URL must be configured before creating a mobile short link.",
                "SERVER_URL_UNCONFIGURED");
        }

        var profile = _coreContext.CompanyProfile.Get();
        var serverConfig = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
        var fingerprint = RelayTrialTicketService.ComputeFingerprint(serverConfig.ServerMasterRsaPublicKey)
            ?? string.Empty;
        var trialTicket = RelayTrialTicketService.GetTicketForCurrentKey(serverConfig);

        var requestBody = new
        {
            ServerId = serverConfig.DatabaseCreationId,
            ServerFingerprint = fingerprint,
            LicensePayload = string.IsNullOrWhiteSpace(profile.LicensePayload) ? null : profile.LicensePayload,
            TrialTicket = trialTicket,
            ServerUrl = serverUrl,
            ServerName = string.IsNullOrWhiteSpace(profile.CompanyName) ? "Spokes" : profile.CompanyName.Trim(),
            SiloName = string.IsNullOrWhiteSpace(siloName) ? null : siloName.Trim(),
            InviteToken = rawToken.Trim(),
            ExpiresAtUtc = link.ExpiresAtUtc
        };

        try
        {
            var createUrl = _relayClient.ResolveRelayInviteCreateUrl();
            using var res = await _relayClient.PostJsonAsync(createUrl, requestBody, cancellationToken, timeout: TimeSpan.FromSeconds(8));
            if (res.IsSuccessStatusCode &&
                res.TryGetString("code", out var rawCode) &&
                !string.IsNullOrWhiteSpace(rawCode))
            {
                var formatted = res.TryGetString("formattedCode", out var fmt) && !string.IsNullOrWhiteSpace(fmt)
                    ? fmt!
                    : FormatCodeFallback(rawCode!);
                var joinUrl = !string.IsNullOrWhiteSpace(_configuration?["Spokes:JoinBaseUrl"])
                    ? BuildJoinUrl(formatted)
                    : (res.TryGetString("joinUrl", out var relayUrl) && !string.IsNullOrWhiteSpace(relayUrl)
                        ? relayUrl!
                        : BuildJoinUrl(formatted));

                link.RelayShortCode = formatted;
                _coreContext.SiloInviteLinks?.Save(link);
                _siloState?.NotifyInviteLinkChanged(link);

                return SpokesResult<RegisteredRelayInvite>.Success(new RegisteredRelayInvite(rawCode!, formatted, joinUrl));
            }

            if (SpokesRelayClient.IsLicenseProblemCode(res.Code))
            {
                return SpokesResult<RegisteredRelayInvite>.Failure(
                    res.Detail ?? "A Spokes Pass is required for mobile short invite links.",
                    "LICENSE_EXPIRED");
            }

            return SpokesResult<RegisteredRelayInvite>.Failure(
                res.Detail ?? "Unable to register mobile short link with Spokes Relay.",
                res.Code ?? "RELAY_ERROR");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[RelayInvite] Failed registering short invite code with Spokes Relay.");
            return SpokesResult<RegisteredRelayInvite>.Failure(
                "Spokes Relay could not be reached. The direct invite link still works.",
                "RELAY_UNREACHABLE");
        }
    }

    public async Task<bool> TryRevokeRelayInviteAsync(string? relayShortCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relayShortCode))
        {
            return false;
        }

        var serverConfig = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
        var fingerprint = RelayTrialTicketService.ComputeFingerprint(serverConfig.ServerMasterRsaPublicKey)
            ?? string.Empty;

        var requestBody = new
        {
            ServerId = serverConfig.DatabaseCreationId,
            ServerFingerprint = fingerprint
        };

        try
        {
            var revokeUrl = _relayClient.ResolveRelayInviteRevokeUrl(relayShortCode);
            using var res = await _relayClient.PostJsonAsync(revokeUrl, requestBody, cancellationToken, timeout: TimeSpan.FromSeconds(5));
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[RelayInvite] Best-effort revoke failed for short code {Code}.", relayShortCode);
            return false;
        }
    }

    private string? ResolvePublicServerOrigin(string? fallbackOrigin)
    {
        var configured = _coreContext.SystemConfigs.Get()?.ServerPublicUrl;
        if (TryExtractOrigin(configured, out var canonicalConfigured))
        {
            return canonicalConfigured;
        }

        if (TryExtractOrigin(fallbackOrigin, out var canonicalFallback))
        {
            return canonicalFallback;
        }

        return null;
    }

    private static bool TryExtractOrigin(string? raw, out string origin)
    {
        origin = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return !string.IsNullOrWhiteSpace(origin);
    }

    private static string FormatCodeFallback(string code)
    {
        var clean = code.Trim().ToUpperInvariant().Replace("-", string.Empty, StringComparison.Ordinal);
        return clean.Length == 8 ? $"{clean[..4]}-{clean[4..]}" : clean;
    }
}
