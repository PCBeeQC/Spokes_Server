namespace Spokes_Server.Core.Models.Communication;

using Spokes_Server.Core.Data;

public class ChatCategory : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is ChatCategory other && Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();

    /// <summary>
    /// Display name for the category.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Global display order for organizing custom categories in the sidebar.
    /// </summary>
    public int DisplayOrder { get; set; }

    /// <summary>
    /// Determines if this is an undeletable system category.
    /// </summary>
    public bool IsSystem { get; set; }

    /// <summary>
    /// Owning Silo ID for silo-scoped channel categories (both each silo's default bucket and custom categories).
    /// Null for server-wide system buckets (Projects, Teams, Group Chats, Direct Messages, Archived).
    /// </summary>
    public string? SiloId { get; set; }

    /// <summary>
    /// True when this category is the primary default channel bucket for its owning Silo.
    /// </summary>
    public bool IsSiloDefault { get; set; }
}
