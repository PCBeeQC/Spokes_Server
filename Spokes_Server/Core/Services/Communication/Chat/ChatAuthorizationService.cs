using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Authoritative domain service for evaluating chat channel access, announcement posting permissions,
/// message modifications, and message deletions.
/// Centralizes all channel security logic to prevent logic fragmentation across ChatService and UI components.
/// </summary>
public class ChatAuthorizationService : IChatAuthorizationService, IChatChannelAccessService
{
    private readonly ChatChannelRepository _channels;
    private readonly TeamRepository _teams;
    private readonly EmployeeRepository _employees;
    private readonly IUserPrivacyService? _privacyService;
    private readonly IChatProjectAccessProvider? _projectAccess;

    public ChatAuthorizationService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        IUserPrivacyService? privacyService = null,
        IChatProjectAccessProvider? projectAccess = null)
    {
        ArgumentNullException.ThrowIfNull(communicationContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        _channels = communicationContext.ChatChannels ?? throw new ArgumentNullException(nameof(communicationContext));
        _teams = hrContext.Teams!;
        _employees = hrContext.Employees ?? throw new ArgumentNullException(nameof(hrContext));
        _privacyService = privacyService;
        _projectAccess = projectAccess;
    }

    public List<string> GetUserTeamIds(Employee? employee) =>
        [.. TeamRepository.GetUserTeamIds(_teams, employee?.Id, employee)];

    public List<string> GetUserProjectIds(Employee? employee)
    {
        if (employee == null || _projectAccess == null) return [];
        return _projectAccess.GetUserProjectIds(employee);
    }

    public bool CanUserAccessChannel(ChatChannel? channel, Employee? employee)
    {
        if (channel == null || employee == null || !employee.IsActive || employee.IsBanned)
        {
            return false;
        }

        if (!employee.HasEffectivePermission(AppPermissions.Chat.Use, allowSuspended: true))
        {
            return false;
        }

        if (channel.IsArchived && !employee.HasEffectivePermission(AppPermissions.Chat.ViewArchive, allowSuspended: true))
        {
            return false;
        }

        // Direct messages and private groups strictly require participation - no admin eavesdropping
        if (channel.ChannelType == ChatChannelType.Direct || channel.ChannelType == ChatChannelType.Group)
        {
            return (channel.ParticipantIds != null && channel.ParticipantIds.Contains(employee.Id)) ||
                   channel.CreatedById == employee.Id;
        }

        // Public channels are governed by server-wide privacy policy (PublicChannelPolicy)
        if (channel.IsPublicChannel)
        {
            if (_privacyService != null && !_privacyService.CanAccessPublicChannel(channel, employee))
            {
                return false;
            }
        }

        if (employee.IsAdmin) return true;

        var userTeamIds = GetUserTeamIds(employee);

        switch (channel.ChannelType)
        {
            case ChatChannelType.General:
                if (channel.IsPublicChannel) return true;
                if (channel.ParticipantIds != null && channel.ParticipantIds.Contains(employee.Id)) return true;
                if (channel.AllowedTeamIds != null && channel.AllowedTeamIds.Any(t => userTeamIds.Contains(t))) return true;
                return false;

            case ChatChannelType.Team:
                if (!string.IsNullOrEmpty(channel.LinkedEntityId) && userTeamIds.Contains(channel.LinkedEntityId))
                {
                    return true;
                }
                if (channel.AllowedTeamIds != null && channel.AllowedTeamIds.Any(t => userTeamIds.Contains(t)))
                {
                    return true;
                }
                return false;

            case ChatChannelType.Project:
                if (string.IsNullOrEmpty(channel.LinkedEntityId) || _projectAccess == null) return false;
                return _projectAccess.CanUserAccessProject(employee, channel.LinkedEntityId, userTeamIds);

            default:
                return false;
        }
    }

    public bool CanUserAccessChannel(string channelId, string userId)
    {
        if (string.IsNullOrEmpty(channelId) || string.IsNullOrEmpty(userId)) return false;

        var channel = _channels.GetById(channelId);
        if (channel == null) return false;

        var employee = _employees.GetById(userId);
        if (employee == null) return false;

        return CanUserAccessChannel(channel, employee);
    }

    public bool CanUserPostToChannel(ChatChannel? channel, Employee? employee)
    {
        if (channel == null || channel.IsArchived || employee is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        if (!employee.HasPermission(AppPermissions.Chat.Use))
        {
            return false;
        }

        bool treatedAsAnnouncement = channel.IsAnnouncementOnly ||
            (channel.IsPublicChannel && _privacyService?.GetPrivacyConfig().PublicChannels == PublicChannelPolicy.AnnouncementOnly);

        if (!channel.SupportsAnnouncements || !treatedAsAnnouncement)
        {
            return true;
        }

        if (employee.IsAdmin) return true;

        if (channel.AllowedPostUserIds != null && channel.AllowedPostUserIds.Contains(employee.Id))
        {
            return true;
        }

        var userTeamIds = GetUserTeamIds(employee);
        if (channel.AllowedPostTeamIds != null && channel.AllowedPostTeamIds.Any(t => userTeamIds.Contains(t)))
        {
            return true;
        }

        if (channel.ChannelType == ChatChannelType.Group && channel.CreatedById == employee.Id)
        {
            return true;
        }

        return false;
    }

    public bool CanUserModifyMessage(ChatMessage? message, ChatChannel? channel, Employee? employee)
    {
        if (message == null || channel == null || employee is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        // Only the original author can edit message content
        if (message.SenderId != employee.Id)
        {
            return false;
        }

        // Caller must hold active access to the channel
        if (!CanUserAccessChannel(channel, employee))
        {
            return false;
        }

        // Caller must have post access (not blocked by announcement-only rules)
        if (!CanUserPostToChannel(channel, employee))
        {
            return false;
        }

        return true;
    }

    public bool CanUserDeleteMessage(ChatMessage? message, ChatChannel? channel, Employee? employee)
    {
        if (message == null || channel == null || channel.IsArchived || employee is not { IsActiveUnsuspended: true })
        {
            return false;
        }

        if (!employee.HasPermission(AppPermissions.Chat.Use))
        {
            return false;
        }

        // Caller must currently have access to the channel
        if (!CanUserAccessChannel(channel, employee))
        {
            return false;
        }

        // Author can delete their own message
        if (message.SenderId == employee.Id)
        {
            return true;
        }

        // Direct messages and private group DMs cannot be deleted by non-authors via standard chat deletion
        if (channel.ChannelType == ChatChannelType.Direct || channel.ChannelType == ChatChannelType.Group)
        {
            return false;
        }

        if (!employee.IsAdmin && !employee.HasPermission(AppPermissions.Chat.Moderator))
        {
            return false;
        }

        return ModerationAuthorizationHelper.CanModerateMessageAuthor(employee, message.SenderId, _employees);
    }

    public List<ChatChannel> GetChannelsForUser(string userId)
    {
        if (string.IsNullOrEmpty(userId)) return [];
        var employee = _employees.GetById(userId);
        if (employee == null || !employee.IsActive || employee.IsBanned) return [];

        if (!employee.HasEffectivePermission(AppPermissions.Chat.Use, allowSuspended: true))
        {
            return [];
        }

        var userProjectIds = GetUserProjectIds(employee);
        var userTeamIds = GetUserTeamIds(employee);

        var channels = _channels.GetChannelsForUser(userId, userProjectIds, userTeamIds, employee.IsAdmin);

        if (!employee.HasEffectivePermission(AppPermissions.Chat.ViewArchive, allowSuspended: true))
        {
            channels = channels.Where(c => !c.IsArchived).ToList();
        }

        if (_privacyService != null)
        {
            channels = channels.Where(c => _privacyService.CanAccessPublicChannel(c, employee)).ToList();
        }

        return channels;
    }

    public List<string> GetUsersForChannel(string channelId)
    {
        if (string.IsNullOrEmpty(channelId)) return [];
        var channel = _channels.GetById(channelId);
        if (channel == null) return [];

        var validUserIds = new List<string>();
        var allActiveEmployees = _employees.GetAll().Where(e => e.IsActive && !e.IsBanned).ToList();

        foreach (var emp in allActiveEmployees)
        {
            if (CanUserAccessChannel(channel, emp))
            {
                validUserIds.Add(emp.Id);
            }
        }

        return validUserIds;
    }

    public bool CanUserManageChannel(ChatChannel? channel, Employee? employee, bool isSessionUnlocked = true) =>
        CanUserControlChannel(channel, employee, isSessionUnlocked, allowEditAllPublic: true);

    public bool CanUserDeleteChannel(ChatChannel? channel, Employee? employee, bool isSessionUnlocked = true) =>
        CanUserControlChannel(channel, employee, isSessionUnlocked, allowEditAllPublic: false);

    public bool CanUserManageChannelEncryption(ChatChannel? channel, Employee? employee, bool isSessionUnlocked = true)
    {
        if (channel == null || channel.IsArchived || employee == null || !employee.IsActive || employee.IsSuspended || employee.IsBanned)
        {
            return false;
        }

        if (!employee.HasPermission(AppPermissions.Chat.Use))
        {
            return false;
        }

        if (channel.IsEncrypted && !isSessionUnlocked)
        {
            return false;
        }

        if (channel.ChannelType == ChatChannelType.Direct)
        {
            return channel.ParticipantIds != null && channel.ParticipantIds.Contains(employee.Id);
        }

        return CanUserManageChannel(channel, employee, isSessionUnlocked);
    }

    private bool CanUserControlChannel(ChatChannel? channel, Employee? employee, bool isSessionUnlocked, bool allowEditAllPublic)
    {
        if (channel == null || employee == null || !employee.IsActive || employee.IsSuspended || employee.IsBanned)
        {
            return false;
        }

        if (!employee.HasPermission(AppPermissions.Chat.Use))
        {
            return false;
        }

        if (channel.IsEncrypted && !isSessionUnlocked)
        {
            return false;
        }

        // 1-to-1 Direct channels are immutable and cannot be managed/edited/deleted by anyone (including admins)
        if (channel.ChannelType == ChatChannelType.Direct)
        {
            return false;
        }

        // Private Group channels can only be managed/deleted by their creator or an Admin who is already a participant
        if (channel.ChannelType == ChatChannelType.Group)
        {
            if (!string.IsNullOrEmpty(channel.CreatedById) && channel.CreatedById == employee.Id)
            {
                return true;
            }

            return employee.IsAdmin &&
                   channel.ParticipantIds != null &&
                   channel.ParticipantIds.Contains(employee.Id);
        }

        if (employee.IsAdmin)
        {
            return true;
        }

        if (!CanUserAccessChannel(channel, employee))
        {
            return false;
        }

        if (channel.ChannelType == ChatChannelType.Team)
        {
            var ledTeams = _teams.GetAll().Where(t => t.LeaderId == employee.Id).Select(t => t.Id).ToHashSet();
            if ((!string.IsNullOrEmpty(channel.LinkedEntityId) && ledTeams.Contains(channel.LinkedEntityId)) ||
                (channel.AllowedTeamIds != null && channel.AllowedTeamIds.Any(t => ledTeams.Contains(t))))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(channel.CreatedById) && channel.CreatedById == employee.Id)
        {
            return true;
        }

        return allowEditAllPublic &&
               employee.HasPermission(AppPermissions.Chat.EditAllPublicChannels) &&
               channel.IsPublicChannel;
    }
}
