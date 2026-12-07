using System;
using System.Collections.Generic;

namespace Spokes_Server.Components.UI;

/// <summary>
/// Shared UI formatting and device-label resolution helpers for voice/video call and guest meeting components.
/// </summary>
public static class VoiceUiHelper
{
    public static string GetInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "?";
        }

        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            ? $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}"
            : char.ToUpperInvariant(parts[0][0]).ToString();
    }

    public static string ResolveDeviceLabel<T>(
        IReadOnlyList<T> devices,
        Func<T, string> getId,
        Func<T, string> getLabel,
        string? deviceId,
        string fallback = "System Default",
        bool fallbackToFirstDevice = false)
    {
        if (devices.Count > 0)
        {
            if (!string.IsNullOrEmpty(deviceId))
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    if (string.Equals(getId(devices[i]), deviceId, StringComparison.Ordinal))
                    {
                        var label = getLabel(devices[i]);
                        if (!string.IsNullOrWhiteSpace(label))
                        {
                            return label;
                        }
                    }
                }
            }

            if (fallbackToFirstDevice)
            {
                if (string.IsNullOrWhiteSpace(deviceId) || string.Equals(deviceId, "default", StringComparison.Ordinal))
                {
                    for (int i = 0; i < devices.Count; i++)
                    {
                        if (string.Equals(getId(devices[i]), "default", StringComparison.Ordinal))
                        {
                            var label = getLabel(devices[i]);
                            if (!string.IsNullOrWhiteSpace(label))
                            {
                                return label;
                            }
                        }
                    }
                }

                var firstLabel = getLabel(devices[0]);
                if (!string.IsNullOrWhiteSpace(firstLabel))
                {
                    return firstLabel;
                }
            }
        }

        return fallback;
    }
}
