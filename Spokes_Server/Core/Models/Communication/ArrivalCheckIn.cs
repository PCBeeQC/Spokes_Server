namespace Spokes_Server.Core.Models.Communication;

using System;
using System.Text.Json.Serialization;
using Spokes_Server.Core.Data;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ArrivalCheckInStatus
{
    OnTheWay = 0,
    Arrived = 1,
    Cancelled = 2,
    Expired = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ArrivalTriggerMethod
{
    Unknown = 0,
    AutoWifi = 1,
    AutoGeofence = 2,
    Manual = 3
}

/// <summary>
/// Zero-tracking one-time arrival check-in posted into a DM or group chat channel.
/// Only the friendly destination label (e.g. "Home") is ever stored on the server;
/// GPS coordinates, Wi-Fi SSIDs, and BSSIDs remain strictly on the sender's device.
/// </summary>
public class ArrivalCheckIn : IDataEntity
{
    public const int MaxPlaceLabelLength = 60;
    public const int MaxNoteLength = 160;
    public const int MinExpiryMinutes = 30;
    public const int MaxExpiryMinutes = 24 * 60;

    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string ChannelId { get; set; } = string.Empty;

    public string MessageId { get; set; } = string.Empty;

    public string SenderId { get; set; } = string.Empty;

    /// <summary>
    /// Optional device identifier that armed this check-in, enabling cross-device reconciliation.
    /// </summary>
    public string? SenderDeviceId { get; set; }

    /// <summary>
    /// Friendly human label for the destination (e.g. "Home", "Mom's House"). Never contains coordinates or Wi-Fi metadata.
    /// </summary>
    public string PlaceLabel { get; set; } = "Home";

    /// <summary>
    /// Optional short message shown on the check-in card (e.g. "Driving home now").
    /// </summary>
    public string? Note { get; set; }

    public ArrivalCheckInStatus Status { get; set; } = ArrivalCheckInStatus.OnTheWay;

    public ArrivalTriggerMethod? ArrivalMethod { get; set; }

    /// <summary>
    /// True when armed on a mobile device with automatic on-device Home Wi-Fi / geofence monitoring.
    /// </summary>
    public bool IsAutomaticMonitoringArmed { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddHours(6);

    public DateTime? ArrivedAtUtc { get; set; }

    public DateTime? CancelledAtUtc { get; set; }

    /// <summary>
    /// Set when newer messages were posted after the original card and a compact confirmation reply was posted at the bottom of the channel.
    /// </summary>
    public string? ArrivalReplyMessageId { get; set; }

    [JsonIgnore]
    public bool IsActive => Status == ArrivalCheckInStatus.OnTheWay;

    public bool IsPastExpiry(DateTime utcNow) =>
        Status == ArrivalCheckInStatus.OnTheWay && ExpiresAtUtc <= utcNow;
}
