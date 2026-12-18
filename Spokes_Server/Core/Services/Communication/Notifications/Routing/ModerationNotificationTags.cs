using System;

namespace Spokes_Server.Core.Services.Communication.Notifications.Routing;

/// <summary>
/// Canonical tag and threadId helpers for moderation inbox push notifications
/// (reported messages, server/silo join requests, and silo creation requests).
/// All prefixes start with <c>mod-</c> so legacy clients route wake digests safely to <c>/admin/moderation</c>.
/// </summary>
public static class ModerationNotificationTags
{
    public const string ReportPrefix = "mod-";
    public const string JoinRequestPrefix = "mod-join-";
    public const string LegacyJoinRequestPrefix = "silo-req-";
    public const string SiloCreationRequestPrefix = "mod-silo-";

    public static string ForReport(string reportId) => $"{ReportPrefix}{reportId}";

    public static string ForJoinRequest(string requestId) => $"{JoinRequestPrefix}{requestId}";

    public static string ForSiloCreationRequest(string requestId) => $"{SiloCreationRequestPrefix}{requestId}";

    public static bool TryExtractJoinRequestId(string? value, out string requestId)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (value.StartsWith(JoinRequestPrefix, StringComparison.OrdinalIgnoreCase) &&
                value.Length > JoinRequestPrefix.Length)
            {
                requestId = value[JoinRequestPrefix.Length..];
                return true;
            }

            if (value.StartsWith(LegacyJoinRequestPrefix, StringComparison.OrdinalIgnoreCase) &&
                value.Length > LegacyJoinRequestPrefix.Length)
            {
                requestId = value[LegacyJoinRequestPrefix.Length..];
                return true;
            }
        }

        requestId = string.Empty;
        return false;
    }

    public static bool TryExtractSiloCreationRequestId(string? value, out string requestId)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            value.StartsWith(SiloCreationRequestPrefix, StringComparison.OrdinalIgnoreCase) &&
            value.Length > SiloCreationRequestPrefix.Length)
        {
            requestId = value[SiloCreationRequestPrefix.Length..];
            return true;
        }

        requestId = string.Empty;
        return false;
    }

    public static bool TryExtractReportId(string? value, out string reportId)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            value.StartsWith(ReportPrefix, StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith(JoinRequestPrefix, StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith(SiloCreationRequestPrefix, StringComparison.OrdinalIgnoreCase) &&
            value.Length > ReportPrefix.Length)
        {
            reportId = value[ReportPrefix.Length..];
            return true;
        }

        reportId = string.Empty;
        return false;
    }
}
