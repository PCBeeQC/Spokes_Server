using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Data.Repositories.Core;

namespace Spokes_Server.Core.Data.Repositories.Communication;

public class ChatReadStateRepository : JsonRepository<ChatReadState>
{
    private readonly CompanyProfileRepository _companyProfile;

    public ChatReadStateRepository(DiskPersistenceService writer, IConfiguration config, CompanyProfileRepository companyProfile)
        : base(writer, Path.Combine(config["DataPath"] ?? Path.Combine(AppContext.BaseDirectory, "data"), "chat", "readstates"), "*.json")
    {
        _companyProfile = companyProfile;
    }

    protected override string GetFilePath(ChatReadState item) =>
        Path.Combine(_basePath, $"{item.Id}.json");

    public ChatReadState? GetReadState(string userId, string channelId) =>
        GetById(ChatReadState.CreateId(userId, channelId));

    /// <summary>
    /// Mark a channel as read for a user (updates LastReadAt to now).
    /// Leaves NotificationLevel unset so the user dynamically inherits channel/server defaults until they customize it.
    /// </summary>
    public void MarkAsRead(string userId, string channelId, string? channelType = null, bool isVoiceChannel = false)
    {
        var id = ChatReadState.CreateId(userId, channelId);
        var state = GetById(id);

        if (state == null)
        {
            state = new ChatReadState
            {
                Id = id,
                UserId = userId,
                ChannelId = channelId,
                LastReadAt = DateTime.UtcNow,
                NotificationLevel = null,
                IsCustomNotificationLevel = false
            };
        }
        else
        {
            state.LastReadAt = DateTime.UtcNow;
        }

        Save(state);
    }

    /// <summary>
    /// Returns the last read timestamp, or <see cref="DateTime.MinValue"/> if never read.
    /// </summary>
    public DateTime GetLastReadAt(string userId, string channelId) =>
        GetReadState(userId, channelId)?.LastReadAt ?? DateTime.MinValue;

    public void SetNotificationLevel(string userId, string channelId, string? level)
    {
        var id = ChatReadState.CreateId(userId, channelId);
        var state = GetById(id);
        var isCustom = !string.IsNullOrWhiteSpace(level);
        var storedLevel = isCustom ? level : null;

        if (state == null)
        {
            state = new ChatReadState
            {
                Id = id,
                UserId = userId,
                ChannelId = channelId,
                NotificationLevel = storedLevel,
                IsCustomNotificationLevel = isCustom
            };
        }
        else
        {
            state.NotificationLevel = storedLevel;
            state.IsCustomNotificationLevel = isCustom;
        }

        Save(state);
    }

    public void ResetNotificationLevelToDefault(string userId, string channelId) =>
        SetNotificationLevel(userId, channelId, null);

    /// <summary>
    /// Returns true if the user is currently inheriting the channel/server default notification level
    /// (including legacy read-state records whose stamped value matched the old channel-type default).
    /// </summary>
    public bool IsUsingDefaultNotificationLevel(string userId, ChatChannel? channel)
    {
        if (channel == null) return true;
        var state = GetReadState(userId, channel.Id);
        return IsStateUsingDefault(state, channel.ChannelType, channel.IsVoiceChannel);
    }

    /// <summary>
    /// Returns the user's effective notification level for a channel, respecting explicit user overrides
    /// while dynamically inheriting the channel's DefaultNotificationLevel (or server default) when on default.
    /// </summary>
    public string GetNotificationLevel(string userId, ChatChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return GetNotificationLevel(
            userId,
            channel.Id,
            channel.ChannelType,
            channel.IsVoiceChannel,
            channel.DefaultNotificationLevel);
    }

    /// <summary>
    /// Returns the stored notification level if the user customized it, or the effective default for the channel.
    /// </summary>
    public string GetNotificationLevel(
        string userId,
        string channelId,
        string? channelType = null,
        bool isVoiceChannel = false,
        string? channelDefaultNotificationLevel = null)
    {
        var state = GetReadState(userId, channelId);
        var defaultPublicSub = _companyProfile.Get().DefaultPublicChannelSubscription;
        var effectiveDefault = channelType != ChatChannelType.Direct && ChatNotificationLevel.IsValid(channelDefaultNotificationLevel)
            ? ChatNotificationLevel.Normalize(channelDefaultNotificationLevel)!
            : ChatReadState.DefaultNotificationLevel(channelType, isVoiceChannel, defaultPublicSub);

        if (IsStateUsingDefault(state, channelType, isVoiceChannel, defaultPublicSub))
        {
            return effectiveDefault;
        }

        return state!.NotificationLevel!;
    }

    private bool IsStateUsingDefault(ChatReadState? state, string? channelType, bool isVoiceChannel, string? defaultPublicSub = null)
    {
        if (state == null || string.IsNullOrWhiteSpace(state.NotificationLevel))
        {
            return true;
        }

        if (state.IsCustomNotificationLevel == true)
        {
            return false;
        }

        if (state.IsCustomNotificationLevel == false)
        {
            return true;
        }

        // Legacy read-state file (IsCustomNotificationLevel == null):
        // Old MarkAsRead stamped the channel-type default into NotificationLevel.
        // Preserve any deliberate override (e.g. "None"/Muted or a non-default choice),
        // while allowing states that simply matched the old default to inherit per-channel defaults.
        var publicSub = defaultPublicSub ?? _companyProfile.Get().DefaultPublicChannelSubscription;
        var legacyDefault = ChatReadState.DefaultNotificationLevel(channelType, isVoiceChannel, publicSub);
        return string.Equals(state.NotificationLevel, legacyDefault, StringComparison.OrdinalIgnoreCase);
    }
}
