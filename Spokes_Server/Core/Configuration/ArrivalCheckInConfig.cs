namespace Spokes_Server.Core.Configuration;

/// <summary>
/// Server-wide configuration for Zero-Tracking Safe Arrival Check-Ins.
/// </summary>
public class ArrivalCheckInConfig
{
    public const int MinExpiryHours = 1;
    public const int MaxExpiryHours = 24;
    public const int DefaultExpiryHoursValue = 6;

    /// <summary>
    /// Server-wide enable switch for Safe Arrival Check-Ins.
    /// Defaults to true so Family servers have zero-tracking arrival check-ins ready out of the box.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Default trip expiration window (in hours) before an unconfirmed "On the way" check-in automatically expires.
    /// </summary>
    public int DefaultExpiryHours { get; set; } = DefaultExpiryHoursValue;
}
