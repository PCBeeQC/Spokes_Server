using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Silos;

public sealed record CreateSiloInviteLinkRequest(
    string? SiloId,
    string Label = "",
    DateTime? ExpiresAtUtc = null,
    int? MaxUses = null,
    bool RequireApproval = true,
    string? AccessCode = null);

public sealed record CreatedSiloInviteLink(
    SiloInviteLink Link,
    string RawToken,
    string? RawAccessCode = null);

public sealed record AccessCodeValidationOutcome(
    bool IsServerWideCode,
    SiloInviteLink? InviteLink,
    Silo? Silo,
    string? RawInviteToken,
    string? ServerCodeId = null);

public sealed record SiloInviteRedeemOutcome(
    bool JoinedImmediately,
    Silo? Silo,
    SiloJoinRequest? JoinRequest);

public sealed record SubmitSiloCreationRequestInput(
    string RequestedName,
    string Description = "",
    string? Color = null,
    string? Icon = null);

public sealed record JoinRequestEmailMatchCandidate(
    string EmployeeId,
    string DisplayName,
    string Email,
    bool IsActive,
    bool IsSuspended,
    bool IsBanned)
{
    public bool CanLink => IsActive && !IsBanned;
}

public sealed record JoinRequestEmailMatchInfo(
    bool HasMatch,
    IReadOnlyList<JoinRequestEmailMatchCandidate> VisibleMatches,
    bool HasHiddenMatches)
{
    public static readonly JoinRequestEmailMatchInfo None = new(false, [], false);
}

public interface ISiloJoinService
{
    SpokesResult<CreatedSiloInviteLink> CreateInviteLink(CreateSiloInviteLinkRequest request, string actingUserId);
    SpokesResult RevokeInviteLink(string linkId, string actingUserId);
    SpokesResult DeleteInviteLink(string linkId, string actingUserId);
    List<SiloInviteLink> GetInviteLinksForSilo(string siloId, string actingUserId);
    List<SiloInviteLink> GetServerWideInviteLinks(string actingUserId);
    string? TryDecryptRawToken(SiloInviteLink link);
    string? TryDecryptAccessCode(SiloInviteLink link);

    /// <summary>
    /// Validates a raw URL token and returns the active invite link + target silo (if any).
    /// </summary>
    SpokesResult<(SiloInviteLink Link, Silo? Silo)> ValidateInviteToken(string? rawToken);

    /// <summary>
    /// Validates a human-entered access code against active Silo/Server invite links and the
    /// reusable server-wide access code in <see cref="Core.Configuration.SocialAuthConfig"/>.
    /// </summary>
    SpokesResult<AccessCodeValidationOutcome> ValidateAccessCode(string? rawCode);

    /// <summary>
    /// Redeems an invite link for an existing Spokes employee: either joins immediately
    /// (when <see cref="SiloInviteLink.RequireApproval"/> is false) or submits a pending join request.
    /// </summary>
    Task<SpokesResult<SiloInviteRedeemOutcome>> RedeemForEmployeeAsync(
        string rawToken,
        string employeeId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a pending join request for an unlinked OIDC / future Multi-IdP account.
    /// </summary>
    Task<SpokesResult<SiloJoinRequest>> SubmitForOpenIdAccountAsync(
        string? rawToken,
        OpenIdAccount account,
        string identityProvider = "oidc",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves a pending join request. For existing employees, adds them to the assigned silo(s).
    /// For unlinked OpenID accounts, either creates a new Employee or (Admin-only) links to <paramref name="linkToExistingEmployeeId"/>.
    /// When <paramref name="assignedSiloIds"/> is provided (including an empty collection), grants exactly those silos
    /// after verifying the reviewer can manage each one. Never implicitly adds to the Default Silo.
    /// </summary>
    Task<SpokesResult<SiloJoinRequest>> ApproveRequestAsync(
        string requestId,
        string actingUserId,
        string? linkToExistingEmployeeId = null,
        string? reviewNote = null,
        IEnumerable<string>? assignedSiloIds = null,
        CancellationToken cancellationToken = default);

    Task<SpokesResult<SiloJoinRequest>> RejectRequestAsync(
        string requestId,
        string actingUserId,
        string? reviewNote = null,
        CancellationToken cancellationToken = default);

    bool CanReviewRequest(Employee? actor, SiloJoinRequest request);
    JoinRequestEmailMatchInfo GetEmailMatchForRequest(SiloJoinRequest? request, Employee? viewer);
    List<SiloJoinRequest> GetRequestsForManager(Employee? viewer, string? siloIdFilter = null, bool pendingOnly = false, bool includeServerWide = false);
    int GetPendingRequestCountForUser(Employee? viewer, string? siloIdFilter = null, bool includeServerWide = false);
    List<SiloJoinRequest> GetRequestsForOpenIdAccount(string? openIdAccountId);

    /// <summary>
    /// Resolves/dismisses any stale pending join requests for an <see cref="OpenIdAccount"/>
    /// that an authenticated member just linked to their own account via User Settings.
    /// </summary>
    int DismissPendingRequestsForOpenIdAccount(string openIdAccountId, string linkedEmployeeId);

    // ─── Silo Creation Requests (Silos.Request -> Admin / Silos.ManageAll review) ───
    Task<SpokesResult<SiloCreationRequest>> SubmitSiloCreationRequestAsync(
        SubmitSiloCreationRequestInput input,
        string requesterEmployeeId,
        CancellationToken cancellationToken = default);

    Task<SpokesResult<(SiloCreationRequest Request, Silo CreatedSilo)>> ApproveSiloCreationRequestAsync(
        string requestId,
        string actingUserId,
        string? reviewNote = null,
        CancellationToken cancellationToken = default);

    SpokesResult<SiloCreationRequest> DeclineSiloCreationRequest(
        string requestId,
        string actingUserId,
        string? reviewNote = null);

    List<SiloCreationRequest> GetSiloCreationRequestsForAdmin(Employee? viewer, bool pendingOnly = false);
    int GetPendingSiloCreationRequestCountForUser(Employee? viewer);
}
