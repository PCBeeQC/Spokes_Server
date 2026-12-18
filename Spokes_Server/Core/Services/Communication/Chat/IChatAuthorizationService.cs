using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Authoritative domain service for evaluating chat channel access, announcement posting permissions,
/// message modifications, and message deletions across hubs, services, and UI components.
/// </summary>
public interface IChatAuthorizationService : IChatChannelAccessService
{
    /// <summary>
    /// Evaluates if an employee currently has read/view access to a channel.
    /// </summary>
    bool CanUserAccessChannel(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Evaluates if an employee currently has read/view access to a channel by ID.
    /// </summary>
    bool CanUserAccessChannel(string channelId, string userId);

    /// <summary>
    /// Evaluates if an employee has posting rights to a channel (including announcement rules).
    /// </summary>
    bool CanUserPostToChannel(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Evaluates if an employee can modify (edit) an existing message.
    /// Requires that the employee is the original sender, currently has active channel access,
    /// and has posting rights in the channel.
    /// </summary>
    bool CanUserModifyMessage(ChatMessage? message, ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Evaluates if an employee can delete an existing message.
    /// Requires that the employee currently has active channel access, and is either
    /// the original sender or holds administrative/moderator permissions.
    /// </summary>
    bool CanUserDeleteMessage(ChatMessage? message, ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Resolves all project IDs accessible by the employee (public, directly allowed, or via allowed teams).
    /// </summary>
    List<string> GetUserProjectIds(Employee? employee);

    /// <summary>
    /// Resolves all team IDs associated with the employee (direct membership or team leadership).
    /// </summary>
    List<string> GetUserTeamIds(Employee? employee);

    /// <summary>
    /// Resolves the normalized silo ID for a silo-scoped channel (General or Team).
    /// Returns false for Direct, Group, Project, or missing channels.
    /// </summary>
    bool TryGetSiloScopedChannelSiloId(string channelId, out string siloId);

    /// <summary>
    /// Returns true if the employee is currently suspended (read-only) in the silo owning <paramref name="channel"/>.
    /// </summary>
    bool IsUserSuspendedInChannelSilo(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if the employee holds Silo Manager authority (explicit manager, Admin, or Silos.ManageAll in a joined silo)
    /// for a silo-scoped (General or Team) channel. Always false for Direct, Group, or Project channels.
    /// </summary>
    bool IsSiloManagerForChannel(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if the employee has Silo Manager chat authority over the specified silo.
    /// </summary>
    bool CanUserManageSiloChat(Employee? employee, string? siloId);

    /// <summary>
    /// Returns true if the employee has Silo Manager chat authority over at least one silo (or server-wide silo authority).
    /// </summary>
    bool CanUserManageAnySiloChat(Employee? employee);

    /// <summary>
    /// Returns true if the employee is allowed to view an archived channel (via Admin, global Chat.ViewArchive, or Silo Manager authority for that channel's silo).
    /// </summary>
    bool CanUserViewArchivedChannel(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if the employee can view archived channels in at least one accessible silo.
    /// </summary>
    bool CanUserViewAnyArchivedChannels(Employee? employee);

    /// <summary>
    /// Returns true if the employee can create channels in the specified silo (via Admin, global Chat.CreateChannels, or Silo Manager authority for that silo).
    /// </summary>
    bool CanUserCreateChannelInSilo(Employee? employee, string? siloId);

    /// <summary>
    /// Returns true if the employee can create channels in at least one silo.
    /// </summary>
    bool CanUserCreateAnyChannel(Employee? employee);

    /// <summary>
    /// Returns true if the employee can manage chat categories and default sidebar order for the specified silo (or globally when siloId is null).
    /// </summary>
    bool CanUserManageCategoriesInSilo(Employee? employee, string? siloId);

    /// <summary>
    /// Returns true if the employee can manage chat categories or default sidebar order in at least one silo.
    /// </summary>
    bool CanUserManageAnyCategories(Employee? employee);

    /// <summary>
    /// Returns true if the employee can moderate non-DM/non-Group channel content (messages, polls, voice rooms)
    /// via Admin, global Chat.Moderator, or Silo Manager authority for the channel's silo.
    /// </summary>
    bool CanUserModerateChannel(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if <paramref name="moderator"/> passes the moderation target hierarchy check
    /// for content authored by <paramref name="authorUserId"/> in <paramref name="channel"/>.
    /// </summary>
    bool CanUserModerateChannelAuthor(Employee? moderator, string? authorUserId, ChatChannel? channel);

    /// <summary>
    /// Returns true if the employee can manage incoming webhooks and bot assignments on the channel
    /// (via Admin, Silo Manager authority for the channel's silo, or global Chat.ManageWebhooks + channel management).
    /// </summary>
    bool CanUserManageChannelIntegrations(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if the employee can create voice channel guest invite links on the specified voice channel.
    /// </summary>
    bool CanUserCreateVoiceInviteLinks(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if the employee can view all active voice channel guest invite links on the specified voice channel.
    /// </summary>
    bool CanUserViewVoiceInviteLinks(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Returns true if the employee can revoke another user's voice channel guest invite links on the specified voice channel.
    /// </summary>
    bool CanUserRevokeVoiceInviteLinks(ChatChannel? channel, Employee? employee);

    /// <summary>
    /// Evaluates if an employee has rights to manage channel properties, permissions, and settings.
    /// If the channel is encrypted and isSessionUnlocked is false, returns false.
    /// </summary>
    bool CanUserManageChannel(ChatChannel? channel, Employee? employee, bool isSessionUnlocked = true);

    /// <summary>
    /// Evaluates if an employee has rights to permanently delete or archive a channel.
    /// If the channel is encrypted and isSessionUnlocked is false, returns false.
    /// </summary>
    bool CanUserDeleteChannel(ChatChannel? channel, Employee? employee, bool isSessionUnlocked = true);

    /// <summary>
    /// Evaluates if an employee has rights to enable, disable, or sync encryption on a channel.
    /// Archived channels cannot have encryption modified. For 1-on-1 Direct channels, any active
    /// participant may manage encryption; for all other channel types, channel management rights apply.
    /// </summary>
    bool CanUserManageChannelEncryption(ChatChannel? channel, Employee? employee, bool isSessionUnlocked = true);
}
