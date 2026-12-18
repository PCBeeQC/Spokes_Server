using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Singleton in-process event bus broadcasting chat, poll, moderation, and calendar
/// updates directly to active Blazor Server circuits.
/// </summary>
public class ChatStateService
{
    // Events
    public event Action<ChatMessage>? MessageReceived;
    public event Action<string, string, string>? UserTyping; // channelId, userId, userName
    public event Action<string, string>? UserStoppedTyping; // channelId, userId
    public event Action<ChatMessage>? MessageEdited;
    public event Action<string, string>? MessageDeleted; // channelId, messageId
    public event Action<ChatMessage>? MessageModerationDeleted;
    public event Action<ChatMessage>? MessageReinstated;
    public event Action<string, string, string, string, string>? ReactionAdded; // channelId, messageId, emoji, userId, userName
    public event Action<string, string, string, string>? ReactionRemoved; // channelId, messageId, emoji, userId
    public event Action<string, IReadOnlyList<(string MessageId, List<string> ReadBy)>>? MessagesRead; // channelId, updates
    public event Action<ReportedMessage>? ModerationAlertReceived;
    public event Action<ReportedMessage>? ModerationReportUpdated;
    public event Action<string, IReadOnlyList<string>>? RecentEmojisChanged; // userId, recent emojis (user-scoped: consumers must filter by userId)
    public event Action<CalendarEvent>? CalendarEventUpdated;
    public event Action<string>? CalendarEventDeleted;
    public event Action<ChatPoll>? PollUpdated;
    public event Action<string>? PollDeleted;
    public event Action<ArrivalCheckIn>? ArrivalCheckInUpdated;
    public event Action<ChatChannel>? ChannelCreated;
    public event Action<ChatChannel>? ChannelUpdated;
    /// <summary>
    /// Broadcasts sidebar section/category/channel ordering updates.
    /// Null userId indicates server-wide default order changed; non-null indicates that specific user's personal order changed.
    /// </summary>
    public event Action<string?>? SidebarOrderChanged;

    // Methods to trigger events
    public void NotifyCalendarEventUpdated(CalendarEvent calendarEvent) => CalendarEventUpdated?.Invoke(calendarEvent);
    public void NotifyCalendarEventDeleted(string eventId) => CalendarEventDeleted?.Invoke(eventId);
    public void NotifyPollUpdated(ChatPoll poll) => PollUpdated?.Invoke(poll);
    public void NotifyPollDeleted(string pollId) => PollDeleted?.Invoke(pollId);
    public void NotifyArrivalCheckInUpdated(ArrivalCheckIn checkIn) => ArrivalCheckInUpdated?.Invoke(checkIn);
    public void NotifyMessageReceived(ChatMessage message) => MessageReceived?.Invoke(message);
    public void NotifyModerationAlert(ReportedMessage report) => ModerationAlertReceived?.Invoke(report);
    public void NotifyModerationReportUpdated(ReportedMessage report) => ModerationReportUpdated?.Invoke(report);
    public void NotifyRecentEmojisChanged(string userId, IReadOnlyList<string> recentEmojis) => RecentEmojisChanged?.Invoke(userId, recentEmojis);
    public void NotifyUserTyping(string channelId, string userId, string userName) => UserTyping?.Invoke(channelId, userId, userName);
    public void NotifyUserStoppedTyping(string channelId, string userId) => UserStoppedTyping?.Invoke(channelId, userId);
    public void NotifyMessageEdited(ChatMessage message) => MessageEdited?.Invoke(message);
    public void NotifyMessageDeleted(string channelId, string messageId) => MessageDeleted?.Invoke(channelId, messageId);
    public void NotifyMessageModerationDeleted(ChatMessage message) => MessageModerationDeleted?.Invoke(message);
    public void NotifyMessageReinstated(ChatMessage message) => MessageReinstated?.Invoke(message);
    public void NotifyReactionAdded(string channelId, string messageId, string emoji, string userId, string userName) => ReactionAdded?.Invoke(channelId, messageId, emoji, userId, userName);
    public void NotifyReactionRemoved(string channelId, string messageId, string emoji, string userId) => ReactionRemoved?.Invoke(channelId, messageId, emoji, userId);
    public void NotifyMessagesRead(string channelId, IReadOnlyList<(string MessageId, List<string> ReadBy)> updates)
    {
        if (updates.Count > 0)
        {
            MessagesRead?.Invoke(channelId, updates);
        }
    }
    public void NotifyChannelCreated(ChatChannel channel) => ChannelCreated?.Invoke(channel);
    public void NotifyChannelUpdated(ChatChannel channel) => ChannelUpdated?.Invoke(channel);
    public void NotifySidebarOrderChanged(string? userId = null) => SidebarOrderChanged?.Invoke(userId);
}
