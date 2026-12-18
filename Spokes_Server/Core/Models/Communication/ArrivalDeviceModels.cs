namespace Spokes_Server.Core.Models.Communication;

using System.Collections.Generic;

/// <summary>
/// Sanitized Blazor Server JS interop DTOs for the on-device Home Safe native plugin (<c>SpokesBridge.arrival</c>).
/// GPS coordinates, Wi-Fi SSIDs, and router BSSIDs remain strictly inside on-device native/JS memory
/// and are never transmitted over Blazor Server SignalR or persisted to the server database.
/// </summary>
public sealed class ArrivalNativeCapabilities
{
    public bool IsNativeSupported { get; set; }
    public string Platform { get; set; } = "web";
    public bool HasLocationPermission { get; set; }
    public bool HasAlwaysLocationPermission { get; set; }
    public bool HasWifiSupport { get; set; }
}

public sealed class SavedArrivalPlaceDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "Home";
    public bool HasWifi { get; set; }
    public bool HasGeofence { get; set; }
    public int RadiusMeters { get; set; } = 150;
    public bool IsDefault { get; set; }
}

public sealed class CapturedArrivalPlaceDto
{
    public bool HasWifi { get; set; }
    public bool HasGeofence { get; set; }
    public string? Error { get; set; }
}

public sealed class ArrivalPermissionResultDto
{
    public bool Granted { get; set; }
    public bool AlwaysGranted { get; set; }
}

public sealed class CheckAtPlaceResultDto
{
    public bool IsAtPlace { get; set; }
    public bool MatchedWifi { get; set; }
    public bool MatchedGeofence { get; set; }
}

public sealed class ArmCheckInResultDto
{
    public bool Armed { get; set; }
    public bool WaitingForExit { get; set; }
    public string? Error { get; set; }
}
