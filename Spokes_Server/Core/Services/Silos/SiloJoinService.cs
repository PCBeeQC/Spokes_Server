using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Silos;

public class SiloJoinService : ISiloJoinService
{
    private readonly SiloRepository _silos;
    private readonly SiloInviteLinkRepository _links;
    private readonly SiloJoinRequestRepository _requests;
    private readonly SiloCreationRequestRepository? _creationRequests;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly OpenIdAccountRepository _openIdAccounts;
    private readonly EmployeeRepository _employees;
    private readonly ISiloService _siloService;
    private readonly SiloStateService _siloState;
    private readonly EncryptionService? _encryptionService;
    private readonly INotificationRoutingService? _notificationRouting;
    private readonly NotificationQueueService? _notificationQueue;
    private readonly IUserPrivacyService? _privacyService;
    private readonly RelayInviteService? _relayInviteService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SiloJoinService>? _logger;
    private readonly object _lock = new();

    public SiloJoinService(
        CoreContext coreContext,
        HrContext hrContext,
        ISiloService siloService,
        SiloStateService? siloState = null,
        EncryptionService? encryptionService = null,
        INotificationRoutingService? notificationRouting = null,
        NotificationQueueService? notificationQueue = null,
        TimeProvider? timeProvider = null,
        ILogger<SiloJoinService>? logger = null,
        IUserPrivacyService? privacyService = null,
        RelayInviteService? relayInviteService = null)
    {
        ArgumentNullException.ThrowIfNull(coreContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(siloService);

        _silos = coreContext.Silos ?? throw new ArgumentNullException(nameof(coreContext));
        _links = coreContext.SiloInviteLinks ?? throw new ArgumentNullException(nameof(coreContext));
        _requests = coreContext.SiloJoinRequests ?? throw new ArgumentNullException(nameof(coreContext));
        _creationRequests = coreContext.SiloCreationRequests;
        _companyProfile = coreContext.CompanyProfile ?? throw new ArgumentNullException(nameof(coreContext));
        _openIdAccounts = coreContext.OpenIdAccounts ?? throw new ArgumentNullException(nameof(coreContext));
        _employees = hrContext.Employees ?? throw new ArgumentNullException(nameof(hrContext));
        _siloService = siloService;
        _siloState = siloState ?? new SiloStateService();
        _encryptionService = encryptionService;
        _notificationRouting = notificationRouting;
        _notificationQueue = notificationQueue;
        _privacyService = privacyService;
        _relayInviteService = relayInviteService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    public SpokesResult<CreatedSiloInviteLink> CreateInviteLink(CreateSiloInviteLinkRequest request, string actingUserId)
    {
        ArgumentNullException.ThrowIfNull(request);

        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult<CreatedSiloInviteLink>.Failure("User is not authorized to create invite links.", "ACCESS_DENIED");
        }

        if (!string.IsNullOrWhiteSpace(request.SiloId))
        {
            if (!_siloService.CanManageSilo(actor, request.SiloId))
            {
                return SpokesResult<CreatedSiloInviteLink>.Failure("You do not have permission to create invite links for this silo.", "ACCESS_DENIED");
            }

            if (_silos.GetById(request.SiloId) == null)
            {
                return SpokesResult<CreatedSiloInviteLink>.Failure("Silo not found.", "NOT_FOUND");
            }
        }
        else if (!actor.IsEffectiveAdmin)
        {
            return SpokesResult<CreatedSiloInviteLink>.Failure("Only server administrators can create server-wide invite links.", "ACCESS_DENIED");
        }

        if (request.MaxUses.HasValue && request.MaxUses.Value <= 0)
        {
            return SpokesResult<CreatedSiloInviteLink>.Failure("Max uses must be greater than zero.", "INVALID_INPUT");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (request.ExpiresAtUtc.HasValue && request.ExpiresAtUtc.Value <= now)
        {
            return SpokesResult<CreatedSiloInviteLink>.Failure("Expiration must be in the future.", "INVALID_INPUT");
        }

        var rawToken = GenerateRawToken();
        string? normalizedDisplayCode = null;
        string? accessCodeHash = null;
        string? encryptedAccessCode = null;
        if (!string.IsNullOrWhiteSpace(request.AccessCode))
        {
            var trimmedCode = request.AccessCode.Trim();
            var normalized = NormalizeAccessCode(trimmedCode);
            if (normalized.Length < 4 || normalized.Length > 64)
            {
                return SpokesResult<CreatedSiloInviteLink>.Failure("Access code must be between 4 and 64 alphanumeric characters.", "INVALID_INPUT");
            }

            accessCodeHash = ComputeAccessCodeHash(trimmedCode);
            var serverCodes = _companyProfile.Get()?.Auth?.SocialAuth?.GetEffectiveServerAccessCodes();
            if (serverCodes != null && serverCodes.Count > 0)
            {
                var actualBytes = Encoding.UTF8.GetBytes(accessCodeHash.ToUpperInvariant());
                foreach (var serverCode in serverCodes)
                {
                    if (string.IsNullOrWhiteSpace(serverCode.CodeHash)) continue;
                    var expectedBytes = Encoding.UTF8.GetBytes(serverCode.CodeHash.Trim().ToUpperInvariant());
                    if (expectedBytes.Length == actualBytes.Length &&
                        CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                    {
                        return SpokesResult<CreatedSiloInviteLink>.Failure("This access code is reserved by the server.", "DUPLICATE_CODE");
                    }
                }
            }

            var existingWithCode = _links.GetByAccessCodeHash(accessCodeHash);
            if (existingWithCode != null && existingWithCode.IsUsableAt(now))
            {
                return SpokesResult<CreatedSiloInviteLink>.Failure("An active invite link already uses that access code.", "DUPLICATE_CODE");
            }

            normalizedDisplayCode = trimmedCode.ToUpperInvariant();
            encryptedAccessCode = EncryptRawToken(normalizedDisplayCode);
        }

        var link = new SiloInviteLink
        {
            Id = Guid.NewGuid().ToString("N"),
            SiloId = string.IsNullOrWhiteSpace(request.SiloId) ? null : request.SiloId.Trim(),
            Label = request.Label?.Trim() ?? string.Empty,
            TokenHash = ComputeTokenHash(rawToken),
            EncryptedRawToken = EncryptRawToken(rawToken),
            AccessCodeHash = accessCodeHash,
            EncryptedAccessCode = encryptedAccessCode,
            RequireApproval = request.RequireApproval,
            CreatedByEmployeeId = actor.Id,
            CreatedAtUtc = now,
            ExpiresAtUtc = request.ExpiresAtUtc,
            MaxUses = request.MaxUses
        };

        _links.Save(link);
        _siloState.NotifyInviteLinkChanged(link);

        return SpokesResult<CreatedSiloInviteLink>.Success(new CreatedSiloInviteLink(link, rawToken, normalizedDisplayCode));
    }

    public SpokesResult RevokeInviteLink(string linkId, string actingUserId)
    {
        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult.Failure("User is not authorized to revoke invite links.", "ACCESS_DENIED");
        }

        var link = _links.GetById(linkId);
        if (link == null)
        {
            return SpokesResult.Failure("Invite link not found.", "NOT_FOUND");
        }

        bool authorized = string.IsNullOrWhiteSpace(link.SiloId)
            ? actor.IsEffectiveAdmin
            : (_siloService.CanManageSilo(actor, link.SiloId) || actor.IsEffectiveAdmin);
        if (!authorized)
        {
            return SpokesResult.Failure("You do not have permission to revoke this invite link.", "ACCESS_DENIED");
        }

        link.IsRevoked = true;
        link.RevokedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        link.RevokedByEmployeeId = actor.Id;
        var shortCodeToRevoke = link.RelayShortCode;
        _links.Save(link);
        _siloState.NotifyInviteLinkChanged(link);

        if (!string.IsNullOrWhiteSpace(shortCodeToRevoke) && _relayInviteService != null)
        {
            _ = Task.Run(() => _relayInviteService.TryRevokeRelayInviteAsync(shortCodeToRevoke, CancellationToken.None));
        }

        return SpokesResult.Success();
    }

    public SpokesResult DeleteInviteLink(string linkId, string actingUserId)
    {
        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult.Failure("User is not authorized to delete invite links.", "ACCESS_DENIED");
        }

        var link = _links.GetById(linkId);
        if (link == null)
        {
            return SpokesResult.Failure("Invite link not found.", "NOT_FOUND");
        }

        bool authorized = string.IsNullOrWhiteSpace(link.SiloId)
            ? actor.IsEffectiveAdmin
            : (_siloService.CanManageSilo(actor, link.SiloId) || actor.IsEffectiveAdmin);
        if (!authorized)
        {
            return SpokesResult.Failure("You do not have permission to delete this invite link.", "ACCESS_DENIED");
        }

        var shortCodeToRevoke = !link.IsRevoked ? link.RelayShortCode : null;
        _links.Delete(link.Id);
        _siloState.NotifyInviteLinkChanged(link);

        if (!string.IsNullOrWhiteSpace(shortCodeToRevoke) && _relayInviteService != null)
        {
            _ = Task.Run(() => _relayInviteService.TryRevokeRelayInviteAsync(shortCodeToRevoke, CancellationToken.None));
        }

        return SpokesResult.Success();
    }

    public List<SiloInviteLink> GetInviteLinksForSilo(string siloId, string actingUserId)
    {
        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false }) return [];
        if (!_siloService.CanManageSilo(actor, siloId) && !actor.IsEffectiveAdmin) return [];
        return _links.GetBySilo(siloId);
    }

    public List<SiloInviteLink> GetServerWideInviteLinks(string actingUserId)
    {
        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false } || !actor.IsEffectiveAdmin) return [];
        return _links.GetServerWide();
    }

    public string? TryDecryptRawToken(SiloInviteLink link)
    {
        if (link == null || string.IsNullOrWhiteSpace(link.EncryptedRawToken)) return null;
        if (_encryptionService != null)
        {
            if (_encryptionService.TryDecrypt(link.EncryptedRawToken, out var plain) && !string.IsNullOrEmpty(plain))
            {
                return plain;
            }
        }
        return link.EncryptedRawToken;
    }

    public string? TryDecryptAccessCode(SiloInviteLink link)
    {
        if (link == null || string.IsNullOrWhiteSpace(link.EncryptedAccessCode)) return null;
        if (_encryptionService != null)
        {
            if (_encryptionService.TryDecrypt(link.EncryptedAccessCode, out var plain) && !string.IsNullOrEmpty(plain))
            {
                return plain;
            }
        }
        return link.EncryptedAccessCode;
    }

    public SpokesResult<AccessCodeValidationOutcome> ValidateAccessCode(string? rawCode)
    {
        var normalized = NormalizeAccessCode(rawCode);
        if (normalized.Length < 4)
        {
            return SpokesResult<AccessCodeValidationOutcome>.Failure("Access code is invalid or expired.", "INVALID_CODE");
        }

        var hash = ComputeAccessCodeHash(normalized);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // 1. Check reusable server-wide Access Codes in CompanyProfile.Auth.SocialAuth first so delegated
        // silo invite codes can never shadow or hijack an administrator's server-wide access code.
        var serverCodes = _companyProfile.Get()?.Auth?.SocialAuth?.GetEffectiveServerAccessCodes();
        if (serverCodes != null && serverCodes.Count > 0)
        {
            var actualBytes = Encoding.UTF8.GetBytes(hash.ToUpperInvariant());
            foreach (var serverCode in serverCodes)
            {
                if (string.IsNullOrWhiteSpace(serverCode.CodeHash)) continue;
                var expectedBytes = Encoding.UTF8.GetBytes(serverCode.CodeHash.Trim().ToUpperInvariant());
                if (expectedBytes.Length == actualBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                {
                    return SpokesResult<AccessCodeValidationOutcome>.Success(
                        new AccessCodeValidationOutcome(true, null, null, null, serverCode.Id));
                }
            }
        }

        // 2. Check active Silo or Server-wide Invite Links with a matching legacy AccessCodeHash
        //    or active RelayShortCode (App Join Code) so users who type an App Join Code on the web
        //    login page are unlocked seamlessly instead of hitting an error.
        var link = _links.GetByAccessCodeHash(hash) ?? _links.GetByRelayShortCode(normalized);
        if (link != null && link.IsUsableAt(now))
        {
            Silo? silo = null;
            if (!string.IsNullOrWhiteSpace(link.SiloId))
            {
                silo = _silos.GetById(link.SiloId);
                if (silo == null)
                {
                    return SpokesResult<AccessCodeValidationOutcome>.Failure("The silo for this access code no longer exists.", "NOT_FOUND");
                }
            }

            var rawToken = TryDecryptRawToken(link);
            return SpokesResult<AccessCodeValidationOutcome>.Success(
                new AccessCodeValidationOutcome(false, link, silo, rawToken));
        }

        return SpokesResult<AccessCodeValidationOutcome>.Failure("Access code is invalid or expired.", "INVALID_CODE");
    }

    public SpokesResult<(SiloInviteLink Link, Silo? Silo)> ValidateInviteToken(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return SpokesResult<(SiloInviteLink, Silo?)>.Failure("Invite link is invalid or expired.", "INVALID_TOKEN");
        }

        var hash = ComputeTokenHash(rawToken.Trim());
        var link = _links.GetByTokenHash(hash);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (link == null || !link.IsUsableAt(now))
        {
            return SpokesResult<(SiloInviteLink, Silo?)>.Failure("Invite link is invalid or expired.", "INVALID_TOKEN");
        }

        Silo? silo = null;
        if (!string.IsNullOrWhiteSpace(link.SiloId))
        {
            silo = _silos.GetById(link.SiloId);
            if (silo == null)
            {
                return SpokesResult<(SiloInviteLink, Silo?)>.Failure("The silo for this invite link no longer exists.", "NOT_FOUND");
            }
        }

        return SpokesResult<(SiloInviteLink, Silo?)>.Success((link, silo));
    }

    public async Task<SpokesResult<SiloInviteRedeemOutcome>> RedeemForEmployeeAsync(
        string rawToken,
        string employeeId,
        CancellationToken cancellationToken = default)
    {
        var employee = _employees.GetById(employeeId);
        if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult<SiloInviteRedeemOutcome>.Failure("Your account is not eligible to redeem an invite link.", "ACCESS_DENIED");
        }

        SiloInviteLink link;
        Silo? silo;
        SiloJoinRequest? createdRequest = null;
        bool joinedImmediately = false;

        lock (_lock)
        {
            var validation = ValidateInviteToken(rawToken);
            if (!validation.IsSuccess)
            {
                return SpokesResult<SiloInviteRedeemOutcome>.Failure(validation.ErrorMessage!, validation.Code);
            }

            (link, silo) = validation.Value;
            if (silo == null)
            {
                // Server-wide onboarding invite link: record the completed sign-in use on the link.
                link.UseCount++;
                _links.Save(link);
                joinedImmediately = true;
            }
            else if (silo.IsMember(employee.Id))
            {
                return SpokesResult<SiloInviteRedeemOutcome>.Success(new SiloInviteRedeemOutcome(true, silo, null));
            }
            else if (!link.RequireApproval)
            {
                silo.MemberIds.Add(employee.Id);
                silo.Normalize();
                _silos.Save(silo);

                link.UseCount++;
                _links.Save(link);
                joinedImmediately = true;
            }
            else
            {
                var existingPending = _requests.FindPendingForEmployee(silo.Id, employee.Id);
                if (existingPending != null)
                {
                    return SpokesResult<SiloInviteRedeemOutcome>.Success(new SiloInviteRedeemOutcome(false, silo, existingPending));
                }

                createdRequest = new SiloJoinRequest
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SiloId = silo.Id,
                    InviteLinkId = link.Id,
                    InviteLinkLabel = link.Label,
                    EmployeeId = employee.Id,
                    IdentityProvider = "spokes",
                    DisplayName = employee.FullName,
                    Email = employee.Email ?? string.Empty,
                    Status = SiloJoinRequestStatus.Pending,
                    CreatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime
                };

                _requests.Save(createdRequest);
                link.UseCount++;
                _links.Save(link);
            }
        }

        if (joinedImmediately)
        {
            TryRevokeIfExhausted(link);
            if (silo != null)
            {
                _siloState.NotifyMembershipChanged(silo.Id, employee.Id);
                _siloState.NotifySiloChanged(silo);
            }
            _siloState.NotifyInviteLinkChanged(link);
            return SpokesResult<SiloInviteRedeemOutcome>.Success(new SiloInviteRedeemOutcome(true, silo, null));
        }

        if (createdRequest != null)
        {
            TryRevokeIfExhausted(link);
            _siloState.NotifyInviteLinkChanged(link);
            _siloState.NotifyJoinRequestCreated(createdRequest);
            await NotifyManagersOfJoinRequestAsync(createdRequest, silo, cancellationToken);
        }

        return SpokesResult<SiloInviteRedeemOutcome>.Success(new SiloInviteRedeemOutcome(false, silo, createdRequest));
    }

    private void TryRevokeIfExhausted(SiloInviteLink link)
    {
        if (link.MaxUses.HasValue && link.UseCount >= link.MaxUses.Value &&
            !string.IsNullOrWhiteSpace(link.RelayShortCode) && _relayInviteService != null)
        {
            var exhaustedCode = link.RelayShortCode;
            _ = Task.Run(() => _relayInviteService.TryRevokeRelayInviteAsync(exhaustedCode, CancellationToken.None));
        }
    }

    public async Task<SpokesResult<SiloJoinRequest>> SubmitForOpenIdAccountAsync(
        string? rawToken,
        OpenIdAccount account,
        string identityProvider = "oidc",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        SiloInviteLink? link = null;
        Silo? silo = null;
        SiloJoinRequest createdRequest;

        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(rawToken))
            {
                var validation = ValidateInviteToken(rawToken);
                if (!validation.IsSuccess)
                {
                    return SpokesResult<SiloJoinRequest>.Failure(validation.ErrorMessage!, validation.Code);
                }

                (link, silo) = validation.Value;
            }

            var targetSiloId = silo?.Id;
            var existing = _requests.FindPendingForOpenId(targetSiloId, account.Id);
            if (existing != null)
            {
                return SpokesResult<SiloJoinRequest>.Success(existing);
            }

            createdRequest = new SiloJoinRequest
            {
                Id = Guid.NewGuid().ToString("N"),
                SiloId = targetSiloId,
                InviteLinkId = link?.Id,
                InviteLinkLabel = link?.Label ?? string.Empty,
                OpenIdAccountId = account.Id,
                IdentityProvider = string.IsNullOrWhiteSpace(identityProvider) ? "oidc" : identityProvider.Trim(),
                DisplayName = !string.IsNullOrWhiteSpace(account.Name) ? account.Name : account.Email,
                Email = account.Email ?? string.Empty,
                Status = SiloJoinRequestStatus.Pending,
                CreatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime
            };

            _requests.Save(createdRequest);
            if (link != null)
            {
                link.UseCount++;
                _links.Save(link);
            }
        }

        if (link != null)
        {
            TryRevokeIfExhausted(link);
            _siloState.NotifyInviteLinkChanged(link);
        }
        _siloState.NotifyJoinRequestCreated(createdRequest);
        await NotifyManagersOfJoinRequestAsync(createdRequest, silo, cancellationToken);

        return SpokesResult<SiloJoinRequest>.Success(createdRequest);
    }

    public async Task<SpokesResult<SiloJoinRequest>> ApproveRequestAsync(
        string requestId,
        string actingUserId,
        string? linkToExistingEmployeeId = null,
        string? reviewNote = null,
        IEnumerable<string>? assignedSiloIds = null,
        CancellationToken cancellationToken = default)
    {
        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult<SiloJoinRequest>.Failure("User is not authorized to review join requests.", "ACCESS_DENIED");
        }

        SiloJoinRequest request;
        var silosToAssign = new List<Silo>();
        var newlyJoinedSilos = new List<Silo>();
        string? joinedEmployeeId = null;
        List<string> clearRecipientIds;

        lock (_lock)
        {
            if (!TryLoadPendingRequestForReviewLocked(requestId, actor, out request!, out clearRecipientIds!, out var loadFailure))
            {
                return loadFailure!;
            }

            // Resolve target silo list:
            // - When assignedSiloIds is explicitly provided (even empty []), use that exact list.
            // - When omitted (null), use [request.SiloId] for silo-specific requests, or [] for server-wide requests
            //   (NEVER implicitly placing a user into the Default Silo).
            var requestedSiloIds = assignedSiloIds != null
                ? assignedSiloIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList()
                : (!string.IsNullOrWhiteSpace(request.SiloId) ? [request.SiloId.Trim()] : new List<string>());

            bool actorCanManageAll = _siloService.CanManageAllSilos(actor);
            foreach (var siloId in requestedSiloIds)
            {
                var silo = _silos.GetById(siloId);
                if (silo == null)
                {
                    return SpokesResult<SiloJoinRequest>.Failure("One or more selected silos no longer exist.", "NOT_FOUND");
                }

                bool canAssignSilo = actorCanManageAll ||
                                     _siloService.CanManageSilo(actor, silo.Id) ||
                                     (actor.IsEffectiveAdmin &&
                                      string.Equals(silo.Id, request.SiloId, StringComparison.Ordinal) &&
                                      !_siloService.HasActiveSiloManager(silo.Id));
                if (!canAssignSilo)
                {
                    return SpokesResult<SiloJoinRequest>.Failure("You can only grant access to silos you manage.", "ACCESS_DENIED");
                }

                silosToAssign.Add(silo);
            }

            // Case A: Requester already has an EmployeeId
            if (!string.IsNullOrWhiteSpace(request.EmployeeId))
            {
                var emp = _employees.GetById(request.EmployeeId);
                if (emp == null || !emp.IsActive || emp.IsBanned)
                {
                    return SpokesResult<SiloJoinRequest>.Failure("Requester employee account is inactive or missing.", "NOT_FOUND");
                }
                joinedEmployeeId = emp.Id;
                request.ResolutionKind = SiloJoinResolutionKind.AddedToSilo;
            }
            // Case B: Unlinked OpenID / external IdP account
            else if (!string.IsNullOrWhiteSpace(request.OpenIdAccountId))
            {
                var oidcAccount = _openIdAccounts.GetById(request.OpenIdAccountId);
                if (oidcAccount == null)
                {
                    return SpokesResult<SiloJoinRequest>.Failure("Associated identity account was not found.", "NOT_FOUND");
                }

                if (!string.IsNullOrWhiteSpace(linkToExistingEmployeeId))
                {
                    if (!actor.IsEffectiveAdmin)
                    {
                        return SpokesResult<SiloJoinRequest>.Failure("Only server administrators can link an identity to an existing user.", "ACCESS_DENIED");
                    }

                    var existingEmp = _employees.GetById(linkToExistingEmployeeId);
                    if (existingEmp == null || existingEmp.IsSystem || !existingEmp.IsActive || existingEmp.IsBanned)
                    {
                        return SpokesResult<SiloJoinRequest>.Failure("Target user account is invalid or inactive.", "NOT_FOUND");
                    }

                    oidcAccount.LinkedEmployeeId = existingEmp.Id;
                    _openIdAccounts.Save(oidcAccount);
                    request.EmployeeId = existingEmp.Id;
                    joinedEmployeeId = existingEmp.Id;
                    request.ResolutionKind = SiloJoinResolutionKind.LinkedExistingEmployee;
                }
                else if (!string.IsNullOrWhiteSpace(oidcAccount.LinkedEmployeeId))
                {
                    // Already linked in the meantime
                    request.EmployeeId = oidcAccount.LinkedEmployeeId;
                    joinedEmployeeId = oidcAccount.LinkedEmployeeId;
                    request.ResolutionKind = SiloJoinResolutionKind.AddedToSilo;
                }
                else
                {
                    var emailToCheck = !string.IsNullOrWhiteSpace(oidcAccount.Email) ? oidcAccount.Email : request.Email;
                    if (!actor.IsEffectiveAdmin && FindEmployeesMatchingEmail(emailToCheck).Count > 0)
                    {
                        return SpokesResult<SiloJoinRequest>.Failure(
                            "An existing account already uses this email address. A server administrator must review and link the account instead of creating a duplicate.",
                            "EMAIL_CONFLICT");
                    }

                    // Provision a brand-new Employee using DefaultPermissionGroupId (without auto-adding to Default Silo!)
                    var newEmp = CreateProvisionedEmployee(oidcAccount, request);
                    _employees.Save(newEmp);
                    oidcAccount.LinkedEmployeeId = newEmp.Id;
                    _openIdAccounts.Save(oidcAccount);

                    request.EmployeeId = newEmp.Id;
                    joinedEmployeeId = newEmp.Id;
                    request.ResolutionKind = SiloJoinResolutionKind.CreatedNewEmployee;
                }
            }
            else
            {
                return SpokesResult<SiloJoinRequest>.Failure("Join request has no associated user or identity account.", "INVALID_STATE");
            }

            if (!string.IsNullOrWhiteSpace(joinedEmployeeId))
            {
                foreach (var silo in silosToAssign)
                {
                    if (!silo.IsMember(joinedEmployeeId))
                    {
                        silo.MemberIds.Add(joinedEmployeeId);
                        silo.Normalize();
                        _silos.Save(silo);
                        newlyJoinedSilos.Add(silo);
                    }
                }
            }

            request.AssignedSiloIds = silosToAssign.Select(s => s.Id).ToList();
            RecordReviewOutcomeLocked(request, SiloJoinRequestStatus.Approved, actor, reviewNote);
        }

        if (!string.IsNullOrWhiteSpace(joinedEmployeeId))
        {
            foreach (var silo in newlyJoinedSilos)
            {
                _siloState.NotifyMembershipChanged(silo.Id, joinedEmployeeId);
                _siloState.NotifySiloChanged(silo);
            }
        }

        await FinalizeReviewedJoinRequestAsync(request, clearRecipientIds, cancellationToken);
        return SpokesResult<SiloJoinRequest>.Success(request);
    }

    public async Task<SpokesResult<SiloJoinRequest>> RejectRequestAsync(
        string requestId,
        string actingUserId,
        string? reviewNote = null,
        CancellationToken cancellationToken = default)
    {
        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult<SiloJoinRequest>.Failure("User is not authorized to review join requests.", "ACCESS_DENIED");
        }

        SiloJoinRequest request;
        List<string> clearRecipientIds;
        lock (_lock)
        {
            if (!TryLoadPendingRequestForReviewLocked(requestId, actor, out request!, out clearRecipientIds!, out var loadFailure))
            {
                return loadFailure!;
            }

            request.ResolutionKind = SiloJoinResolutionKind.Rejected;
            RecordReviewOutcomeLocked(request, SiloJoinRequestStatus.Rejected, actor, reviewNote);
        }

        await FinalizeReviewedJoinRequestAsync(request, clearRecipientIds, cancellationToken);
        return SpokesResult<SiloJoinRequest>.Success(request);
    }

    private bool TryLoadPendingRequestForReviewLocked(
        string requestId,
        Employee actor,
        out SiloJoinRequest? request,
        out List<string>? clearRecipientIds,
        out SpokesResult<SiloJoinRequest>? failure)
    {
        clearRecipientIds = null;
        failure = null;

        request = _requests.GetById(requestId);
        if (request == null)
        {
            failure = SpokesResult<SiloJoinRequest>.Failure("Join request not found.", "NOT_FOUND");
            return false;
        }

        if (!string.Equals(request.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
        {
            failure = SpokesResult<SiloJoinRequest>.Failure("Join request has already been reviewed.", "INVALID_STATE");
            return false;
        }

        if (!CanReviewRequest(actor, request))
        {
            failure = SpokesResult<SiloJoinRequest>.Failure("You do not have permission to review this join request.", "ACCESS_DENIED");
            return false;
        }

        // Capture recipients while request is still Pending (preserves email-conflict admin recipients)
        clearRecipientIds = ResolveNotificationRecipients(request);
        return true;
    }

    private void RecordReviewOutcomeLocked(SiloJoinRequest request, string status, Employee actor, string? reviewNote)
    {
        request.Status = status;
        request.ReviewedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        request.ReviewedByEmployeeId = actor.Id;
        request.ReviewedByName = actor.FullName;
        request.ReviewNote = reviewNote?.Trim() ?? string.Empty;
        _requests.Save(request);
    }

    private async Task FinalizeReviewedJoinRequestAsync(SiloJoinRequest request, List<string> clearRecipientIds, CancellationToken cancellationToken)
    {
        _notificationQueue?.PurgeForJoinRequest(request.Id);
        await ClearJoinRequestNotificationsAsync(request.Id, clearRecipientIds, cancellationToken);
        _siloState.NotifyJoinRequestChanged(request);
    }

    public List<SiloJoinRequest> GetRequestsForManager(Employee? viewer, string? siloIdFilter = null, bool pendingOnly = false, bool includeServerWide = false)
    {
        if (viewer is not { IsActive: true, IsSuspended: false, IsBanned: false }) return [];

        IEnumerable<SiloJoinRequest> query = _requests.GetAll()
            .Where(r => CanReviewRequest(viewer, r));

        if (!string.IsNullOrWhiteSpace(siloIdFilter))
        {
            query = query.Where(r =>
                string.Equals(r.SiloId, siloIdFilter, StringComparison.Ordinal) ||
                (includeServerWide && string.IsNullOrWhiteSpace(r.SiloId)));
        }

        if (pendingOnly)
        {
            query = query.Where(r => string.Equals(r.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase));
        }

        return query.OrderByDescending(r => r.CreatedAtUtc).ToList();
    }

    public int GetPendingRequestCountForUser(Employee? viewer, string? siloIdFilter = null, bool includeServerWide = false) =>
        GetRequestsForManager(viewer, siloIdFilter, pendingOnly: true, includeServerWide: includeServerWide).Count;

    public List<SiloJoinRequest> GetRequestsForOpenIdAccount(string? openIdAccountId) =>
        _requests.GetForOpenIdAccount(openIdAccountId);

    public int DismissPendingRequestsForOpenIdAccount(string openIdAccountId, string linkedEmployeeId)
    {
        if (string.IsNullOrWhiteSpace(openIdAccountId) || string.IsNullOrWhiteSpace(linkedEmployeeId))
            return 0;

        var resolved = new List<(SiloJoinRequest Request, List<string> Recipients)>();
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        lock (_lock)
        {
            var pending = _requests.GetForOpenIdAccount(openIdAccountId)
                .Where(r => string.Equals(r.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var req in pending)
            {
                var recipients = ResolveNotificationRecipients(req);
                req.Status = SiloJoinRequestStatus.Approved;
                req.EmployeeId = linkedEmployeeId;
                req.ResolutionKind = SiloJoinResolutionKind.LinkedExistingEmployee;
                req.ReviewedAtUtc = now;
                req.ReviewedByEmployeeId = linkedEmployeeId;
                req.ReviewedByName = "Self-Linked";
                req.ReviewNote = "Linked directly by member in User Settings.";
                _requests.Save(req);
                resolved.Add((req, recipients));
            }
        }

        foreach (var (req, recipients) in resolved)
        {
            _notificationQueue?.PurgeForJoinRequest(req.Id);
            _ = ClearJoinRequestNotificationsAsync(req.Id, recipients, CancellationToken.None);
            _siloState.NotifyJoinRequestChanged(req);
        }

        return resolved.Count;
    }

    public bool CanReviewRequest(Employee? actor, SiloJoinRequest request) =>
        SiloAuthorizationHelper.CanReviewJoinRequest(actor, request, _silos, _employees, _openIdAccounts);

    public JoinRequestEmailMatchInfo GetEmailMatchForRequest(SiloJoinRequest? request, Employee? viewer)
    {
        if (request == null ||
            viewer is not { IsActive: true, IsSuspended: false, IsBanned: false } ||
            !string.IsNullOrWhiteSpace(request.EmployeeId) ||
            string.IsNullOrWhiteSpace(request.OpenIdAccountId))
        {
            return JoinRequestEmailMatchInfo.None;
        }

        var matches = FindEmployeesMatchingEmail(ResolveRequestEmail(request));
        if (matches.Count == 0)
        {
            return JoinRequestEmailMatchInfo.None;
        }

        var visible = new List<JoinRequestEmailMatchCandidate>();
        bool hasHidden = false;

        foreach (var emp in matches)
        {
            bool canReveal = viewer.IsEffectiveAdmin ||
                             (_privacyService != null && _privacyService.CanDiscoverUser(viewer, emp));
            if (canReveal)
            {
                visible.Add(new JoinRequestEmailMatchCandidate(
                    EmployeeId: emp.Id,
                    DisplayName: !string.IsNullOrWhiteSpace(emp.FullName) ? emp.FullName : emp.Email,
                    Email: emp.Email,
                    IsActive: emp.IsActive,
                    IsSuspended: emp.IsSuspended,
                    IsBanned: emp.IsBanned));
            }
            else
            {
                hasHidden = true;
            }
        }

        return new JoinRequestEmailMatchInfo(true, visible, hasHidden);
    }

    private string ResolveRequestEmail(SiloJoinRequest request) =>
        SiloAuthorizationHelper.ResolveRequestEmail(request, _openIdAccounts);

    private List<Employee> FindEmployeesMatchingEmail(string? email) =>
        SiloAuthorizationHelper.FindEmployeesMatchingEmail(email, _employees);

    private Employee CreateProvisionedEmployee(OpenIdAccount account, SiloJoinRequest request)
    {
        var rawName = !string.IsNullOrWhiteSpace(request.DisplayName)
            ? request.DisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(account.Name) ? account.Name.Trim() : (account.Email ?? "Member"));

        var parts = rawName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : rawName;
        var lastName = parts.Length > 1 ? parts[1] : string.Empty;

        var emp = new Employee
        {
            Id = Guid.NewGuid().ToString(),
            FirstName = firstName,
            LastName = lastName,
            Email = account.Email ?? request.Email ?? string.Empty,
            IsActive = true,
            IsAdmin = false
        };

        var profile = _companyProfile.Get();
        if (profile != null && !string.IsNullOrWhiteSpace(profile.DefaultPermissionGroupId))
        {
            var defaultGroup = profile.PermissionGroups.FirstOrDefault(g => g.Id == profile.DefaultPermissionGroupId);
            if (defaultGroup != null)
            {
                emp.PermissionGroupIds = [defaultGroup.Id];
                emp.PermissionGroups = [defaultGroup];
            }
        }

        if (emp.PermissionGroupIds.Count == 0)
        {
            emp.Permissions =
            [
                AppPermissions.Chat.Use,
                AppPermissions.Calendar.View,
                AppPermissions.Meetings.View,
                AppPermissions.Meetings.Create,
                AppPermissions.Silos.Request
            ];
        }

        return emp;
    }

    private async Task NotifyManagersOfJoinRequestAsync(SiloJoinRequest request, Silo? silo, CancellationToken cancellationToken)
    {
        if (_notificationRouting == null) return;

        try
        {
            var targetIds = ResolveNotificationRecipients(request);
            if (targetIds.Count == 0) return;

            var configuredServerName = _companyProfile.Get()?.CompanyName?.Trim();
            var siloName = silo?.Name ?? (!string.IsNullOrWhiteSpace(configuredServerName) ? configuredServerName : "Server");
            var requesterName = string.IsNullOrWhiteSpace(request.DisplayName) ? "A user" : request.DisplayName;
            await _notificationRouting.RouteSiloJoinRequestNotificationAsync(
                request,
                siloName,
                requesterName,
                targetIds,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SiloJoinService] Failed to dispatch join request notification for request {RequestId}", request.Id);
        }
    }

    private async Task NotifyAdminsOfSiloCreationRequestAsync(SiloCreationRequest request, CancellationToken cancellationToken)
    {
        if (_notificationRouting == null) return;

        try
        {
            var targetIds = ResolveSiloCreationNotificationRecipients(request);
            if (targetIds.Count == 0) return;

            var requesterName = string.IsNullOrWhiteSpace(request.RequesterDisplayName) ? "A user" : request.RequesterDisplayName;
            await _notificationRouting.RouteSiloCreationRequestNotificationAsync(
                request,
                requesterName,
                targetIds,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SiloJoinService] Failed to dispatch silo creation request notification for request {RequestId}", request.Id);
        }
    }

    private async Task ClearJoinRequestNotificationsAsync(string requestId, IReadOnlyCollection<string> recipientIds, CancellationToken cancellationToken)
    {
        if (_notificationRouting == null || recipientIds.Count == 0) return;

        try
        {
            await _notificationRouting.ClearModerationNotificationAsync(
                ModerationNotificationTags.ForJoinRequest(requestId),
                recipientIds,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SiloJoinService] Failed to clear join request notifications for request {RequestId}", requestId);
        }
    }

    private async Task ClearSiloCreationRequestNotificationsAsync(string requestId, IReadOnlyCollection<string> recipientIds, CancellationToken cancellationToken)
    {
        if (_notificationRouting == null || recipientIds.Count == 0) return;

        try
        {
            await _notificationRouting.ClearModerationNotificationAsync(
                ModerationNotificationTags.ForSiloCreationRequest(requestId),
                recipientIds,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SiloJoinService] Failed to clear silo creation request notifications for request {RequestId}", requestId);
        }
    }

    private List<string> ResolveNotificationRecipients(SiloJoinRequest request)
    {
        var recipients = new HashSet<string>(StringComparer.Ordinal);
        foreach (var emp in _employees.GetAll())
        {
            if (CanReviewRequest(emp, request))
            {
                recipients.Add(emp.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.EmployeeId))
        {
            recipients.Remove(request.EmployeeId);
        }

        return [.. recipients];
    }

    private List<string> ResolveSiloCreationNotificationRecipients(SiloCreationRequest request)
    {
        var recipients = new HashSet<string>(StringComparer.Ordinal);
        foreach (var emp in _employees.GetAll())
        {
            if (_siloService.CanManageAllSilos(emp))
            {
                recipients.Add(emp.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.RequesterEmployeeId))
        {
            recipients.Remove(request.RequesterEmployeeId);
        }

        return [.. recipients];
    }

    private static string GenerateRawToken()
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static string ComputeTokenHash(string rawToken)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexString(hashBytes);
    }

    /// <summary>
    /// Normalizes a human-typed access code by removing whitespace/hyphens and uppercasing
    /// so codes like "ABCD-EFGH", "abcd efgh", and "ABCDEFGH" match identically.
    /// </summary>
    public static string NormalizeAccessCode(string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode)) return string.Empty;
        var sb = new StringBuilder(rawCode.Length);
        foreach (char c in rawCode)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }
        return sb.ToString();
    }

    public static string ComputeAccessCodeHash(string rawCode)
    {
        var normalized = NormalizeAccessCode(rawCode);
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"spokes-access-code-v1:{normalized}"));
        return Convert.ToHexString(hashBytes);
    }

    /// <summary>
    /// Generates an unambiguous 8-character human-friendly access code formatted as <c>XXXX-XXXX</c>
    /// (excluding visually confusing characters 0/O and 1/I/L).
    /// </summary>
    public static string GenerateFriendlyAccessCode()
    {
        const string alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[9];
        for (int i = 0; i < 8; i++)
        {
            int dst = i < 4 ? i : i + 1;
            chars[dst] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        chars[4] = '-';
        return new string(chars);
    }

    private string EncryptRawToken(string rawToken)
    {
        if (_encryptionService != null)
        {
            return _encryptionService.Encrypt(rawToken);
        }
        return rawToken;
    }

    // ─── Silo Creation Requests ─────────────────────────────────────────────

    public async Task<SpokesResult<SiloCreationRequest>> SubmitSiloCreationRequestAsync(
        SubmitSiloCreationRequestInput input,
        string requesterEmployeeId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (_creationRequests == null)
        {
            return SpokesResult<SiloCreationRequest>.Failure("Silo requests are not available.", "UNAVAILABLE");
        }

        var requester = _employees.GetById(requesterEmployeeId);
        if (requester is not { IsActive: true, IsSuspended: false, IsBanned: false } || !_siloService.CanRequestSilo(requester))
        {
            return SpokesResult<SiloCreationRequest>.Failure("You do not have permission to request a new silo.", "ACCESS_DENIED");
        }

        var trimmedName = input.RequestedName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return SpokesResult<SiloCreationRequest>.Failure("Silo name is required.", "INVALID_INPUT");
        }

        var existingSilos = _silos.GetAll();
        if (existingSilos.Any(s => string.Equals(s.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            return SpokesResult<SiloCreationRequest>.Failure("A silo with this name already exists.", "DUPLICATE_NAME");
        }

        if (_creationRequests.HasPendingByRequesterAndName(requester.Id, trimmedName))
        {
            return SpokesResult<SiloCreationRequest>.Failure("You already have a pending request for this silo name.", "DUPLICATE_REQUEST");
        }

        string resolvedColor;
        if (string.IsNullOrWhiteSpace(input.Color))
        {
            resolvedColor = _siloService.GetFirstUnusedColor();
        }
        else if (!HexColorHelper.TryNormalizeHex(input.Color, out resolvedColor))
        {
            return SpokesResult<SiloCreationRequest>.Failure("Invalid color format. Use a hex color like #7E6FFF.", "INVALID_COLOR");
        }

        string resolvedIcon;
        if (string.IsNullOrWhiteSpace(input.Icon))
        {
            resolvedIcon = _siloService.GetFirstUnusedIcon();
        }
        else if (!SvgIconValidator.IsValidIconSvg(input.Icon))
        {
            return SpokesResult<SiloCreationRequest>.Failure("Invalid silo icon.", "INVALID_ICON");
        }
        else
        {
            resolvedIcon = input.Icon.Trim();
        }

        if (existingSilos.Any(s => string.Equals(SiloConstants.ResolveColor(s.Color), resolvedColor, StringComparison.OrdinalIgnoreCase)))
        {
            return SpokesResult<SiloCreationRequest>.Failure("Another silo is already using this color. Choose a unique color.", "DUPLICATE_COLOR");
        }

        if (existingSilos.Any(s => string.Equals(SiloConstants.ResolveIcon(s.Icon), resolvedIcon, StringComparison.Ordinal)))
        {
            return SpokesResult<SiloCreationRequest>.Failure("Another silo is already using this icon. Choose a unique icon.", "DUPLICATE_ICON");
        }

        var request = new SiloCreationRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            RequesterEmployeeId = requester.Id,
            RequesterDisplayName = requester.FullName,
            RequesterEmail = requester.Email ?? string.Empty,
            RequestedName = trimmedName,
            Description = input.Description?.Trim() ?? string.Empty,
            Color = resolvedColor,
            Icon = resolvedIcon,
            Status = SiloCreationRequestStatus.Pending,
            CreatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime
        };

        _creationRequests.Save(request);
        _siloState.NotifySiloCreationRequestCreated(request);
        await NotifyAdminsOfSiloCreationRequestAsync(request, cancellationToken);
        return SpokesResult<SiloCreationRequest>.Success(request);
    }

    public async Task<SpokesResult<(SiloCreationRequest Request, Silo CreatedSilo)>> ApproveSiloCreationRequestAsync(
        string requestId,
        string actingUserId,
        string? reviewNote = null,
        CancellationToken cancellationToken = default)
    {
        if (_creationRequests == null)
        {
            return SpokesResult<(SiloCreationRequest, Silo)>.Failure("Silo requests are not available.", "UNAVAILABLE");
        }

        var reviewer = _employees.GetById(actingUserId);
        if (reviewer is not { IsActive: true, IsSuspended: false, IsBanned: false } || !_siloService.CanManageAllSilos(reviewer))
        {
            return SpokesResult<(SiloCreationRequest, Silo)>.Failure("Only administrators can approve silo requests.", "ACCESS_DENIED");
        }

        var req = _creationRequests.GetById(requestId);
        if (req == null)
        {
            return SpokesResult<(SiloCreationRequest, Silo)>.Failure("Silo request not found.", "NOT_FOUND");
        }

        if (!string.Equals(req.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
        {
            return SpokesResult<(SiloCreationRequest, Silo)>.Failure("This silo request has already been reviewed.", "INVALID_STATE");
        }

        // Resolve color/icon safely in case another silo took them while the request was pending
        var existingSilos = _silos.GetAll();
        var safeReqColor = SiloConstants.ResolveColor(req.Color);
        var safeReqIcon = SiloConstants.ResolveIcon(req.Icon);
        var colorToUse = existingSilos.Any(s => string.Equals(SiloConstants.ResolveColor(s.Color), safeReqColor, StringComparison.OrdinalIgnoreCase))
            ? _siloService.GetFirstUnusedColor()
            : safeReqColor;
        var iconToUse = existingSilos.Any(s => string.Equals(SiloConstants.ResolveIcon(s.Icon), safeReqIcon, StringComparison.Ordinal))
            ? _siloService.GetFirstUnusedIcon()
            : safeReqIcon;

        var createRes = await _siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: req.RequestedName,
            Description: req.Description,
            Icon: iconToUse,
            Color: colorToUse,
            MemberIds: [req.RequesterEmployeeId],
            ManagerIds: [req.RequesterEmployeeId]), reviewer.Id);

        if (!createRes.IsSuccess || createRes.Value == null)
        {
            return SpokesResult<(SiloCreationRequest, Silo)>.Failure(
                createRes.ErrorMessage ?? "Failed to create requested silo.",
                createRes.Code ?? "CREATE_FAILED");
        }

        req.Status = SiloCreationRequestStatus.Approved;
        req.ReviewedByEmployeeId = reviewer.Id;
        req.ReviewedByName = reviewer.FullName;
        req.ReviewedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        req.ReviewNote = string.IsNullOrWhiteSpace(reviewNote) ? null : reviewNote.Trim();
        req.CreatedSiloId = createRes.Value.Id;
        _creationRequests.Save(req);
        _notificationQueue?.PurgeForSiloCreationRequest(req.Id);
        await ClearSiloCreationRequestNotificationsAsync(req.Id, ResolveSiloCreationNotificationRecipients(req), cancellationToken);
        _siloState.NotifySiloCreationRequestChanged(req);

        return SpokesResult<(SiloCreationRequest, Silo)>.Success((req, createRes.Value));
    }

    public SpokesResult<SiloCreationRequest> DeclineSiloCreationRequest(
        string requestId,
        string actingUserId,
        string? reviewNote = null)
    {
        if (_creationRequests == null)
        {
            return SpokesResult<SiloCreationRequest>.Failure("Silo requests are not available.", "UNAVAILABLE");
        }

        var reviewer = _employees.GetById(actingUserId);
        if (reviewer is not { IsActive: true, IsSuspended: false, IsBanned: false } || !_siloService.CanManageAllSilos(reviewer))
        {
            return SpokesResult<SiloCreationRequest>.Failure("Only administrators can decline silo requests.", "ACCESS_DENIED");
        }

        var req = _creationRequests.GetById(requestId);
        if (req == null)
        {
            return SpokesResult<SiloCreationRequest>.Failure("Silo request not found.", "NOT_FOUND");
        }

        if (!string.Equals(req.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
        {
            return SpokesResult<SiloCreationRequest>.Failure("This silo request has already been reviewed.", "INVALID_STATE");
        }

        req.Status = SiloCreationRequestStatus.Declined;
        req.ReviewedByEmployeeId = reviewer.Id;
        req.ReviewedByName = reviewer.FullName;
        req.ReviewedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        req.ReviewNote = string.IsNullOrWhiteSpace(reviewNote) ? null : reviewNote.Trim();
        _creationRequests.Save(req);
        _notificationQueue?.PurgeForSiloCreationRequest(req.Id);
        _ = ClearSiloCreationRequestNotificationsAsync(req.Id, ResolveSiloCreationNotificationRecipients(req), CancellationToken.None);
        _siloState.NotifySiloCreationRequestChanged(req);

        return SpokesResult<SiloCreationRequest>.Success(req);
    }

    public List<SiloCreationRequest> GetSiloCreationRequestsForAdmin(Employee? viewer, bool pendingOnly = false)
    {
        if (_creationRequests == null || !_siloService.CanManageAllSilos(viewer)) return [];
        return _creationRequests.GetOrdered(pendingOnly);
    }

    public int GetPendingSiloCreationRequestCountForUser(Employee? viewer)
    {
        if (_creationRequests == null || !_siloService.CanManageAllSilos(viewer)) return 0;
        return _creationRequests.GetPendingCount();
    }
}
