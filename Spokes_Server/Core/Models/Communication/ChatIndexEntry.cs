namespace Spokes_Server.Core.Models.Communication;

using System;
using System.Collections.Generic;

public class ChatIndexEntry
{
    public string Id { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public DateTime SentAt { get; set; }
    public string SenderId { get; set; } = string.Empty;
    public string? SenderDisplayName { get; set; }
    public bool IsDeleted { get; set; }
    public bool IsModerationDeleted { get; set; }
    public bool IsEncrypted { get; set; }

    /// <summary>
    /// Lowercase plain text for fast searching. 
    /// MUST BE NULL if IsEncrypted is true to prevent plaintext leaks.
    /// </summary>
    public string? SearchText { get; set; }
    public string? ReplyToId { get; set; }

    /// <summary>
    /// Pre-formatted preview text for sidebar display (e.g. "Sounds good!", "📷 Sent an image").
    /// MUST BE NULL if IsEncrypted is true to prevent plaintext leaks.
    /// </summary>
    public string? PreviewText { get; set; }

    /// <summary>
    /// IDs of any albums mentioned in this message. Stored in index metadata to avoid disk reads during album synchronization.
    /// </summary>
    public List<string> MentionedAlbumIds { get; set; } = [];

    /// <summary>
    /// IDs of any polls mentioned in this message. Stored in index metadata to avoid disk reads during cross-channel poll synchronization.
    /// </summary>
    public List<string> MentionedPollIds { get; set; } = [];

    /// <summary>
    /// IDs of any calendar events mentioned in this message. Stored in index metadata to avoid disk reads during channel event synchronization.
    /// </summary>
    public List<string> MentionedEventIds { get; set; } = [];

    /// <summary>
    /// True if the message contains image attachments or inline GIF media.
    /// </summary>
    public bool HasImages { get; set; }

    /// <summary>
    /// True if the message contains non-image file attachments.
    /// </summary>
    public bool HasFiles { get; set; }

    /// <summary>
    /// True if the message contains one or more web URLs.
    /// </summary>
    public bool HasLinks { get; set; }
}
