using System;
using System.Linq;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Shared authorization boundary helper for chat moderation visibility, target hierarchy,
/// and notification routing across Global Admins and delegated <see cref="AppPermissions.Chat.Moderator"/> users.
/// </summary>
public static class ModerationAuthorizationHelper
{
    public static bool CanModerateAny(Employee? moderator) =>
        moderator is { IsActive: true, IsSuspended: false, IsBanned: false } &&
        (moderator.IsAdmin || moderator.HasPermission(AppPermissions.Chat.Moderator));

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
        IChatAuthorizationService? chatAuth) =>
        CanViewReport(
            moderator,
            report,
            channel,
            chatAuth != null ? chatAuth.CanUserAccessChannel : null);

    public static bool CanViewReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        IChatChannelAccessService? channelAccess) =>
        CanViewReport(
            moderator,
            report,
            channel,
            channelAccess != null ? channelAccess.CanUserAccessChannel : null);

    public static bool CanViewReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        Func<ChatChannel, Employee, bool>? canAccessChannel)
    {
        if (!CanModerateAny(moderator) || report == null)
        {
            return false;
        }

        if (moderator!.IsAdmin)
        {
            return true;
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

        return canAccessChannel != null && canAccessChannel(channel, moderator);
    }

    public static bool CanActOnReport(
        Employee? moderator,
        ReportedMessage? report,
        ChatChannel? channel,
        Employee? reportedUser,
        IChatAuthorizationService? chatAuth)
    {
        if (!CanViewReport(moderator, report, channel, chatAuth))
        {
            return false;
        }

        return CanModerateMessageAuthor(moderator!, report!.ReportedUserId, reportedUser);
    }

    /// <summary>
    /// Verifies that a moderator may act on a message/report authored by <paramref name="authorUserId"/>,
    /// allowing guest identities while enforcing <see cref="UserService.CanModerateUserTarget"/> for members.
    /// </summary>
    public static bool CanModerateMessageAuthor(
        Employee? moderator,
        string? authorUserId,
        Spokes_Server.Core.Data.Repositories.HR.EmployeeRepository employees)
    {
        if (moderator is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        if (moderator.IsAdmin)
        {
            return true;
        }

        if (Spokes_Server.Core.Services.Communication.Voice.LiveKitService.IsGuestParticipantIdentity(authorUserId))
        {
            return true;
        }

        var target = string.IsNullOrWhiteSpace(authorUserId) ? null : employees.GetById(authorUserId);
        return target != null && CanModerateMessageAuthor(moderator, authorUserId, target);
    }

    public static bool CanModerateMessageAuthor(Employee moderator, string? authorUserId, Employee? author)
    {
        if (moderator.IsAdmin)
        {
            return true;
        }

        if (string.Equals(moderator.Id, authorUserId, StringComparison.Ordinal))
        {
            return false;
        }

        if (Spokes_Server.Core.Services.Communication.Voice.LiveKitService.IsGuestParticipantIdentity(authorUserId))
        {
            return true;
        }

        return author != null && UserService.CanModerateUserTarget(moderator, author);
    }
}
