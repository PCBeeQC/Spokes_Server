using System;
using System.Linq;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Silos;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Shared authorization boundary helper for chat moderation visibility, target hierarchy,
/// and notification routing across Global Admins, delegated <see cref="AppPermissions.Chat.Moderator"/> users,
/// and Silo Managers.
/// </summary>
public static class ModerationAuthorizationHelper
{
    public static bool CanModerateAny(Employee? moderator, SiloRepository? silos = null) =>
        moderator is { IsActive: true, IsSuspended: false, IsBanned: false } &&
        (moderator.IsAdmin ||
         moderator.HasPermission(AppPermissions.Chat.Moderator) ||
         moderator.HasEffectivePermission(AppPermissions.Silos.ManageAll, allowSuspended: false) ||
         (silos != null && silos.IsAnySiloManager(moderator.Id)));

    /// <summary>
    /// Returns true if the user can receive moderation, join-request, or silo-creation-request alerts
    /// and should see the unified Moderation Alerts toggle in User Settings.
    /// </summary>
    public static bool CanReceiveModerationAlerts(Employee? employee, SiloRepository? silos = null) =>
        employee is { IsActive: true, IsSuspended: false, IsBanned: false } &&
        (CanModerateAny(employee, silos) ||
         SiloAuthorizationHelper.CanManageAllSilos(employee));

    public static ChatChannel? ResolveReportChannel(
        ReportedMessage? report,
        ChatChannelRepository? channels,
        ChatMessageRepository? messages)
    {
        if (report == null || channels == null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(report.ChannelId))
        {
            var directChannel = channels.GetById(report.ChannelId);
            if (directChannel != null)
            {
                return directChannel;
            }
        }

        if (!string.IsNullOrWhiteSpace(report.MessageId) && messages != null)
        {
            var message = messages.GetById(report.MessageId);
            if (!string.IsNullOrWhiteSpace(message?.ChannelId))
            {
                return channels.GetById(message.ChannelId);
            }
        }

        return null;
    }

    public static bool CanViewReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        IChatAuthorizationService? chatAuth,
        SiloRepository? silos = null,
        EmployeeRepository? employees = null,
        bool includeOrphanedUnmanagedSilosForAdmin = true) =>
        CanViewReport(
            moderator,
            report,
            channel,
            chatAuth != null ? chatAuth.CanUserAccessChannel : null,
            silos,
            employees,
            includeOrphanedUnmanagedSilosForAdmin);

    public static bool CanViewReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        IChatChannelAccessService? channelAccess,
        SiloRepository? silos = null,
        EmployeeRepository? employees = null,
        bool includeOrphanedUnmanagedSilosForAdmin = true) =>
        CanViewReport(
            moderator,
            report,
            channel,
            channelAccess != null ? channelAccess.CanUserAccessChannel : null,
            silos,
            employees,
            includeOrphanedUnmanagedSilosForAdmin);

    public static bool CanViewReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        Func<ChatChannel, Employee, bool>? canAccessChannel,
        SiloRepository? silos = null,
        EmployeeRepository? employees = null,
        bool includeOrphanedUnmanagedSilosForAdmin = true)
    {
        if (!CanModerateAny(moderator, silos) || report == null)
        {
            return false;
        }

        bool hasActiveSilos = silos != null && silos.HasAnySilos();

        if (moderator!.IsAdmin)
        {
            if (!hasActiveSilos || channel == null ||
                (channel.ChannelType != ChatChannelType.General && channel.ChannelType != ChatChannelType.Team))
            {
                return true;
            }

            var channelSiloId = SiloConstants.NormalizeSiloId(channel.SiloId);
            if (silos!.IsUserInSilo(channelSiloId, moderator.Id))
            {
                return true;
            }

            // Fallback: Admins can see reports in unjoined silos that have no active Silo Manager
            return includeOrphanedUnmanagedSilosForAdmin && !HasActiveSiloManager(silos, employees, channelSiloId);
        }

        if (!moderator.HasPermission(AppPermissions.Chat.Use))
        {
            return false;
        }

        if (channel == null ||
            string.Equals(channel.ChannelType, ChatChannelType.Direct, StringComparison.Ordinal) ||
            string.Equals(channel.ChannelType, ChatChannelType.Group, StringComparison.Ordinal))
        {
            return false;
        }

        // Silo Manager (or Silos.ManageAll in a joined silo) can always view reports from non-DM/non-Group channels inside their managed silo
        if (hasActiveSilos &&
            (channel.ChannelType == ChatChannelType.General || channel.ChannelType == ChatChannelType.Team))
        {
            var channelSiloId = SiloConstants.NormalizeSiloId(channel.SiloId);
            if (SiloAuthorizationHelper.CanManageSilo(moderator, channelSiloId, silos))
            {
                return true;
            }
        }

        if (!moderator.HasPermission(AppPermissions.Chat.Moderator))
        {
            return false;
        }

        return canAccessChannel != null && canAccessChannel(channel, moderator);
    }

    public static bool IsReportInOrphanedUnmanagedSilo(
        ReportedMessage? report,
        ChatChannel? channel,
        Employee? adminViewer,
        SiloRepository? silos,
        EmployeeRepository? employees)
    {
        if (report == null || channel == null || adminViewer is not { IsAdmin: true } || silos == null || !silos.HasAnySilos())
        {
            return false;
        }

        if (channel.ChannelType != ChatChannelType.General && channel.ChannelType != ChatChannelType.Team)
        {
            return false;
        }

        var siloId = SiloConstants.NormalizeSiloId(channel.SiloId);
        return !silos.IsUserInSilo(siloId, adminViewer.Id) && !HasActiveSiloManager(silos, employees, siloId);
    }

    private static bool HasActiveSiloManager(SiloRepository silos, EmployeeRepository? employees, string siloId)
    {
        var silo = silos.GetById(siloId);
        if (silo == null || silo.ManagerIds.Count == 0) return false;
        if (employees == null) return silo.ManagerIds.Count > 0;
        return silo.ManagerIds.Any(id =>
        {
            var emp = employees.GetById(id);
            return emp is { IsActive: true, IsSuspended: false, IsBanned: false };
        });
    }

    public static bool IsSiloManagerForChannel(
        Employee? employee,
        ChatChannel? channel,
        SiloRepository? silos)
    {
        if (employee == null || channel == null || silos == null || !silos.HasAnySilos())
        {
            return false;
        }

        if (channel.ChannelType != ChatChannelType.General && channel.ChannelType != ChatChannelType.Team)
        {
            return false;
        }

        var channelSiloId = SiloConstants.NormalizeSiloId(channel.SiloId);
        return silos.IsUserManagerOfSilo(channelSiloId, employee.Id, isEffectiveAdmin: false);
    }

    public static string ResolveModerationActorRole(
        Employee? moderator,
        ChatChannel? channel,
        SiloRepository? silos)
    {
        if (moderator != null &&
            channel != null &&
            silos != null &&
            silos.HasAnySilos() &&
            (channel.ChannelType == ChatChannelType.General || channel.ChannelType == ChatChannelType.Team))
        {
            var channelSiloId = SiloConstants.NormalizeSiloId(channel.SiloId);
            if (silos.IsUserManagerOfSilo(channelSiloId, moderator.Id, isEffectiveAdmin: false))
            {
                return ModerationActorRole.SiloManager;
            }
        }

        return ModerationActorRole.Moderator;
    }

    public static bool CanActOnReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        Employee? reportedUser,
        IChatAuthorizationService? chatAuth,
        SiloRepository? silos = null,
        EmployeeRepository? employees = null)
    {
        if (!CanViewReport(moderator, report, channel, chatAuth, silos, employees))
        {
            return false;
        }

        return CanModerateMessageAuthor(moderator!, report!.ReportedUserId, reportedUser, channel, silos);
    }

    /// <summary>
    /// Verifies that a moderator or silo manager may act on a message/report authored by <paramref name="authorUserId"/>,
    /// allowing guest and integration identities while enforcing global or silo-scoped target hierarchy for members.
    /// </summary>
    public static bool CanModerateMessageAuthor(
        Employee? moderator,
        string? authorUserId,
        EmployeeRepository employees,
        ChatChannel? channel = null,
        SiloRepository? silos = null)
    {
        if (moderator is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        if (moderator.IsAdmin)
        {
            return true;
        }

        if (Spokes_Server.Core.Services.Communication.Voice.LiveKitService.IsGuestParticipantIdentity(authorUserId) ||
            Spokes_Server.Core.Models.Communication.Integrations.IntegrationIdentityHelper.IsIntegrationIdentity(authorUserId))
        {
            return true;
        }

        var target = string.IsNullOrWhiteSpace(authorUserId) ? null : employees.GetById(authorUserId);
        return target != null && CanModerateMessageAuthor(moderator, authorUserId, target, channel, silos);
    }

    public static bool CanModerateMessageAuthor(
        Employee moderator,
        string? authorUserId,
        Employee? author,
        ChatChannel? channel = null,
        SiloRepository? silos = null)
    {
        if (moderator.IsAdmin)
        {
            return true;
        }

        if (string.Equals(moderator.Id, authorUserId, StringComparison.Ordinal))
        {
            return false;
        }

        if (Spokes_Server.Core.Services.Communication.Voice.LiveKitService.IsGuestParticipantIdentity(authorUserId) ||
            Spokes_Server.Core.Models.Communication.Integrations.IntegrationIdentityHelper.IsIntegrationIdentity(authorUserId))
        {
            return true;
        }

        if (author == null || author.IsSystem)
        {
            return false;
        }

        if (moderator.HasPermission(AppPermissions.Chat.Moderator) &&
            UserService.CanModerateUserTarget(moderator, author, silos))
        {
            return true;
        }

        // Silo Manager (or Silos.ManageAll in a joined silo) acting within their own silo's General/Team channel may moderate
        // regular silo members, while remaining blocked from moderating admins or peer managers of that silo.
        bool canManageChannelSilo = channel != null &&
                                    silos != null &&
                                    silos.HasAnySilos() &&
                                    (channel.ChannelType == ChatChannelType.General || channel.ChannelType == ChatChannelType.Team) &&
                                    SiloAuthorizationHelper.CanManageSilo(moderator, SiloConstants.NormalizeSiloId(channel.SiloId), silos);
        if (canManageChannelSilo)
        {
            return !author.IsEffectiveAdmin &&
                   !author.HasAssignedPermission(AppPermissions.Admin.ManageSettings) &&
                   !author.HasAssignedPermission(AppPermissions.Silos.ManageAll) &&
                   !IsSiloManagerForChannel(author, channel, silos);
        }

        return false;
    }
}
