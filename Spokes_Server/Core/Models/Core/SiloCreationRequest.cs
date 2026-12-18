using System;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Models.Core;

public static class SiloCreationRequestStatus
{
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Declined = "Declined";
}

/// <summary>
/// Represents a member's request to create a new Silo on the server, queued for
/// review by Server Admins or users holding <c>Silos.ManageAll</c>.
/// </summary>
public class SiloCreationRequest : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RequesterEmployeeId { get; set; } = string.Empty;
    public string RequesterDisplayName { get; set; } = string.Empty;
    public string RequesterEmail { get; set; } = string.Empty;

    public string RequestedName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Color { get; set; } = SiloConstants.DefaultColor;
    public string? Icon { get; set; }

    public string Status { get; set; } = SiloCreationRequestStatus.Pending;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public string? ReviewedByEmployeeId { get; set; }
    public string? ReviewedByName { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public string? ReviewNote { get; set; }
    public string? CreatedSiloId { get; set; }
}
