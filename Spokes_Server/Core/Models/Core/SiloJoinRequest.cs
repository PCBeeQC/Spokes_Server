using System;
using System.Collections.Generic;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Models.Core;

public static class SiloJoinRequestStatus
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

public static class SiloJoinResolutionKind
{
    public const string None = "";
    public const string AddedToSilo = "AddedToSilo";
    public const string CreatedNewEmployee = "CreatedNewEmployee";
    public const string LinkedExistingEmployee = "LinkedExistingEmployee";
    public const string Rejected = "Rejected";
}

/// <summary>
/// A pending or reviewed request to join a Silo (or the server via an external IdP).
/// Identity-agnostic: supports both existing Spokes employees and unlinked OpenID / Multi-IdP accounts.
/// </summary>
public class SiloJoinRequest : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Target silo ID (nullable for server-wide IdP approval requests).
    /// </summary>
    public string? SiloId { get; set; }

    /// <summary>
    /// Silo IDs explicitly granted when this request was approved.
    /// Null indicates a legacy record prior to multi-silo assignment; an empty list indicates explicit approval with 0 silos.
    /// </summary>
    public List<string>? AssignedSiloIds { get; set; }

    public string? InviteLinkId { get; set; }
    public string InviteLinkLabel { get; set; } = string.Empty;

    /// <summary>
    /// Populated when the requester already has a Spokes Employee account (or after approval creates/links one).
    /// </summary>
    public string? EmployeeId { get; set; }

    /// <summary>
    /// Populated when the requester authenticated via OIDC / future Multi-IdP relay before having an Employee record.
    /// </summary>
    public string? OpenIdAccountId { get; set; }

    /// <summary>
    /// Identity provider tag (e.g. "oidc", or future "google", "apple", "facebook", "discord").
    /// </summary>
    public string IdentityProvider { get; set; } = "oidc";

    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;

    public string Status { get; set; } = SiloJoinRequestStatus.Pending;
    public string ResolutionKind { get; set; } = SiloJoinResolutionKind.None;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ReviewedAtUtc { get; set; }
    public string? ReviewedByEmployeeId { get; set; }
    public string ReviewedByName { get; set; } = string.Empty;
    public string ReviewNote { get; set; } = string.Empty;
}
