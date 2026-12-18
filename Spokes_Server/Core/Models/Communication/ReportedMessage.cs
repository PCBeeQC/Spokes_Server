namespace Spokes_Server.Core.Models.Communication;

using Spokes_Server.Core.Data;

public class ReportedMessage : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is ReportedMessage other && Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();

    /// <summary>
    /// ID of the reported ChatMessage.
    /// </summary>
    public string MessageId { get; set; } = string.Empty;

    /// <summary>
    /// ID of the channel containing the reported message.
    /// </summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Employee ID of the user who submitted the report.
    /// </summary>
    public string ReporterId { get; set; } = string.Empty;

    /// <summary>
    /// Employee ID of the user whose message was reported.
    /// </summary>
    public string ReportedUserId { get; set; } = string.Empty;

    /// <summary>
    /// The reason selected by the reporter.
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// When the report was submitted.
    /// </summary>
    public DateTime ReportedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Status of the report: "Open", "Resolved", "Dismissed"
    /// </summary>
    public string Status { get; set; } = ReportedMessageStatus.Open;

    /// <summary>
    /// Snapshot of the message content at the time of reporting. 
    /// Crucial for E2E encrypted channels to allow moderators to view the offending message.
    /// </summary>
    public string SnapshotContent { get; set; } = string.Empty;

    /// <summary>
    /// Snapshot of attachments at the time of reporting.
    /// </summary>
    public List<ChatAttachment> Attachments { get; set; } = [];

    /// <summary>
    /// Action taken when the report was resolved (e.g., "Dismissed", "Deleted Message").
    /// </summary>
    public string ResolutionAction { get; set; } = string.Empty;

    /// <summary>
    /// The name of the moderator who resolved this report.
    /// </summary>
    public string ResolvedBy { get; set; } = string.Empty;
    public string ResolvedByEmployeeId { get; set; } = string.Empty;

    /// <summary>
    /// UTC timestamp when the report was dismissed or resolved.
    /// </summary>
    public DateTime? ResolvedAt { get; set; }

    /// <summary>
    /// True when this audit entry was created automatically by a moderator/silo manager
    /// directly deleting a message in chat (rather than from a user-submitted report).
    /// </summary>
    public bool IsDirectModerationAction { get; set; }
}

public static class ReportedMessageStatus
{
    public const string Open = "Open";
    public const string Resolved = "Resolved";
    public const string Dismissed = "Dismissed";
}

public static class ReportedMessageResolution
{
    public const string Dismissed = "Dismissed";
    public const string DeletedMessage = "Deleted Message";
    public const string ReinstatedMessage = "Reinstated Message";
    public const string DeletedContentPlaceholder = "content deleted";
    public const string DirectSiloManagerDeletionReason = "Deleted by Silo Manager";
    public const string DirectModeratorDeletionReason = "Deleted by Moderator";
}
