using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Security.ExternalShare;

public sealed record ExternalShareCreateRequest(
    string ResourceType,
    string ResourceId,
    IReadOnlyCollection<string> Capabilities,
    string Label,
    DateTime? ExpiresAtUtc = null,
    string? Passcode = null,
    bool UseShortCode = false,
    int? MaxRedemptions = null,
    JsonObject? Settings = null,
    bool NeverExpires = false);

public sealed record ExternalShareCreateResult(
    ExternalShareLink Link,
    string RawToken,
    string RelativeUrl);

public sealed record ExternalShareRedeemResult(
    ExternalShareLink Link,
    ExternalGuestSession Session,
    string RawSessionToken,
    string DestinationPath);

/// <summary>
/// Canonical manager for external share links, SHA-256 token hashing, PBKDF2 passcode verification,
/// rate-limited redemption, live guest session validation, and provider-dispatched revocation.
/// </summary>
public class ExternalShareService
{
    private const int TokenByteLength = 24; // 192-bit opaque capability secret
    private const int SessionTokenByteLength = 32; // 256-bit guest session secret
    private const int PasscodePbkdf2Iterations = 100_000;
    private const int MaxRedeemAttemptsPerMinutePerIp = 20;
    private const int MaxFailedPasscodeAttemptsPerWindow = 10;
    private const int MaxFailedPasscodeAttemptsPerLinkPerWindow = 25;
    private static readonly TimeSpan PasscodeLockoutWindow = TimeSpan.FromMinutes(15);
    private static readonly char[] ShortCodeAlphabet = "abcdefghjkmnpqrstuvwxyz23456789".ToCharArray();

    private readonly ExternalShareLinkRepository _links;
    private readonly ExternalGuestSessionRepository _sessions;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EmployeeRepository _employees;
    private readonly EncryptionService? _encryptionService;
    private readonly Dictionary<string, IExternalShareResourceProvider> _providers;
    private readonly ILogger<ExternalShareService>? _logger;

    private readonly ConcurrentDictionary<string, List<DateTime>> _redeemAttemptsByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<DateTime>> _failedPasscodesByLinkAndIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<DateTime>> _failedPasscodesByLink = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rateLimitLock = new();

    public event Action<string>? OnGrantRevoked;
    public event Action<string>? OnGuestSessionRevoked;

    [ActivatorUtilitiesConstructor]
    public ExternalShareService(
        CoreContext coreContext,
        HrContext hrContext,
        IEnumerable<IExternalShareResourceProvider> providers,
        EncryptionService? encryptionService = null,
        ILogger<ExternalShareService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(coreContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        _links = coreContext.ExternalShareLinks ?? throw new ArgumentNullException(nameof(coreContext));
        _sessions = coreContext.ExternalGuestSessions ?? throw new ArgumentNullException(nameof(coreContext));
        _companyProfile = coreContext.CompanyProfile ?? throw new ArgumentNullException(nameof(coreContext));
        _employees = hrContext.Employees ?? throw new ArgumentNullException(nameof(hrContext));
        _encryptionService = encryptionService;
        _providers = (providers ?? [])
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.ResourceType))
            .GroupBy(p => p.ResourceType.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _logger = logger;
    }

    public ExternalShareConfig GetConfig() => _companyProfile.GetExternalShare();

    public static bool CanManageServerShares(Employee? actor) =>
        actor is { IsActiveUnsuspended: true } &&
        (actor.IsEffectiveAdmin || actor.HasEffectivePermission(AppPermissions.Admin.ManageSettings, allowSuspended: false));

    public bool CanViewGrant(ExternalShareLink? link, Employee? actor)
    {
        if (link == null || actor is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        if (CanManageServerShares(actor))
        {
            return true;
        }

        if (TryGetProvider(link.ResourceType, out var provider))
        {
            return provider.CanViewGrant(link, actor);
        }

        return string.Equals(link.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal);
    }

    public bool CanRevokeGrant(ExternalShareLink? link, Employee? actor)
    {
        if (link == null || actor is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        if (CanManageServerShares(actor) ||
            string.Equals(link.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal))
        {
            return true;
        }

        return TryGetProvider(link.ResourceType, out var provider) && provider.CanRevokeGrant(link, actor);
    }

    public bool TryGetProvider(string? resourceType, out IExternalShareResourceProvider provider)
    {
        if (string.IsNullOrWhiteSpace(resourceType))
        {
            provider = null!;
            return false;
        }

        return _providers.TryGetValue(resourceType.Trim(), out provider!);
    }

    public SpokesResult<ExternalShareCreateResult> CreateGrant(Employee? creator, ExternalShareCreateRequest request)
    {
        if (request == null)
        {
            return SpokesResult<ExternalShareCreateResult>.Failure("Request is required.", "INVALID_REQUEST");
        }

        if (creator == null || !creator.IsActiveUnsuspended)
        {
            return SpokesResult<ExternalShareCreateResult>.Failure("Only active, unsuspended members can create external share links.", "FORBIDDEN");
        }

        var resourceType = request.ResourceType?.Trim().ToLowerInvariant() ?? string.Empty;
        var resourceId = request.ResourceId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(resourceType) || string.IsNullOrWhiteSpace(resourceId))
        {
            return SpokesResult<ExternalShareCreateResult>.Failure("Resource type and resource ID are required.", "INVALID_RESOURCE");
        }

        var profile = _companyProfile.Get();
        var config = profile.ExternalShare;
        if (!config.Enabled)
        {
            return SpokesResult<ExternalShareCreateResult>.Failure("External sharing is disabled by the server administrator.", "SHARING_DISABLED");
        }

        if (!TryGetProvider(resourceType, out var provider))
        {
            return SpokesResult<ExternalShareCreateResult>.Failure($"Unsupported share resource type '{resourceType}'.", "UNSUPPORTED_RESOURCE_TYPE");
        }

        var settings = request.Settings?.DeepClone().AsObject() ?? new JsonObject();
        if (!provider.IsShareEnabled(profile, settings))
        {
            return SpokesResult<ExternalShareCreateResult>.Failure($"External sharing for '{resourceType}' is disabled by the server administrator.", "RESOURCE_TYPE_DISABLED");
        }

        var capabilities = new HashSet<string>(
            (request.Capabilities ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()),
            StringComparer.OrdinalIgnoreCase);
        if (capabilities.Count == 0)
        {
            return SpokesResult<ExternalShareCreateResult>.Failure("At least one capability is required.", "INVALID_CAPABILITIES");
        }

        var now = DateTime.UtcNow;
        var maxAllowedExpiry = config.MaxLinkLifetime.ComputeExpiryUtc(now);
        DateTime? effectiveExpiry;
        if (request.NeverExpires)
        {
            // NeverExpires is honored only when server MaxLinkLifetime is set to Never; otherwise capped.
            effectiveExpiry = maxAllowedExpiry;
        }
        else
        {
            var requestedExpiry = request.ExpiresAtUtc ?? now.AddHours(24);
            effectiveExpiry = maxAllowedExpiry.HasValue && requestedExpiry > maxAllowedExpiry.Value
                ? maxAllowedExpiry.Value
                : requestedExpiry;

            if (effectiveExpiry <= now.AddMinutes(1))
            {
                return SpokesResult<ExternalShareCreateResult>.Failure("Expiration must be in the future.", "INVALID_EXPIRY");
            }
        }

        var trimmedPasscode = string.IsNullOrWhiteSpace(request.Passcode) ? null : request.Passcode.Trim();
        if (trimmedPasscode != null && (trimmedPasscode.Length < 4 || trimmedPasscode.Length > 64))
        {
            return SpokesResult<ExternalShareCreateResult>.Failure("Passcode must be between 4 and 64 characters.", "INVALID_PASSCODE");
        }

        var providerValidation = provider.ValidateCreateGrant(
            creator,
            resourceId,
            capabilities,
            settings,
            isShortCode: request.UseShortCode,
            hasPasscode: trimmedPasscode != null);

        if (!providerValidation.IsSuccess)
        {
            return SpokesResult<ExternalShareCreateResult>.Failure(
                providerValidation.ErrorMessage ?? "Resource validation failed.",
                providerValidation.Code ?? "VALIDATION_FAILED");
        }

        string rawToken;
        string? shortCode = null;
        if (request.UseShortCode)
        {
            rawToken = GenerateUniqueShortCode();
            shortCode = rawToken;
        }
        else
        {
            rawToken = GenerateHighEntropyToken(TokenByteLength);
        }

        string? encryptedRawToken = null;
        if (_encryptionService != null)
        {
            try
            {
                encryptedRawToken = _encryptionService.Encrypt(rawToken);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[ExternalShare] Unable to encrypt raw share token for later retrieval.");
            }
        }

        var link = new ExternalShareLink
        {
            Id = Guid.NewGuid().ToString("N"),
            TokenHash = ComputeSha256Hex(NormalizeLookupToken(rawToken, request.UseShortCode)),
            EncryptedRawToken = encryptedRawToken,
            ShortCode = shortCode,
            ResourceType = resourceType,
            ResourceId = resourceId,
            Capabilities = capabilities,
            Label = (request.Label ?? string.Empty).Trim(),
            CreatedByEmployeeId = creator.Id,
            CreatedAtUtc = now,
            ExpiresAtUtc = effectiveExpiry,
            PasscodeHash = trimmedPasscode != null ? HashPasscode(trimmedPasscode) : null,
            MaxRedemptions = request.MaxRedemptions is > 0 ? request.MaxRedemptions : null,
            Settings = settings
        };

        _links.Save(link);
        _logger?.LogInformation(
            "[ExternalShare] Created share link {ShareId} ({ResourceType}/{ResourceId}, shortCode={IsShortCode}, passcode={HasPasscode}) by employee {CreatorId}",
            link.Id, link.ResourceType, link.ResourceId, link.IsShortCode, link.HasPasscode, creator.Id);

        return SpokesResult<ExternalShareCreateResult>.Success(
            new ExternalShareCreateResult(link, rawToken, $"/s/{rawToken}"));
    }

    public ExternalShareLink? ResolveActiveLinkByRawToken(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;
        var profile = _companyProfile.Get();
        if (!profile.ExternalShare.Enabled) return null;

        var trimmed = rawToken.Trim();
        var exactHash = ComputeSha256Hex(trimmed);
        var link = _links.GetByTokenHash(exactHash);

        if (link == null)
        {
            var normalizedShort = NormalizeShortCode(trimmed);
            if (!string.IsNullOrEmpty(normalizedShort))
            {
                link = _links.GetByShortCode(normalizedShort)
                    ?? _links.GetByTokenHash(ComputeSha256Hex(normalizedShort));
            }
        }

        if (link == null || !IsGrantActiveAndCreatorEligible(link, profile))
        {
            return null;
        }

        return link;
    }

    public async Task<PublicShareLandingDto?> ResolveLandingAsync(
        string? rawToken,
        Employee? authenticatedMember = null,
        CancellationToken cancellationToken = default)
    {
        var link = ResolveActiveLinkByRawToken(rawToken);
        if (link == null) return null;
        if (!TryGetProvider(link.ResourceType, out var provider)) return null;

        var landing = await provider.BuildLandingInfoAsync(link, authenticatedMember, cancellationToken);
        if (landing == null) return null;

        landing.ShareId = link.Id;
        landing.ResourceType = link.ResourceType;
        landing.RequiresPasscode = link.HasPasscode;
        if (authenticatedMember != null && authenticatedMember.IsActiveUnsuspended)
        {
            landing.AuthenticatedMemberName = authenticatedMember.FullName;
        }

        return landing;
    }

    public async Task<SpokesResult<ExternalShareRedeemResult>> RedeemAsync(
        string? rawToken,
        string? passcode,
        string? remoteIp,
        string? initialDisplayName = null,
        CancellationToken cancellationToken = default)
    {
        var ipBucket = string.IsNullOrWhiteSpace(remoteIp) ? "__unknown__" : remoteIp.Trim();
        if (IsIpRateLimited(ipBucket))
        {
            return SpokesResult<ExternalShareRedeemResult>.Failure("Too many requests. Please wait a minute and try again.", "RATE_LIMITED");
        }

        RecordIpAttempt(ipBucket);

        var link = ResolveActiveLinkByRawToken(rawToken);
        if (link == null)
        {
            return SpokesResult<ExternalShareRedeemResult>.Failure("This share link is invalid, expired, or has been revoked.", "LINK_INVALID");
        }

        if (!TryGetProvider(link.ResourceType, out var provider))
        {
            return SpokesResult<ExternalShareRedeemResult>.Failure("This share link cannot be opened.", "UNSUPPORTED_RESOURCE_TYPE");
        }

        if (link.MaxRedemptions.HasValue && link.RedemptionCount >= link.MaxRedemptions.Value)
        {
            return SpokesResult<ExternalShareRedeemResult>.Failure("This share link has reached its maximum usage limit.", "LIMIT_REACHED");
        }

        if (link.HasPasscode)
        {
            var lockoutKey = $"{link.Id}:{ipBucket}";
            if (IsPasscodeLockedOut(lockoutKey) || IsLinkPasscodeLockedOut(link.Id))
            {
                return SpokesResult<ExternalShareRedeemResult>.Failure("Too many incorrect passcode attempts. Please try again later.", "PASSCODE_LOCKED");
            }

            if (string.IsNullOrWhiteSpace(passcode) || !VerifyPasscode(passcode.Trim(), link.PasscodeHash!))
            {
                RecordFailedPasscodeAttempt(lockoutKey);
                RecordLinkFailedPasscodeAttempt(link.Id);
                return SpokesResult<ExternalShareRedeemResult>.Failure("Incorrect passcode.", "INVALID_PASSCODE");
            }
        }

        var landing = await provider.BuildLandingInfoAsync(link, authenticatedMember: null, cancellationToken);
        if (landing == null || string.IsNullOrWhiteSpace(landing.DestinationPath))
        {
            return SpokesResult<ExternalShareRedeemResult>.Failure("This shared resource is no longer available.", "RESOURCE_UNAVAILABLE");
        }

        var now = DateTime.UtcNow;
        var sessionExpiry = link.ExpiresAtUtc.HasValue && link.ExpiresAtUtc.Value < now.AddHours(24)
            ? link.ExpiresAtUtc.Value
            : now.AddHours(24);

        var rawSessionToken = GenerateHighEntropyToken(SessionTokenByteLength);
        var session = new ExternalGuestSession
        {
            Id = Guid.NewGuid().ToString("N"),
            ShareLinkId = link.Id,
            TokenHash = ComputeSha256Hex(rawSessionToken),
            DisplayName = SanitizeDisplayName(initialDisplayName),
            CreatedAtUtc = now,
            ExpiresAtUtc = sessionExpiry,
            LastSeenAtUtc = now
        };

        _sessions.Save(session);

        link.RedemptionCount++;
        link.LastAccessedAtUtc = now;
        _links.Save(link);

        return SpokesResult<ExternalShareRedeemResult>.Success(
            new ExternalShareRedeemResult(link, session, rawSessionToken, landing.DestinationPath));
    }

    public (ExternalShareLink Link, ExternalGuestSession Session)? ValidateGuestSession(string? rawSessionToken)
    {
        if (string.IsNullOrWhiteSpace(rawSessionToken)) return null;
        var profile = _companyProfile.Get();
        if (!profile.ExternalShare.Enabled) return null;

        var tokenHash = ComputeSha256Hex(rawSessionToken.Trim());
        var session = _sessions.GetByTokenHash(tokenHash);
        if (session == null || !session.IsActiveAt(DateTime.UtcNow))
        {
            return null;
        }

        var link = _links.GetById(session.ShareLinkId);
        if (link == null || !IsGrantActiveAndCreatorEligible(link, profile))
        {
            return null;
        }

        if (session.LastSeenAtUtc < DateTime.UtcNow.AddMinutes(-1))
        {
            session.LastSeenAtUtc = DateTime.UtcNow;
            _sessions.Save(session);
        }

        return (link, session);
    }

    public (ExternalShareLink Link, ExternalGuestSession Session)? ValidateGuestPrincipal(ClaimsPrincipal? principal)
    {
        if (principal?.Identity == null ||
            !principal.Identity.IsAuthenticated ||
            !string.Equals(principal.Identity.AuthenticationType, Spokes_Server.Core.Security.ExternalShareAuthConstants.SchemeName, StringComparison.Ordinal))
        {
            return null;
        }

        var shareId = principal.FindFirst(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimShareId)?.Value;
        var sessionId = principal.FindFirst(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimGuestSessionId)?.Value;
        if (string.IsNullOrWhiteSpace(shareId) || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var profile = _companyProfile.Get();
        if (!profile.ExternalShare.Enabled) return null;

        var session = _sessions.GetById(sessionId);
        if (session == null || !session.IsActiveAt(DateTime.UtcNow) || !string.Equals(session.ShareLinkId, shareId, StringComparison.Ordinal))
        {
            return null;
        }

        var link = _links.GetById(shareId);
        if (link == null || !IsGrantActiveAndCreatorEligible(link, profile))
        {
            return null;
        }

        return (link, session);
    }

    public bool IsGuestPrincipalValid(ClaimsPrincipal? principal) => ValidateGuestPrincipal(principal) != null;

    public bool AuthorizeGuestAccess(
        ClaimsPrincipal? principal,
        string? targetResourceType,
        string? targetResourceId,
        string? requiredCapability)
    {
        var validated = ValidateGuestPrincipal(principal);
        if (validated == null) return false;

        var (link, session) = validated.Value;

        if (!string.IsNullOrWhiteSpace(requiredCapability) && !link.Capabilities.Contains(requiredCapability))
        {
            return false;
        }

        if (!TryGetProvider(link.ResourceType, out var provider))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetResourceType) && string.IsNullOrWhiteSpace(targetResourceId))
        {
            return true;
        }

        return provider.AuthorizeAccess(
            link,
            session,
            targetResourceType ?? link.ResourceType,
            targetResourceId ?? string.Empty,
            requiredCapability ?? string.Empty);
    }

    public ClaimsIdentity BuildGuestIdentity(ExternalShareLink link, ExternalGuestSession session)
    {
        var claims = new List<Claim>
        {
            new(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimShareId, link.Id),
            new(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimGuestSessionId, session.Id),
            new(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimResourceType, link.ResourceType),
            new(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimResourceId, link.ResourceId),
            new(ClaimTypes.Name, string.IsNullOrWhiteSpace(session.DisplayName) ? "Guest" : session.DisplayName)
        };

        foreach (var cap in link.Capabilities)
        {
            claims.Add(new Claim(Spokes_Server.Core.Security.ExternalShareAuthConstants.ClaimCapability, cap));
        }

        return new ClaimsIdentity(claims, Spokes_Server.Core.Security.ExternalShareAuthConstants.SchemeName);
    }

    public async Task<SpokesResult> RevokeGrantAsync(
        string shareLinkId,
        Employee? actor,
        bool isSystemCleanup = false,
        CancellationToken cancellationToken = default)
    {
        var link = _links.GetById(shareLinkId);
        if (link == null)
        {
            return SpokesResult.Failure("Share link not found.", "NOT_FOUND");
        }

        if (!isSystemCleanup)
        {
            if (actor == null || !actor.IsActiveUnsuspended)
            {
                return SpokesResult.Failure("Unauthorized.", "FORBIDDEN");
            }

            if (!CanRevokeGrant(link, actor))
            {
                return SpokesResult.Failure("You do not have permission to revoke this share link.", "FORBIDDEN");
            }
        }

        if (link.RevokedAtUtc == null)
        {
            link.RevokedAtUtc = DateTime.UtcNow;
            link.RevokedByEmployeeId = actor?.Id;
            _links.Save(link);
        }

        var activeSessions = _sessions.GetActiveByShareLinkId(link.Id);
        foreach (var session in activeSessions)
        {
            session.RevokedAtUtc = DateTime.UtcNow;
            session.RevocationReason = "ShareLinkRevoked";
            _sessions.Save(session);
            OnGuestSessionRevoked?.Invoke(session.Id);
        }

        if (TryGetProvider(link.ResourceType, out var provider))
        {
            try
            {
                await provider.OnGrantRevokedAsync(link, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[ExternalShare] Provider OnGrantRevokedAsync failed for share {ShareId}", link.Id);
            }
        }

        OnGrantRevoked?.Invoke(link.Id);
        return SpokesResult.Success();
    }

    public async Task<SpokesResult> RevokeGuestSessionAsync(
        string guestSessionId,
        string reason = "Revoked",
        CancellationToken cancellationToken = default)
    {
        var session = _sessions.GetById(guestSessionId);
        if (session == null)
        {
            return SpokesResult.Failure("Guest session not found.", "NOT_FOUND");
        }

        if (session.RevokedAtUtc == null)
        {
            session.RevokedAtUtc = DateTime.UtcNow;
            session.RevocationReason = reason;
            _sessions.Save(session);
        }

        var link = _links.GetById(session.ShareLinkId);
        if (link != null && TryGetProvider(link.ResourceType, out var provider))
        {
            try
            {
                await provider.OnGuestSessionRevokedAsync(link, session, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[ExternalShare] Provider OnGuestSessionRevokedAsync failed for session {SessionId}", session.Id);
            }
        }

        OnGuestSessionRevoked?.Invoke(session.Id);
        return SpokesResult.Success();
    }

    public async Task<int> RevokeAllActiveGrantsAsync(Employee admin, CancellationToken cancellationToken = default)
    {
        if (admin == null || !admin.IsActiveUnsuspended || !CanManageServerShares(admin))
        {
            throw new UnauthorizedAccessException("Admin or Admin.ManageSettings permission is required.");
        }

        var active = _links.GetActiveAll();
        int count = 0;
        foreach (var link in active)
        {
            var res = await RevokeGrantAsync(link.Id, admin, isSystemCleanup: false, cancellationToken);
            if (res.IsSuccess) count++;
        }

        return count;
    }

    public async Task<int> RevokeAllActiveGrantsForCreatorAsync(
        string creatorEmployeeId,
        string reason = "CreatorIneligible",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(creatorEmployeeId)) return 0;
        var active = _links.GetActiveByCreator(creatorEmployeeId);
        return await RevokeMatchingGrantsAsync(active, reason, cancellationToken);
    }

    public async Task<int> RevokeAllActiveGrantsForResourceAsync(
        string resourceType,
        string resourceId,
        string reason = "ResourceClosed",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resourceType) || string.IsNullOrWhiteSpace(resourceId)) return 0;
        var active = _links.GetActiveByResource(resourceType, resourceId);
        return await RevokeMatchingGrantsAsync(active, reason, cancellationToken);
    }

    public async Task<int> RevokeIneligibleGrantsForResourceAsync(
        string resourceType,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resourceType) || string.IsNullOrWhiteSpace(resourceId)) return 0;
        var profile = _companyProfile.Get();
        var ineligible = _links.GetActiveByResource(resourceType, resourceId)
            .Where(l => !IsGrantActiveAndCreatorEligible(l, profile))
            .ToList();
        return await RevokeMatchingGrantsAsync(ineligible, "AccessScopeChanged", cancellationToken);
    }

    public async Task<int> RevokeIneligibleActiveGrantsAsync(
        string reason = "ExternalSharePolicyChanged",
        CancellationToken cancellationToken = default)
    {
        var profile = _companyProfile.Get();
        var ineligible = _links.GetActiveAll()
            .Where(l => !IsGrantActiveAndCreatorEligible(l, profile))
            .ToList();
        return await RevokeMatchingGrantsAsync(ineligible, reason, cancellationToken);
    }

    public async Task<int> RevokeAllActiveGrantsGloballyAsync(
        string reason = "ExternalShareDisabled",
        CancellationToken cancellationToken = default)
    {
        var active = _links.GetActiveAll();
        return await RevokeMatchingGrantsAsync(active, reason, cancellationToken);
    }

    private async Task<int> RevokeMatchingGrantsAsync(
        IEnumerable<ExternalShareLink> links,
        string reason,
        CancellationToken cancellationToken)
    {
        int count = 0;
        foreach (var link in links.ToList())
        {
            if (link.RevokedAtUtc == null)
            {
                link.RevokedAtUtc = DateTime.UtcNow;
                _links.Save(link);
            }

            foreach (var session in _sessions.GetActiveByShareLinkId(link.Id))
            {
                session.RevokedAtUtc = DateTime.UtcNow;
                session.RevocationReason = reason;
                _sessions.Save(session);
                OnGuestSessionRevoked?.Invoke(session.Id);
            }

            if (TryGetProvider(link.ResourceType, out var provider))
            {
                try
                {
                    await provider.OnGrantRevokedAsync(link, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[ExternalShare] Provider OnGrantRevokedAsync failed during cascade for share {ShareId}", link.Id);
                }
            }

            OnGrantRevoked?.Invoke(link.Id);
            count++;
        }

        return count;
    }

    public List<ExternalShareLink> GetActiveLinksForUser(Employee? user, bool includeAll)
    {
        if (user is not { IsActiveUnsuspended: true }) return [];

        var profile = _companyProfile.Get();
        var links = includeAll && CanManageServerShares(user)
            ? _links.GetActiveAll()
            : _links.GetActiveByCreator(user.Id);

        return links.Where(l => IsGrantActiveAndCreatorEligible(l, profile)).ToList();
    }

    /// <summary>
    /// Returns active share links scoped to a specific resource (e.g. a voice channel)
    /// that <paramref name="actor"/> is authorized to view according to the owning resource provider.
    /// </summary>
    public List<ExternalShareLink> GetActiveLinksForResource(string resourceType, string resourceId, Employee? actor)
    {
        if (actor is not { IsActiveUnsuspended: true } || string.IsNullOrWhiteSpace(resourceType) || string.IsNullOrWhiteSpace(resourceId))
        {
            return [];
        }

        var profile = _companyProfile.Get();
        return _links.GetActiveByResource(resourceType, resourceId)
            .Where(l => IsGrantActiveAndCreatorEligible(l, profile) && CanViewGrant(l, actor))
            .ToList();
    }

    /// <summary>
    /// Decrypts and returns the relative share URL (<c>/s/{token}</c>) for an active share link
    /// strictly when requested by an actor authorized via <see cref="CanViewGrant"/>.
    /// </summary>
    public SpokesResult<string> RevealShareRelativeUrl(string shareLinkId, Employee? actor)
    {
        if (string.IsNullOrWhiteSpace(shareLinkId))
        {
            return SpokesResult<string>.Failure("Share link ID is required.", "INVALID_REQUEST");
        }

        if (actor is not { IsActiveUnsuspended: true })
        {
            return SpokesResult<string>.Failure("Unauthorized.", "FORBIDDEN");
        }

        var link = _links.GetById(shareLinkId);
        if (link == null || !IsGrantActiveAndCreatorEligible(link, _companyProfile.Get()))
        {
            return SpokesResult<string>.Failure("Share link not found or is no longer active.", "NOT_FOUND");
        }

        if (!CanViewGrant(link, actor))
        {
            return SpokesResult<string>.Failure("You do not have permission to view this share link.", "FORBIDDEN");
        }

        if (!string.IsNullOrWhiteSpace(link.ShortCode))
        {
            return SpokesResult<string>.Success($"/s/{link.ShortCode}");
        }

        if (_encryptionService == null || string.IsNullOrWhiteSpace(link.EncryptedRawToken))
        {
            return SpokesResult<string>.Failure("This link cannot be retrieved because it was created without retrievable token storage.", "LINK_UNAVAILABLE");
        }

        try
        {
            var rawToken = _encryptionService.Decrypt(link.EncryptedRawToken);
            if (string.IsNullOrWhiteSpace(rawToken))
            {
                return SpokesResult<string>.Failure("Unable to decrypt share link.", "DECRYPT_FAILED");
            }
            return SpokesResult<string>.Success($"/s/{rawToken}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[ExternalShare] Failed to decrypt share link {ShareId}.", link.Id);
            return SpokesResult<string>.Failure("Unable to decrypt share link.", "DECRYPT_FAILED");
        }
    }

    public int PurgeExpiredSessions(TimeSpan? gracePeriod = null)
    {
        var cutoff = DateTime.UtcNow - (gracePeriod ?? TimeSpan.FromDays(7));
        int purged = 0;
        foreach (var session in _sessions.GetAll().ToList())
        {
            bool expiredLongAgo = session.ExpiresAtUtc < cutoff;
            bool revokedLongAgo = session.RevokedAtUtc.HasValue && session.RevokedAtUtc.Value < cutoff;
            if (expiredLongAgo || revokedLongAgo)
            {
                _sessions.Delete(session.Id);
                purged++;
            }
        }
        return purged;
    }

    public bool IsLinkCurrentlyActive(ExternalShareLink? link)
    {
        if (link == null) return false;
        return IsGrantActiveAndCreatorEligible(link, _companyProfile.Get());
    }

    public ExternalShareLink? GetValidShareLinkById(string? shareLinkId)
    {
        if (string.IsNullOrWhiteSpace(shareLinkId)) return null;
        var link = _links.GetById(shareLinkId);
        return IsLinkCurrentlyActive(link) ? link : null;
    }

    private bool IsGrantActiveAndCreatorEligible(ExternalShareLink link, CompanyProfile profile)
    {
        if (!link.IsActiveAt(DateTime.UtcNow)) return false;
        if (!profile.ExternalShare.Enabled) return false;

        if (TryGetProvider(link.ResourceType, out var provider))
        {
            if (!provider.IsShareEnabled(profile, link.Settings)) return false;
        }
        else if (!profile.ExternalShare.IsResourceTypeEnabled(link.ResourceType))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(link.CreatedByEmployeeId)) return false;
        var creator = _employees.GetById(link.CreatedByEmployeeId);
        if (creator == null || !creator.IsActiveUnsuspended)
        {
            return false;
        }

        if (provider != null && !provider.IsCreatorStillAuthorized(link, creator))
        {
            return false;
        }

        return true;
    }

    public static string SanitizeDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
        var cleaned = new string(rawName.Trim().Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 48 ? cleaned[..48].Trim() : cleaned;
    }

    public static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }

    private static string GenerateHighEntropyToken(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private string GenerateUniqueShortCode()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var chars = new char[9];
            for (int i = 0; i < 9; i++)
            {
                if (i == 4)
                {
                    chars[i] = '-';
                }
                else
                {
                    chars[i] = ShortCodeAlphabet[RandomNumberGenerator.GetInt32(ShortCodeAlphabet.Length)];
                }
            }

            var candidate = new string(chars);
            if (_links.GetByShortCode(candidate) == null)
            {
                return candidate;
            }
        }

        return GenerateHighEntropyToken(12);
    }

    private static string NormalizeLookupToken(string rawToken, bool isShortCode) =>
        isShortCode ? NormalizeShortCode(rawToken) : rawToken.Trim();

    public static string NormalizeShortCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var alnum = new string(raw.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (alnum.Length != 8) return string.Empty;
        return $"{alnum[..4]}-{alnum[4..]}";
    }

    public static string HashPasscode(string passcode)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passcode),
            salt,
            PasscodePbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);
        return $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(derived)}";
    }

    public static bool VerifyPasscode(string passcode, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(passcode) || string.IsNullOrWhiteSpace(storedHash)) return false;
        var parts = storedHash.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], "v1", StringComparison.Ordinal)) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var expected = Convert.FromBase64String(parts[2]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(passcode),
                salt,
                PasscodePbkdf2Iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    private bool IsIpRateLimited(string ipBucket)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        lock (_rateLimitLock)
        {
            if (!_redeemAttemptsByIp.TryGetValue(ipBucket, out var list)) return false;
            list.RemoveAll(t => t < cutoff);
            return list.Count >= MaxRedeemAttemptsPerMinutePerIp;
        }
    }

    private void RecordIpAttempt(string ipBucket)
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-1);
        lock (_rateLimitLock)
        {
            var list = _redeemAttemptsByIp.GetOrAdd(ipBucket, _ => []);
            list.RemoveAll(t => t < cutoff);
            list.Add(now);
        }
    }

    private bool IsPasscodeLockedOut(string key)
    {
        var cutoff = DateTime.UtcNow - PasscodeLockoutWindow;
        lock (_rateLimitLock)
        {
            if (!_failedPasscodesByLinkAndIp.TryGetValue(key, out var list)) return false;
            list.RemoveAll(t => t < cutoff);
            return list.Count >= MaxFailedPasscodeAttemptsPerWindow;
        }
    }

    private void RecordFailedPasscodeAttempt(string key)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - PasscodeLockoutWindow;
        lock (_rateLimitLock)
        {
            var list = _failedPasscodesByLinkAndIp.GetOrAdd(key, _ => []);
            list.RemoveAll(t => t < cutoff);
            list.Add(now);
        }
    }

    private bool IsLinkPasscodeLockedOut(string linkId)
    {
        var cutoff = DateTime.UtcNow - PasscodeLockoutWindow;
        lock (_rateLimitLock)
        {
            if (!_failedPasscodesByLink.TryGetValue(linkId, out var list)) return false;
            list.RemoveAll(t => t < cutoff);
            return list.Count >= MaxFailedPasscodeAttemptsPerLinkPerWindow;
        }
    }

    private void RecordLinkFailedPasscodeAttempt(string linkId)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - PasscodeLockoutWindow;
        lock (_rateLimitLock)
        {
            var list = _failedPasscodesByLink.GetOrAdd(linkId, _ => []);
            list.RemoveAll(t => t < cutoff);
            list.Add(now);
        }
    }
}
