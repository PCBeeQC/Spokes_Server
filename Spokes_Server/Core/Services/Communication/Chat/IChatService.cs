using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Service interface defining chat messaging, channel lifecycle, typing, reactions, and read state operations.
/// </summary>
public interface IChatService
{
    Task<SpokesResult<ChatMessage>> SendMessageAsync(string senderId, string channelId, string content, string? replyToId = null);
    Task<SpokesResult<ChatMessage>> SendMessageAsync(string senderId, string channelId, string content, string? replyToId, CancellationToken cancellationToken);
    Task<SpokesResult<ChatMessage>> SendMessageAsync(SendMessageOptions options, CancellationToken cancellationToken = default);
    Task<SpokesResult<ChatMessage>> SendGuestVoiceChannelMessageAsync(string channelId, string guestIdentity, string guestDisplayName, string content, CancellationToken cancellationToken = default);
    Task<SpokesResult> EditMessageAsync(string userId, string messageId, string newContent, string? requestingUserPrivateKey = null, CancellationToken cancellationToken = default);
    Task<SpokesResult<ChatMessage>> ConvertMessageMediaToAlbumAsync(string userId, string messageId, string? targetAlbumId, string? newAlbumTitle, string? privateKey = null, CancellationToken cancellationToken = default);
    Task<SpokesResult> DeleteMessageAsync(string userId, string messageId, CancellationToken cancellationToken = default);
    Task<SpokesResult> ToggleReactionAsync(string userId, string messageId, string emoji, CancellationToken cancellationToken = default);
    Task<SpokesResult> AddReactionAsync(string userId, string messageId, string emoji, CancellationToken cancellationToken = default);
    Task<SpokesResult> RemoveReactionAsync(string userId, string messageId, string emoji, CancellationToken cancellationToken = default);
    Task MarkMessageAsReadAsync(string userId, string channelId, string messageId, CancellationToken cancellationToken = default);
    Task MarkChannelMessagesAsReadAsync(string userId, string channelId, int count = 50, CancellationToken cancellationToken = default);
    Task StartTypingAsync(string userId, string channelId, CancellationToken cancellationToken = default);
    Task StopTypingAsync(string userId, string channelId, CancellationToken cancellationToken = default);
    Task<SpokesResult> AdminDeleteMessageAsync(string messageId, string requestingUserId, CancellationToken cancellationToken = default);
    Task<SpokesResult<ChatMessage>> ReinstateModerationDeletedMessageAsync(string messageId, string requestingUserId, CancellationToken cancellationToken = default);
    Task<SpokesResult> PermanentlyScrubModerationDeletedMessageAsync(string messageId, CancellationToken cancellationToken = default);
    ChatChannel CreateDirectMessageChannel(string initiatorUserId, string targetUserId);
    ChatChannel CreateGroupDirectMessageChannel(string initiatorUserId, List<string> targetUserIds);
    ChatChannel CreateTeamChannel(string initiatorUserId, List<string> teamIds, string? defaultNotificationLevel = null);
    ChatChannel CreateChannel(ChatChannel channel);
    SpokesResult UpdateChannel(ChatChannel channel, string requestingUserId, bool isSessionUnlocked = true);
    SpokesResult DeleteChannel(string channelId, string requestingUserId, bool isSessionUnlocked = true);
    SpokesResult ArchiveChannel(string channelId, bool archive, string requestingUserId, bool isSessionUnlocked = true);
    SpokesResult UpdateChannelOrders(Dictionary<string, int> channelOrders, string requestingUserId);
    List<ChatCategory> GetCategories();
    int GetCategoryChannelCount(string categoryId, string requestingUserId);
    SpokesResult<ChatCategory> CreateCategory(string name, string requestingUserId, string? siloId = null);
    SpokesResult UpdateCategoryOrders(Dictionary<string, int> categoryOrders, string requestingUserId);
    SpokesResult SavePersonalSidebarOrder(
        string userId,
        Dictionary<string, int>? customSiloOrder = null,
        Dictionary<string, int>? customCategoryOrder = null,
        Dictionary<string, int>? customChannelOrder = null);
    SpokesResult ResetPersonalSidebarOrder(string userId);
    SpokesResult DeleteCategory(string categoryId, string requestingUserId, bool isSessionUnlocked = true);
    SpokesResult LeaveGroupChannel(string channelId, string requestingUserId);
}
