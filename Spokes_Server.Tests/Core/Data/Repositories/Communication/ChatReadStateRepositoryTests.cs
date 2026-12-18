using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Tests.Helpers;
using Xunit;

namespace Spokes_Server.Tests.Core.Data.Repositories.Communication;

public class ChatReadStateRepositoryTests : RepositoryTestFixture<ChatReadStateRepository>
{
    public ChatReadStateRepositoryTests()
        : base((writer, config) => new ChatReadStateRepository(writer, config, new CompanyProfileRepository(writer, config)), "ReadStates")
    {
    }

    [Fact]
    public void MarkAsRead_CreatesNewStateIfMissing()
    {
        _repo.MarkAsRead("user1", "channel1");

        var state = _repo.GetReadState("user1", "channel1");
        Assert.NotNull(state);
        Assert.Equal("user1", state.UserId);
        Assert.Equal("channel1", state.ChannelId);

        // LastReadAt should be very recent
        Assert.True((DateTime.UtcNow - state.LastReadAt).TotalSeconds < 5);
    }

    [Fact]
    public void MarkAsRead_UpdatesExistingState()
    {
        var oldTime = DateTime.UtcNow.AddDays(-1);
        _repo.Save(new ChatReadState
        {
            Id = ChatReadState.CreateId("user2", "channel2"),
            UserId = "user2",
            ChannelId = "channel2",
            LastReadAt = oldTime
        });

        _repo.MarkAsRead("user2", "channel2");

        var state = _repo.GetReadState("user2", "channel2");
        Assert.NotNull(state);
        Assert.True(state.LastReadAt > oldTime);
    }

    [Fact]
    public void GetLastReadAt_ReturnsMinValueIfNotFound()
    {
        var time = _repo.GetLastReadAt("user5", "unknown_channel");
        Assert.Equal(DateTime.MinValue, time);
    }

    [Fact]
    public void GetLastReadAt_ReturnsCorrectTimeIfFound()
    {
        _repo.MarkAsRead("user6", "channel6");
        var time = _repo.GetLastReadAt("user6", "channel6");
        Assert.True(time > DateTime.MinValue);
    }

    [Fact]
    public void SetNotificationLevel_CreatesNewStateIfMissing()
    {
        _repo.SetNotificationLevel("user7", "channel7", "mute");

        var level = _repo.GetNotificationLevel("user7", "channel7");
        Assert.Equal("mute", level);
    }

    [Fact]
    public void SetNotificationLevel_UpdatesExistingState()
    {
        _repo.MarkAsRead("user8", "channel8"); // Creates state with default level implicitly or explicitly
        _repo.SetNotificationLevel("user8", "channel8", "mentions");

        var state = _repo.GetReadState("user8", "channel8");
        Assert.NotNull(state);
        Assert.Equal("mentions", state.NotificationLevel);
    }

    [Fact]
    public void GetNotificationLevel_ReturnsFallbackIfNotSet()
    {
        // Using a user/channel combination that doesn't exist in cache
        var level = _repo.GetNotificationLevel("user9", "channel9", ChatChannelType.Project.ToString());

        // Should be the default for project
        Assert.Equal(ChatReadState.DefaultNotificationLevel(ChatChannelType.Project.ToString(), false), level);
    }

    [Fact]
    public void GetFilePath_SavesInReadstatesFolderWithIdJson()
    {
        var state = new ChatReadState
        {
            Id = ChatReadState.CreateId("user-disk", "chan-disk"),
            UserId = "user-disk",
            ChannelId = "chan-disk"
        };

        _repo.Save(state);
        _writer.FlushAll();

        var expectedPath = Path.Combine(_testDataDir, "chat", "readstates", $"{state.Id}.json");
        Assert.True(File.Exists(expectedPath));
    }

    [Fact]
    public void GetNotificationLevel_WhenStateExistsWithNotificationLevel_ReturnsStoredValue()
    {
        var state = new ChatReadState
        {
            Id = ChatReadState.CreateId("userA", "chanA"),
            UserId = "userA",
            ChannelId = "chanA",
            NotificationLevel = "All"
        };
        _repo.Save(state);

        var level = _repo.GetNotificationLevel("userA", "chanA", ChatChannelType.General.ToString());
        Assert.Equal("All", level);
    }

    [Fact]
    public void GetNotificationLevel_WhenStateExistsWithoutLevel_ReturnsMentionsDefault()
    {
        var state = new ChatReadState
        {
            Id = ChatReadState.CreateId("userB", "chanB"),
            UserId = "userB",
            ChannelId = "chanB",
            NotificationLevel = null!
        };
        _repo.Save(state);

        var level = _repo.GetNotificationLevel("userB", "chanB", ChatChannelType.General.ToString(), false);
        Assert.Equal(ChatReadState.DefaultNotificationLevel(ChatChannelType.General.ToString(), false, "Mentions"), level);
    }

    [Fact]
    public void MarkAsRead_WithVoiceChannel_InheritsVoiceDefaultWithoutStampingCustomOverride()
    {
        _repo.MarkAsRead("userVoice", "chanVoice", ChatChannelType.General.ToString(), isVoiceChannel: true);

        var state = _repo.GetReadState("userVoice", "chanVoice");
        Assert.NotNull(state);
        Assert.Null(state.NotificationLevel);
        Assert.False(state.IsCustomNotificationLevel);
        Assert.Equal(
            ChatNotificationLevel.Mentions,
            _repo.GetNotificationLevel("userVoice", "chanVoice", ChatChannelType.General.ToString(), isVoiceChannel: true));
    }

    [Fact]
    public void PerChannelDefault_UpdatesUsersOnDefaultAndPreservesCustomizedUsersAcrossReload()
    {
        var channel = new ChatChannel
        {
            Id = "chan-alerts-default",
            Name = "Alerts",
            ChannelType = ChatChannelType.General,
            DefaultNotificationLevel = ChatNotificationLevel.All
        };

        // User 1 reads channel (stays on default)
        _repo.MarkAsRead("u-default", channel.Id, channel.ChannelType, channel.IsVoiceChannel);
        // User 2 explicitly sets Mentions
        _repo.SetNotificationLevel("u-custom", channel.Id, ChatNotificationLevel.Mentions);
        // User 3 has legacy read state stamped with old server default ("Mentions")
        _repo.Save(new ChatReadState
        {
            Id = ChatReadState.CreateId("u-legacy-default", channel.Id),
            UserId = "u-legacy-default",
            ChannelId = channel.Id,
            NotificationLevel = ChatNotificationLevel.Mentions,
            IsCustomNotificationLevel = null
        });
        // User 4 has legacy read state that was explicitly Muted ("None")
        _repo.Save(new ChatReadState
        {
            Id = ChatReadState.CreateId("u-legacy-muted", channel.Id),
            UserId = "u-legacy-muted",
            ChannelId = channel.Id,
            NotificationLevel = ChatNotificationLevel.None,
            IsCustomNotificationLevel = null
        });
        _writer.FlushAll();

        // Reload from disk to verify persistence
        var reloaded = new ChatReadStateRepository(_writer, _config, new CompanyProfileRepository(_writer, _config));
        reloaded.LoadFromDisk();

        Assert.Equal(ChatNotificationLevel.All, reloaded.GetNotificationLevel("u-default", channel));
        Assert.True(reloaded.IsUsingDefaultNotificationLevel("u-default", channel));

        Assert.Equal(ChatNotificationLevel.Mentions, reloaded.GetNotificationLevel("u-custom", channel));
        Assert.False(reloaded.IsUsingDefaultNotificationLevel("u-custom", channel));

        Assert.Equal(ChatNotificationLevel.All, reloaded.GetNotificationLevel("u-legacy-default", channel));
        Assert.True(reloaded.IsUsingDefaultNotificationLevel("u-legacy-default", channel));

        Assert.Equal(ChatNotificationLevel.None, reloaded.GetNotificationLevel("u-legacy-muted", channel));
        Assert.False(reloaded.IsUsingDefaultNotificationLevel("u-legacy-muted", channel));

        // Now admin changes existing channel's default to None (Muted)
        channel.DefaultNotificationLevel = ChatNotificationLevel.None;

        Assert.Equal(ChatNotificationLevel.None, reloaded.GetNotificationLevel("u-default", channel));
        Assert.Equal(ChatNotificationLevel.Mentions, reloaded.GetNotificationLevel("u-custom", channel));
        Assert.Equal(ChatNotificationLevel.None, reloaded.GetNotificationLevel("u-legacy-default", channel));
        Assert.Equal(ChatNotificationLevel.None, reloaded.GetNotificationLevel("u-legacy-muted", channel));

        // User 2 resets to channel default -> now inherits None
        reloaded.ResetNotificationLevelToDefault("u-custom", channel.Id);
        Assert.True(reloaded.IsUsingDefaultNotificationLevel("u-custom", channel));
        Assert.Equal(ChatNotificationLevel.None, reloaded.GetNotificationLevel("u-custom", channel));
    }
}
