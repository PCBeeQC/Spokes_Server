using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Spokes_Server.Core.Configuration;

namespace Spokes_Server.Core.Security;

/// <summary>
/// Outbound HTTP target policy controlling whether RFC1918/Docker private network targets
/// (and optionally explicit host/CIDR allowlist entries) are permitted by <see cref="SafeExternalHttpHandler"/>.
/// Cloud metadata (169.254.0.0/16, fd00:ec2::254), link-local (fe80::/10), unspecified, and multicast
/// ranges are unconditionally blocked regardless of policy.
/// </summary>
public sealed class SafeExternalHttpPolicy
{
    public static SafeExternalHttpPolicy StrictPublic { get; } = new(allowPrivateNetworkTargets: false, allowedLocalTargets: []);

    /// <summary>
    /// Permits public internet hosts and RFC1918/LAN/Docker/Tailscale private targets (e.g. NAS/MinIO/SFTP),
    /// while unconditionally blocking loopback (127.0.0.0/8, ::1, localhost) and cloud metadata/link-local ranges.
    /// </summary>
    public static SafeExternalHttpPolicy AllowPrivateLanNoLoopback { get; } = new(allowPrivateNetworkTargets: true, allowedLocalTargets: []);

    public bool AllowPrivateNetworkTargets { get; }
    public IReadOnlyList<string> AllowedLocalTargets { get; }

    public SafeExternalHttpPolicy(bool allowPrivateNetworkTargets, IReadOnlyList<string>? allowedLocalTargets = null)
    {
        AllowPrivateNetworkTargets = allowPrivateNetworkTargets;
        AllowedLocalTargets = allowedLocalTargets?
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
    }

    public static SafeExternalHttpPolicy FromIntegrationsConfig(IntegrationsConfig? config)
    {
        if (config == null || !config.AllowLocalNetworkOutgoingTargets)
        {
            return StrictPublic;
        }

        return new SafeExternalHttpPolicy(
            allowPrivateNetworkTargets: true,
            allowedLocalTargets: config.AllowedLocalTargetHosts);
    }

    public bool IsHostnameAllowed(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized)) return false;

        // Cloud metadata endpoints are ALWAYS permanently blocked
        if (normalized is "metadata.google.internal" or "metadata" or "metadata.azure.com" or "169.254.169.254")
        {
            return false;
        }

        if (!SafeExternalHttpHandler.IsBlockedHostname(normalized))
        {
            return true;
        }

        if (!AllowPrivateNetworkTargets)
        {
            return false;
        }

        // Loopback hostnames require an explicit allowlist entry
        if (normalized is "localhost" or "ip6-localhost" or "ip6-loopback" ||
            normalized.EndsWith(".localhost", StringComparison.Ordinal))
        {
            return MatchesExplicitAllowlistHost(normalized);
        }

        // Private LAN / Docker hostnames (.local, .internal, .home.arpa, host.docker.internal)
        if (AllowedLocalTargets.Count == 0)
        {
            return true;
        }

        return MatchesExplicitAllowlistHost(normalized);
    }

    public bool IsIpAddressAllowed(IPAddress ip, string? originalHost = null)
    {
        if (ip == null) return false;

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        // Unconditionally blocked ranges: cloud metadata, link-local, unspecified, broadcast, multicast
        if (IsPermanentlyBlockedIp(ip))
        {
            return false;
        }

        if (SafeExternalHttpHandler.IsPublicIpAddress(ip))
        {
            return true;
        }

        if (!AllowPrivateNetworkTargets)
        {
            return false;
        }

        // Loopback (127.0.0.0/8, ::1) is ONLY permitted when explicitly allowlisted as a loopback IP/CIDR or localhost host
        if (IPAddress.IsLoopback(ip))
        {
            return MatchesExplicitLoopbackAllowlist(ip, originalHost);
        }

        // Private LAN / Docker / ULA / CGNAT ranges
        if (!IsPrivateLanOrDockerIp(ip))
        {
            return false;
        }

        // If no explicit allowlist is configured, any RFC1918/Docker private IP is permitted when toggle is ON
        if (AllowedLocalTargets.Count == 0)
        {
            return true;
        }

        return MatchesExplicitAllowlist(ip, originalHost);
    }

    public static bool IsPermanentlyBlockedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.Broadcast) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true; // 0.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 Link-local / Cloud Metadata
            if (b[0] >= 224) return true; // Multicast & Reserved
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo) return true;
            var b = ip.GetAddressBytes();
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true; // fe80::/10
            // AWS IMDSv2 IPv6 endpoint fd00:ec2::254
            if (b[0] == 0xFD && b[1] == 0x00 && b[2] == 0x0E && b[3] == 0xC2 &&
                b[14] == 0x02 && b[15] == 0x54)
            {
                return true;
            }
            // IPv6 NAT64 / SIIT / IPv4-translated / IPv4-compatible / 6to4 transition prefixes
            if (IsBlockedIpv6TransitionPrefix(b))
            {
                return true;
            }
            return false;
        }

        return true;
    }

    internal static bool IsBlockedIpv6TransitionPrefix(byte[] b)
    {
        if (b == null || b.Length != 16) return true;

        // 64:ff9b::/96 (RFC 6052 Well-Known NAT64 prefix)
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B &&
            b[4] == 0x00 && b[5] == 0x00 && b[6] == 0x00 && b[7] == 0x00 &&
            b[8] == 0x00 && b[9] == 0x00 && b[10] == 0x00 && b[11] == 0x00)
        {
            return true;
        }

        // 64:ff9b:1::/48 (RFC 8215 Local-Use NAT64 prefix)
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B &&
            b[4] == 0x00 && b[5] == 0x01)
        {
            return true;
        }

        // ::ffff:0:0:0/96 (RFC 2765 SIIT IPv4-translated prefix)
        if (b[0] == 0x00 && b[1] == 0x00 && b[2] == 0x00 && b[3] == 0x00 &&
            b[4] == 0x00 && b[5] == 0x00 && b[6] == 0x00 && b[7] == 0x00 &&
            b[8] == 0xFF && b[9] == 0xFF && b[10] == 0x00 && b[11] == 0x00)
        {
            return true;
        }

        // ::/96 (Deprecated IPv4-compatible IPv6 addresses, excluding ::1 which is checked separately as loopback)
        if (b[0] == 0x00 && b[1] == 0x00 && b[2] == 0x00 && b[3] == 0x00 &&
            b[4] == 0x00 && b[5] == 0x00 && b[6] == 0x00 && b[7] == 0x00 &&
            b[8] == 0x00 && b[9] == 0x00 && b[10] == 0x00 && b[11] == 0x00)
        {
            bool isLoopback = b[12] == 0x00 && b[13] == 0x00 && b[14] == 0x00 && b[15] == 0x01;
            if (!isLoopback)
            {
                return true;
            }
        }

        // 2002::/16 (RFC 3056 6to4 IPv4-embedding prefix)
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return true;
        }

        return false;
    }

    public static bool IsPrivateLanOrDockerIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] switch
            {
                10 => true,                                  // 10.0.0.0/8
                172 when b[1] >= 16 && b[1] <= 31 => true,   // 172.16.0.0/12 (Docker bridge default)
                192 when b[1] == 168 => true,                // 192.168.0.0/16
                100 when (b[1] & 0xC0) == 64 => true,        // 100.64.0.0/10 (Tailscale / CGNAT)
                _ => false
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            // fc00::/7 Unique Local Address (ULA)
            return (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    private bool MatchesExplicitLoopbackAllowlist(IPAddress ip, string? originalHost)
    {
        if (AllowedLocalTargets.Count == 0) return false;

        var normalizedHost = originalHost?.Trim().TrimEnd('.').ToLowerInvariant();
        bool isLoopbackHost = !string.IsNullOrEmpty(normalizedHost) &&
                              (normalizedHost is "localhost" or "ip6-localhost" or "ip6-loopback" ||
                               normalizedHost.EndsWith(".localhost", StringComparison.Ordinal));

        foreach (var entry in AllowedLocalTargets)
        {
            if (TryMatchCidrOrIp(entry, ip))
            {
                return true;
            }

            if (isLoopbackHost && MatchHostPattern(entry, normalizedHost!))
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesExplicitAllowlist(IPAddress ip, string? originalHost)
    {
        if (AllowedLocalTargets.Count == 0) return false;

        var normalizedHost = originalHost?.Trim().TrimEnd('.').ToLowerInvariant();
        foreach (var entry in AllowedLocalTargets)
        {
            if (TryMatchCidrOrIp(entry, ip))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(normalizedHost) && MatchHostPattern(entry, normalizedHost))
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesExplicitAllowlistHost(string normalizedHost)
    {
        if (AllowedLocalTargets.Count == 0) return false;
        foreach (var entry in AllowedLocalTargets)
        {
            if (MatchHostPattern(entry, normalizedHost))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchHostPattern(string rawPattern, string normalizedHost)
    {
        var pattern = rawPattern.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(pattern) || pattern.Contains('/')) return false;

        if (pattern.StartsWith("*.", StringComparison.Ordinal) && pattern.Length > 2)
        {
            var suffix = pattern[1..]; // ".example.local"
            return normalizedHost.EndsWith(suffix, StringComparison.Ordinal) && normalizedHost.Length > suffix.Length;
        }

        return string.Equals(pattern, normalizedHost, StringComparison.Ordinal);
    }

    private static bool TryMatchCidrOrIp(string entry, IPAddress candidate)
    {
        var trimmed = entry.Trim();
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx < 0)
        {
            if (!IPAddress.TryParse(trimmed, out var singleIp)) return false;
            if (singleIp.IsIPv4MappedToIPv6) singleIp = singleIp.MapToIPv4();
            return singleIp.Equals(candidate);
        }

        var ipPart = trimmed[..slashIdx];
        var prefixPart = trimmed[(slashIdx + 1)..];
        if (!IPAddress.TryParse(ipPart, out var networkIp) || !int.TryParse(prefixPart, out var prefixLength))
        {
            return false;
        }

        if (networkIp.IsIPv4MappedToIPv6) networkIp = networkIp.MapToIPv4();
        if (networkIp.AddressFamily != candidate.AddressFamily) return false;

        var maxBits = networkIp.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > maxBits) return false;

        var netBytes = networkIp.GetAddressBytes();
        var candBytes = candidate.GetAddressBytes();

        int fullBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (netBytes[i] != candBytes[i]) return false;
        }

        if (remainingBits > 0)
        {
            byte mask = (byte)(0xFF << (8 - remainingBits));
            if ((netBytes[fullBytes] & mask) != (candBytes[fullBytes] & mask))
            {
                return false;
            }
        }

        return true;
    }
}
