namespace Spokes_Server.Core.Models.HR;

using Spokes_Server.Core.Data;

public class CalendarEvent : IDataEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is CalendarEvent other && Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();
    public string EmployeeId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty; // Optional link to a project

    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public bool IsAllDay { get; set; }

    public string Location { get; set; } = string.Empty;

    public string ExternalParticipant { get; set; } = string.Empty;

    // Future-proofing
    public List<string> Attendees { get; set; } = [];
    public List<string> InvitedTeamIds { get; set; } = [];
    /// <summary>
    /// Chat channels where this event has been shared via #event mention.
    /// Grants channel members view and self-RSVP access without adding the event to their personal calendar until they RSVP.
    /// </summary>
    public List<string> SharedWithChannelIds { get; set; } = [];
    public string Category { get; set; } = string.Empty; // Category Name
    public string CategoryId { get; set; } = string.Empty; // Creator's category ID
    public string CategoryColor { get; set; } = "Info"; // Snapshot of category color

    public bool IsCompanyWide { get; set; }

    /// <summary>
    /// Optional Silo scope for legacy single-silo all-member events. Preserved for backward compatibility
    /// alongside <see cref="SharedSiloIds"/>.
    /// </summary>
    public string? SiloId { get; set; }

    /// <summary>
    /// Silos this event is shared directly with. Members of any listed silo see the event on their calendar.
    /// </summary>
    public List<string> SharedSiloIds { get; set; } = [];

    /// <summary>
    /// Returns the union of <see cref="SharedSiloIds"/> and legacy <see cref="SiloId"/>.
    /// </summary>
    public HashSet<string> GetEffectiveSiloIds()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(SiloId))
        {
            set.Add(SiloId.Trim());
        }
        if (SharedSiloIds != null)
        {
            foreach (var id in SharedSiloIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    set.Add(id.Trim());
                }
            }
        }
        return set;
    }

    /// <summary>
    /// True when the event is a true server-wide all-silo event (<see cref="IsCompanyWide"/> with no silo scope).
    /// </summary>
    public bool IsServerWideAllSilos => IsCompanyWide && GetEffectiveSiloIds().Count == 0;

    /// <summary>
    /// Event-level reminders set by the organizer / creator.
    /// </summary>
    public List<CalendarReminder> Reminders { get; set; } = [];

    /// <summary>
    /// Per-user reminder preferences for this event (keyed by EmployeeId).
    /// Allows attendees to customize their reminders or mute alerts for this event.
    /// </summary>
    public Dictionary<string, CalendarUserReminderPreference> UserReminderPreferences { get; set; } = new();

    /// <summary>
    /// Resolves the effective reminders for a given user.
    /// Combines shared event reminders (unless the user opted out) and personal reminders.
    /// If the user muted the event, returns empty.
    /// Deduplicates reminders with identical trigger offsets.
    /// </summary>
    public List<CalendarReminder> GetEffectiveRemindersForUser(string userId, bool defaultMuteSharedAlerts = false)
    {
        if (string.IsNullOrEmpty(userId)) return Reminders ?? [];

        if (UserReminderPreferences != null && UserReminderPreferences.TryGetValue(userId, out var pref))
        {
            if (pref.IsMuted) return [];

            var list = new List<CalendarReminder>();
            if (pref.ReceiveEventReminders && Reminders != null)
            {
                list.AddRange(Reminders);
            }

            if (pref.PersonalReminders != null && pref.PersonalReminders.Count > 0)
            {
                list.AddRange(pref.PersonalReminders);
            }

            // Deduplicate reminders that have identical offset spans
            var seenOffsets = new HashSet<TimeSpan>();
            var deduplicated = new List<CalendarReminder>();
            foreach (var r in list)
            {
                if (seenOffsets.Add(r.ToTimeSpan()))
                {
                    deduplicated.Add(r);
                }
            }
            return deduplicated;
        }

        if (defaultMuteSharedAlerts && !string.Equals(userId, EmployeeId, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return Reminders ?? [];
    }
}



