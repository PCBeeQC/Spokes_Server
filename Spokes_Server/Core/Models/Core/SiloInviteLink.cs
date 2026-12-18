using System;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Models.Core;

/// <summary>
/// IdP-agnostic invite link allowing existing or newly authenticating users to join a Silo
/// (or server-wide onboarding when <see cref="SiloId"/> is null).
/// Forward-compatible with code-gated Multi-IdP login flows.
/// </summary>
public class SiloInviteLink : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Target silo ID. Nullable to support future server-wide admin onboarding invites.
    /// </summary>
    public string? SiloId { get; set; }

    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 hex hash of the raw URL token.
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// AES-256-GCM encrypted copy of the raw token so managers can re-copy active invite URLs.
    /// </summary>
    public string EncryptedRawToken { get; set; } = string.Empty;

    /// <summary>
    /// Optional SHA-256 hex hash of a normalized short unlock code for code-gated Multi-IdP login.
    /// </summary>
    public string? AccessCodeHash { get; set; }

    /// <summary>
    /// AES-256-GCM encrypted copy of the short unlock code so admins/managers can view and share it.
    /// </summary>
    public string? EncryptedAccessCode { get; set; }

    /// <summary>
    /// Optional 8-character Crockford Base32 short join code (formatted as <c>XXXX-XXXX</c>) registered on
    /// <c>join.spokes.sh</c> via <c>Spokes_PushRelay</c> for zero-friction mobile onboarding.
    /// </summary>
    public string? RelayShortCode { get; set; }

    /// <summary>
    /// When true (default), redeeming the link creates a pending <see cref="SiloJoinRequest"/>
    /// that must be approved by a Silo Manager (or Admin). When false, existing employees join immediately.
    /// </summary>
    public bool RequireApproval { get; set; } = true;

    public string CreatedByEmployeeId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ExpiresAtUtc { get; set; }

    /// <summary>
    /// Optional maximum number of completed redemptions (null = unlimited).
    /// </summary>
    public int? MaxUses { get; set; }
    public int UseCount { get; set; }

    public bool IsRevoked { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedByEmployeeId { get; set; }

    public bool IsUsableAt(DateTime utcNow)
    {
        if (IsRevoked) return false;
        if (ExpiresAtUtc.HasValue && utcNow >= ExpiresAtUtc.Value) return false;
        if (MaxUses.HasValue && UseCount >= MaxUses.Value) return false;
        return true;
    }
}
