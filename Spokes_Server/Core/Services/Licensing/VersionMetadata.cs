using System.Reflection;

namespace Spokes_Server.Core.Services.Licensing;

/// <summary>
/// Parses the application version string from the assembly's InformationalVersion attribute
/// and exposes structured metadata for use across the application.
/// </summary>
public class VersionMetadata
{
    /// <summary>
    /// The full raw version string from the assembly (e.g., "server-v2026.9.16-security").
    /// </summary>
    public string RawVersion { get; }

    /// <summary>
    /// The clean numeric version for comparison (e.g., "2026.9.16").
    /// Strips prefix (server-v, test-v, beta-v) and suffix (-security, +metadata).
    /// </summary>
    public string CleanVersion { get; }

    /// <summary>
    /// The release channel: "server", "beta", "test", or "unknown" (dev builds).
    /// </summary>
    public string Channel { get; internal set; }

    /// <summary>
    /// True if this build is tagged as a security patch release.
    /// Detected by the presence of "-security" suffix in the version string.
    /// </summary>
    public bool IsSecurityPatch { get; }

    public VersionMetadata()
        : this(
            Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "dev")
    {
    }

    // Internal constructor for unit testing with explicit version string
    internal VersionMetadata(string rawVersion)
    {
        RawVersion = rawVersion;
        IsSecurityPatch = RawVersion.Contains("-security", StringComparison.OrdinalIgnoreCase);
        Channel = ParseChannel(RawVersion);
        CleanVersion = GetCleanVersion(RawVersion);
    }

    internal static string ParseChannel(string rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion)) return "unknown";

        int markerIdx = rawVersion.IndexOf("-v", StringComparison.Ordinal);
        if (markerIdx <= 0 || markerIdx + 2 >= rawVersion.Length || !char.IsDigit(rawVersion[markerIdx + 2]))
        {
            return "unknown";
        }

        string candidate = rawVersion[..markerIdx];
        if (!char.IsAsciiLetterLower(candidate[0]) || candidate[^1] == '-')
        {
            return "unknown";
        }

        foreach (char c in candidate)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
            {
                return "unknown";
            }
        }

        return candidate;
    }

    // Internal constructor for unit testing with explicit version string and channel
    internal VersionMetadata(string rawVersion, string channel) : this(rawVersion)
    {
        Channel = channel;
    }

    public static string GetCleanVersion(string version)
    {
        if (string.IsNullOrEmpty(version)) return "0.0.0";

        int firstDigitIndex = -1;
        for (int i = 0; i < version.Length; i++)
        {
            if (char.IsDigit(version[i]))
            {
                firstDigitIndex = i;
                break;
            }
        }

        string cleanVersion = firstDigitIndex >= 0 ? version[firstDigitIndex..] : version.TrimStart('v', 'V');

        int plusIndex = cleanVersion.IndexOf('+');
        if (plusIndex >= 0) cleanVersion = cleanVersion[..plusIndex];

        int minusIndex = cleanVersion.IndexOf('-');
        if (minusIndex >= 0) cleanVersion = cleanVersion[..minusIndex];

        return cleanVersion;
    }
}
