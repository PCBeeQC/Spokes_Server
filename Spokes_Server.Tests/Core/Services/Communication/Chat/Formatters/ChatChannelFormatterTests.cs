using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Services.Communication.Chat.Formatters;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat.Formatters;

public class ChatChannelFormatterTests
{
    private readonly Employee _currentUser = new()
    {
        Id = "user1",
        FirstName = "Alex",
        LastName = "Larsson"
    };

    private readonly Employee _otherUser = new()
    {
        Id = "user2",
        FirstName = "Jane",
        LastName = "Doe"
    };

    private readonly Employee _thirdUser = new()
    {
        Id = "user3",
        FirstName = "Bob",
        LastName = "Smith"
    };

    private readonly Employee _fourthUser = new()
    {
        Id = "user4",
        FirstName = "Alice",
        LastName = "Jones"
    };

    private readonly Employee _fifthUser = new()
    {
        Id = "user5",
        FirstName = "Charlie",
        LastName = "Brown"
    };

    private Employee? LookupEmployee(string id) => id switch
    {
        "user1" => _currentUser,
        "user2" => _otherUser,
        "user3" => _thirdUser,
        "user4" => _fourthUser,
        "user5" => _fifthUser,
        _ => null
    };

    [Theory]
    [InlineData(ChatChannelType.Direct, new[] { "user1", "user1" }, true)]
    [InlineData(ChatChannelType.Direct, new[] { "user1" }, true)]
    [InlineData(ChatChannelType.Direct, new[] { "user1", "user2" }, false)]
    [InlineData(ChatChannelType.General, new[] { "user1", "user1" }, false)]
    public void IsSelfDirectMessage_EvaluatesChannelTypeAndParticipants(string channelType, string[] participantIds, bool expected)
    {
        var channel = new ChatChannel
        {
            ChannelType = channelType,
            ParticipantIds = participantIds.ToList()
        };

        Assert.Equal(expected, ChatChannelFormatter.IsSelfDirectMessage(channel, "user1"));
    }

    [Theory]
    [InlineData(ChatChannelType.Direct, "Direct Message", new[] { "user1", "user1" }, "user1", "Alex Larsson (you)")]
    [InlineData(ChatChannelType.Direct, "Direct Message", new[] { "user1" }, "user1", "Alex Larsson (you)")]
    [InlineData(ChatChannelType.Direct, "Direct Message", new[] { "missing_user", "missing_user" }, "missing_user", "Unknown User (you)")]
    [InlineData(ChatChannelType.Direct, "Direct Message", new[] { "user1", "user2" }, "user1", "Jane Doe")]
    [InlineData(ChatChannelType.Direct, "Direct Message", new[] { "user1", "user2" }, "user2", "Alex Larsson")]
    [InlineData(ChatChannelType.Group, "Project Alpha Chat", new[] { "user1", "user2", "user3" }, "user1", "Project Alpha Chat")]
    [InlineData(ChatChannelType.Group, "", new[] { "user1", "user2", "user3" }, "user1", "Jane, Bob")]
    [InlineData(ChatChannelType.Group, "", new[] { "user1", "user2", "user3", "user4", "user5" }, "user1", "Jane, Bob, Alice +1")]
    [InlineData(ChatChannelType.General, "announcements", new string[0], "user1", "announcements")]
    [InlineData(ChatChannelType.Direct, "Direct Message", new[] { "user1", "user2", "user3", "user4" }, "user1", "Jane, Bob, Alice")]
    [InlineData(ChatChannelType.Direct, "Legacy Team Chat", new[] { "user1", "user2", "user3" }, "user1", "Legacy Team Chat")]
    [InlineData(ChatChannelType.Direct, "", new[] { "user1", "unknown1", "unknown2" }, "user1", "Direct Message")]
    [InlineData(ChatChannelType.Group, "", new[] { "user1", "unknown1" }, "user1", "Group Chat")]
    [InlineData(ChatChannelType.General, "   ", new string[0], "user1", "Unnamed Channel")]
    [InlineData(ChatChannelType.Direct, "Direct Message", new string[0], "user1", "Unknown User")]
    public void GetDisplayName_ResolvesExpectedDisplayName(
        string channelType,
        string name,
        string[] participantIds,
        string viewerId,
        string expected)
    {
        var channel = new ChatChannel
        {
            Name = name,
            ChannelType = channelType,
            ParticipantIds = participantIds.ToList()
        };

        var displayName = ChatChannelFormatter.GetDisplayName(channel, viewerId, LookupEmployee);

        Assert.Equal(expected, displayName);
    }

    [Fact]
    public void GetDisplayName_NullChannel_ReturnsUnnamedChannel()
    {
        var displayName = ChatChannelFormatter.GetDisplayName(null, "user1", LookupEmployee);

        Assert.Equal("Unnamed Channel", displayName);
    }

    [Fact]
    public void GetDisplayName_SupportsEmployeesCollectionOverload()
    {
        var employees = new List<Employee> { _currentUser, _otherUser };
        var channel = new ChatChannel
        {
            Name = "Direct Message",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user1" }
        };

        var displayName = ChatChannelFormatter.GetDisplayName(channel, "user1", employees);

        Assert.Equal("Alex Larsson (you)", displayName);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(false, "user1")]
    public void IsSelfDirectMessage_ReturnsFalse_WhenChannelIsNull_OrUserIdIsEmpty(bool channelExists, string? userId)
    {
        var channel = channelExists
            ? new ChatChannel
            {
                ChannelType = ChatChannelType.Direct,
                ParticipantIds = new List<string> { "user1" }
            }
            : null;

        Assert.False(ChatChannelFormatter.IsSelfDirectMessage(channel, userId));
    }

    [Fact]
    public void IsSelfDirectMessage_ReturnsFalse_WhenParticipantIdsNullOrEmpty()
    {
        var channelWithNull = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = null!
        };
        var channelWithEmpty = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string>()
        };

        Assert.False(ChatChannelFormatter.IsSelfDirectMessage(channelWithNull, "user1"));
        Assert.False(ChatChannelFormatter.IsSelfDirectMessage(channelWithEmpty, "user1"));
    }

    [Fact]
    public void GetDisplayName_WhenEmployeesCollectionIsNull_FallsBackGracefully()
    {
        var channel = new ChatChannel
        {
            Name = "Direct Message",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user2" }
        };

        var displayName = ChatChannelFormatter.GetDisplayName(channel, "user1", (IEnumerable<Employee>?)null);

        Assert.Equal("Unknown User", displayName);
    }

    [Fact]
    public void GetDirectMessageParticipant_StandardDM_ReturnsOtherEmployee()
    {
        var employees = new List<Employee> { _currentUser, _otherUser };
        var channel = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user2" }
        };

        var participant = ChatChannelFormatter.GetDirectMessageParticipant(channel, "user1", employees);

        Assert.Same(_otherUser, participant);
    }

    [Fact]
    public void GetDirectMessageParticipant_SelfDM_ReturnsCurrentEmployee()
    {
        var employees = new List<Employee> { _currentUser, _otherUser };
        var channel = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user1" }
        };

        var participant = ChatChannelFormatter.GetDirectMessageParticipant(channel, "user1", employees);

        Assert.Same(_currentUser, participant);
    }

    [Fact]
    public void GetDirectMessageParticipant_LegacyGroupDM_ReturnsNull()
    {
        var employees = new List<Employee> { _currentUser, _otherUser, _thirdUser };
        var channel = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user2", "user3" }
        };

        Assert.Null(ChatChannelFormatter.GetDirectMessageParticipantId(channel, "user1"));
        Assert.Null(ChatChannelFormatter.GetDirectMessageParticipant(channel, "user1", employees));
    }

    [Theory]
    [InlineData(ChatChannelType.General)]
    [InlineData(ChatChannelType.Group)]
    [InlineData(ChatChannelType.Team)]
    [InlineData(ChatChannelType.Project)]
    public void GetDirectMessageParticipantId_NonDirectChannel_ReturnsNull(string channelType)
    {
        var channel = new ChatChannel
        {
            ChannelType = channelType,
            ParticipantIds = new List<string> { "user1", "user2" }
        };

        Assert.Null(ChatChannelFormatter.GetDirectMessageParticipantId(channel, "user1"));
    }

    [Fact]
    public void GetDirectMessageParticipant_NullOrEmptyInputs_ReturnsNull()
    {
        var dmChannel = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user2" }
        };
        var emptyChannel = new ChatChannel
        {
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string>()
        };

        Assert.Null(ChatChannelFormatter.GetDirectMessageParticipant(null, "user1", new[] { _currentUser }));
        Assert.Null(ChatChannelFormatter.GetDirectMessageParticipant(emptyChannel, "user1", new[] { _currentUser }));
        Assert.Null(ChatChannelFormatter.GetDirectMessageParticipant(dmChannel, "user1", null));
    }
}
