namespace Spokes_Server.Core.Models.HR;

using Spokes_Server.Core.Data;

public class Team : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is Team other && Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();
    public string Name { get; set; } = string.Empty;
    public string LeaderId { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Color { get; set; } = "#1E88E5"; // Default Blue

    /// <summary>
    /// Owning parent Silo ID. Legacy null values resolve to the default silo.
    /// </summary>
    public string? SiloId { get; set; }

    /// <summary>
    /// Explicit member Employee IDs belonging to this group/team, enabling users to hold
    /// memberships in groups across multiple silos while preserving <see cref="Employee.TeamId"/>
    /// as the primary HR team for Business Edition.
    /// </summary>
    public List<string> MemberIds { get; set; } = [];
}



