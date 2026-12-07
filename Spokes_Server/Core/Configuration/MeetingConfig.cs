namespace Spokes_Server.Core.Configuration;

/// <summary>
/// Server-wide configuration for standalone Meetings.
/// </summary>
public class MeetingConfig
{
    /// <summary>
    /// Server-wide enable switch for the Meetings feature.
    /// Defaults to false (opt-in) on new installs and upgrades from releases prior to Meetings.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Default idle auto-close timeout (in minutes) after the last participant leaves a standalone meeting.
    /// Null disables empty-room auto-close by default.
    /// </summary>
    public int? DefaultAutoCloseWhenEmptyMinutes { get; set; } = 30;
}
