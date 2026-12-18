using System;
using System.Net;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Security;

namespace Spokes_Server.Core.Services.Communication.Integrations;

public enum OutgoingTargetClassification
{
    Invalid,
    PublicHttps,
    PublicHttp,
    LocalNetwork,
    Loopback,
    BlockedMetadata
}

public sealed record OutgoingTargetAssessment(
    OutgoingTargetClassification Classification,
    bool IsAllowedByCurrentPolicy,
    string Host,
    string GuidanceMessage);

/// <summary>
/// Classifies Outgoing Webhook URLs to provide clear, guided homelab/LAN setup feedback in the UI
/// and enforce <see cref="SafeExternalHttpPolicy"/> consistently across validation and dispatch.
/// </summary>
public static class IntegrationNetworkTargetValidator
{
    public static OutgoingTargetAssessment Assess(string? rawUrl, IntegrationsConfig? config)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(uri.DnsSafeHost) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return new OutgoingTargetAssessment(
                OutgoingTargetClassification.Invalid,
                false,
                string.Empty,
                "Enter a valid http:// or https:// URL without embedded credentials.");
        }

        var host = uri.DnsSafeHost.Trim().TrimEnd('.');
        var normalized = host.ToLowerInvariant();
        var policy = SafeExternalHttpPolicy.FromIntegrationsConfig(config);

        // 1. Permanently blocked cloud metadata / link-local
        if (normalized is "metadata.google.internal" or "metadata" or "metadata.azure.com")
        {
            return new OutgoingTargetAssessment(
                OutgoingTargetClassification.BlockedMetadata,
                false,
                host,
                "Cloud metadata endpoints are always blocked for security.");
        }

        if (IPAddress.TryParse(normalized, out var ip))
        {
            if (SafeExternalHttpPolicy.IsPermanentlyBlockedIp(ip))
            {
                return new OutgoingTargetAssessment(
                    OutgoingTargetClassification.BlockedMetadata,
                    false,
                    host,
                    "Link-local, multicast, and cloud metadata IP addresses are always blocked.");
            }

            if (IPAddress.IsLoopback(ip))
            {
                var allowed = policy.IsIpAddressAllowed(ip, host);
                return new OutgoingTargetAssessment(
                    OutgoingTargetClassification.Loopback,
                    allowed,
                    host,
                    allowed
                        ? $"Loopback target ({host}) is explicitly allowed by your trusted local host list."
                        : $"Loopback target ({host}) is blocked by default. Enable 'Allow Local Network & Docker Targets' and add '{host}' to the allowed hosts list.");
            }

            if (SafeExternalHttpPolicy.IsPrivateLanOrDockerIp(ip))
            {
                var allowed = policy.IsIpAddressAllowed(ip, host);
                return new OutgoingTargetAssessment(
                    OutgoingTargetClassification.LocalNetwork,
                    allowed,
                    host,
                    allowed
                        ? $"Local network target ({host}) is permitted by your homelab policy."
                        : $"Local network target ({host}) detected. Enable 'Allow Local Network & Docker Targets' in Chat Settings (and include '{host}' if using an allowlist).");
            }
        }

        // 2. Loopback hostnames
        if (normalized is "localhost" or "ip6-localhost" or "ip6-loopback" ||
            normalized.EndsWith(".localhost", StringComparison.Ordinal))
        {
            var allowed = policy.IsHostnameAllowed(host);
            return new OutgoingTargetAssessment(
                OutgoingTargetClassification.Loopback,
                allowed,
                host,
                allowed
                    ? $"Loopback host ({host}) is explicitly trusted."
                    : $"Loopback host ({host}) requires 'Allow Local Network & Docker Targets' plus adding '{host}' to the allowed hosts list.");
        }

        // 3. Local / Docker hostnames (single-label names like "n8n", ".local", ".internal", ".home.arpa", "host.docker.internal")
        bool looksLocalHostname = !normalized.Contains('.') ||
                                  normalized == "host.docker.internal" ||
                                  normalized.EndsWith(".local", StringComparison.Ordinal) ||
                                  normalized.EndsWith(".internal", StringComparison.Ordinal) ||
                                  normalized.EndsWith(".home.arpa", StringComparison.Ordinal);

        if (looksLocalHostname)
        {
            var allowed = config?.AllowLocalNetworkOutgoingTargets == true &&
                          policy.IsHostnameAllowed(host);
            return new OutgoingTargetAssessment(
                OutgoingTargetClassification.LocalNetwork,
                allowed,
                host,
                allowed
                    ? $"Local / Docker service target ({host}) is permitted by your homelab policy."
                    : $"Local / Docker service target ({host}) detected. Enable 'Allow Local Network & Docker Targets' in Chat Settings to deliver events to LAN/Docker services.");
        }

        // 4. Public HTTPS vs Public HTTP
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new OutgoingTargetAssessment(
                OutgoingTargetClassification.PublicHttps,
                true,
                host,
                "Public HTTPS endpoint — ready for encrypted delivery.");
        }

        return new OutgoingTargetAssessment(
            OutgoingTargetClassification.PublicHttp,
            true,
            host,
            "Public HTTP endpoint (unencrypted). Consider using HTTPS for external servers.");
    }
}
