using System.Collections.Generic;

namespace Spokes_Server.Core.Configuration;

/// <summary>
/// Server-wide configuration for Bots, Incoming Webhooks (Discord/Slack/GitHub),
/// Matrix Client-Server Bot Profile, Native Bot API, and Outgoing Event Webhooks.
/// </summary>
public class IntegrationsConfig
{
    /// <summary>
    /// Master server kill switch (toggled in Admin Settings -> Chat Settings -> Bots & Integrations).
    /// Disabled by default until explicitly enabled by an administrator.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Enable Discord/Slack/GitHub-compatible Incoming Webhooks (/api/webhooks/{id}/{token}).
    /// </summary>
    public bool EnableIncomingWebhooks { get; set; } = true;

    /// <summary>
    /// Enable the scoped Matrix Client-Server v3 Bot Profile (/_matrix/client/v3/*, /_matrix/media/v3/*).
    /// </summary>
    public bool EnableMatrixBotApi { get; set; } = true;

    /// <summary>
    /// Enable the first-party Spokes Bot REST + SSE API (/spokesapi/v1/bots/*).
    /// </summary>
    public bool EnableNativeBotApi { get; set; } = true;

    /// <summary>
    /// Enable Outgoing Event Webhooks delivering signed channel events to external endpoints.
    /// </summary>
    public bool EnableOutgoingWebhooks { get; set; } = true;

    /// <summary>
    /// When true, Outgoing Webhooks may target RFC1918 private LAN and Docker network addresses
    /// (optionally narrowed by <see cref="AllowedLocalTargetHosts"/>). Cloud metadata (169.254.0.0/16)
    /// and link-local addresses remain permanently blocked.
    /// </summary>
    public bool AllowLocalNetworkOutgoingTargets { get; set; } = false;

    /// <summary>
    /// Optional hostnames, IPs, or CIDR blocks (e.g. "n8n", "homeassistant.local", "192.168.1.0/24")
    /// restricting which local/Docker hosts Outgoing Webhooks may reach when
    /// <see cref="AllowLocalNetworkOutgoingTargets"/> is enabled. Empty allows all non-metadata RFC1918/Docker IPs.
    /// </summary>
    public List<string> AllowedLocalTargetHosts { get; set; } = [];

    /// <summary>
    /// Default per-minute request limit per Incoming Webhook token.
    /// </summary>
    public int DefaultWebhookRateLimitPerMinute { get; set; } = 30;

    /// <summary>
    /// Default per-minute write/action request limit per Bot token.
    /// </summary>
    public int DefaultBotRateLimitPerMinute { get; set; } = 60;

    /// <summary>
    /// Maximum number of rich embed cards accepted per message.
    /// </summary>
    public int MaxEmbedsPerMessage { get; set; } = 10;
}
