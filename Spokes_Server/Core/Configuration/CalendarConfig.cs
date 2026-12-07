namespace Spokes_Server.Core.Configuration;

/// <summary>
/// Server-wide configuration for the Calendar feature.
/// </summary>
public class CalendarConfig
{
    /// <summary>
    /// Server-wide enable switch for the Calendar feature.
    /// Defaults to true for non-breaking upgrades on existing servers.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
