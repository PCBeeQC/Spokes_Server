using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Security.ExternalShare;

/// <summary>
/// Modular per-datatype security and lifecycle contract for external share links
/// (mirroring <c>IFileAccessProvider</c>). Each shareable domain (Meetings, Albums, Events, Lists, Frames)
/// implements one provider so core auth/security infrastructure stays resource-agnostic and fail-closed.
/// </summary>
public interface IExternalShareResourceProvider
{
    /// <summary>
    /// Canonical lowercase resource type key (e.g. <c>"meeting"</c>, <c>"album"</c>, <c>"event"</c>).
    /// </summary>
    string ResourceType { get; }

    /// <summary>
    /// Optional human-readable toggle title rendered dynamically inside the Admin External Sharing settings card.
    /// Leave empty when the resource type uses a bespoke toggle in <c>FeaturesSettingsSection</c>.
    /// </summary>
    string SettingsToggleTitle => string.Empty;

    /// <summary>
    /// Optional description shown below <see cref="SettingsToggleTitle"/> in the Admin External Sharing settings card.
    /// </summary>
    string SettingsToggleDescription => string.Empty;

    /// <summary>
    /// Returns <c>true</c> when this provider contributes a per-resource toggle to the Admin External Sharing card.
    /// </summary>
    bool ShowInExternalShareSettings => !string.IsNullOrWhiteSpace(SettingsToggleTitle);

    /// <summary>
    /// Determines whether external sharing is currently enabled for a link with the given
    /// domain <paramref name="settings"/> under the active <paramref name="profile"/>.
    /// Defaults to <see cref="ExternalShareConfig.IsResourceTypeEnabled"/> for <see cref="ResourceType"/>.
    /// </summary>
    bool IsShareEnabled(CompanyProfile profile, JsonObject? settings) =>
        profile?.ExternalShare.IsResourceTypeEnabled(ResourceType) == true;

    /// <summary>
    /// Validates whether <paramref name="creator"/> is allowed to create an external share link
    /// for <paramref name="resourceId"/> with the requested capabilities, domain settings, and token format.
    /// Also responsible for domain-specific short-code safety checks (e.g. verifying lobby is enabled when no passcode is set).
    /// </summary>
    SpokesResult ValidateCreateGrant(
        Employee creator,
        string resourceId,
        IReadOnlySet<string> capabilities,
        JsonObject settings,
        bool isShortCode,
        bool hasPasscode);

    /// <summary>
    /// Shared fail-closed grant/resource-type, anti-IDOR target ID, and required-capability check
    /// reused by resource providers inside <see cref="AuthorizeAccess"/>.
    /// </summary>
    static bool MatchesGrantTargetAndCapability(
        ExternalShareLink grant,
        string expectedResourceType,
        string targetResourceType,
        string targetResourceId,
        string requiredCapability)
    {
        if (!string.Equals(grant.ResourceType, expectedResourceType, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(targetResourceType, expectedResourceType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool idMatches = string.Equals(targetResourceId, grant.Id, StringComparison.Ordinal) ||
                         string.Equals(targetResourceId, grant.ResourceId, StringComparison.Ordinal);
        if (!idMatches)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requiredCapability) && !grant.Capabilities.Contains(requiredCapability))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Runtime fail-closed access gate invoked by <c>ExternalShareAuthorizationHandler</c>
    /// and public controllers to verify whether <paramref name="grant"/> + <paramref name="session"/>
    /// authorizes <paramref name="requiredCapability"/> on <paramref name="targetResourceId"/>.
    /// </summary>
    bool AuthorizeAccess(
        ExternalShareLink grant,
        ExternalGuestSession session,
        string targetResourceType,
        string targetResourceId,
        string requiredCapability);

    /// <summary>
    /// Builds the allowlisted public landing summary and destination path for <c>/s/{token}</c>.
    /// Return <c>null</c> if the backing resource no longer exists or is closed.
    /// </summary>
    Task<PublicShareLandingDto?> BuildLandingInfoAsync(
        ExternalShareLink grant,
        Employee? authenticatedMember,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Determines whether removing the passcode from <paramref name="grant"/> is permitted by this
    /// resource provider's security invariants (for example, short-code links must retain a guard).
    /// Defaults to allowing passcode removal only for non-short-code links.
    /// </summary>
    bool CanRemovePasscode(ExternalShareLink grant) => !grant.IsShortCode;

    /// <summary>
    /// Validates whether the creator of <paramref name="grant"/> still retains authorization
    /// to share and keep active access to the backing resource.
    /// </summary>
    bool IsCreatorStillAuthorized(ExternalShareLink grant, Employee creator) => true;

    /// <summary>
    /// Determines whether <paramref name="actor"/> is authorized to view, reveal, or copy <paramref name="grant"/>.
    /// Defaults to the link creator only.
    /// </summary>
    bool CanViewGrant(ExternalShareLink grant, Employee actor) =>
        string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal);

    /// <summary>
    /// Determines whether <paramref name="actor"/> is authorized to revoke <paramref name="grant"/>.
    /// Defaults to the link creator only.
    /// </summary>
    bool CanRevokeGrant(ExternalShareLink grant, Employee actor) =>
        string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal);

    /// <summary>
    /// Default lifetime for guest sessions minted when redeeming a link of this resource type
    /// (always capped by <see cref="ExternalShareLink.ExpiresAtUtc"/> when finite).
    /// </summary>
    TimeSpan GetGuestSessionDuration(ExternalShareLink grant) => TimeSpan.FromHours(24);

    /// <summary>
    /// Executes domain-specific cleanup immediately when a share grant is revoked or expires
    /// (for example, disconnecting guest WebRTC participants from LiveKit).
    /// </summary>
    Task OnGrantRevokedAsync(ExternalShareLink grant, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes domain-specific cleanup when a single guest session is revoked or kicked.
    /// </summary>
    Task OnGuestSessionRevokedAsync(
        ExternalShareLink grant,
        ExternalGuestSession session,
        CancellationToken cancellationToken = default);
}
