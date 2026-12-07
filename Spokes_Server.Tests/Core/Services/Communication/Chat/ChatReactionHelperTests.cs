using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class ChatReactionHelperTests
{
    [Theory]
    [InlineData("👍:user-1", true, "👍", "user-1")]
    [InlineData("❤️:user-2", true, "❤️", "user-2")]
    [InlineData(":custom_wave::user-3", true, ":custom_wave:", "user-3")]
    [InlineData("", false, "", "")]
    [InlineData("   ", false, "", "")]
    [InlineData("👍", false, "", "")]
    [InlineData(":user-1", false, "", "")]
    [InlineData("👍:", false, "", "")]
    [InlineData("👍:   ", false, "", "")]
    public void TryParseReactionEntry_ParsesValidAndRejectsMalformedEntries(
        string raw,
        bool expectedValid,
        string expectedEmoji,
        string expectedUserId)
    {
        var valid = ChatReactionHelper.TryParseReactionEntry(raw, out var emoji, out var userId);

        Assert.Equal(expectedValid, valid);
        Assert.Equal(expectedEmoji, emoji);
        Assert.Equal(expectedUserId, userId);
    }

    [Fact]
    public void BuildGroups_PreservesInsertionOrder_DeduplicatesPerEmoji_AndTracksCurrentUser()
    {
        var reactions = new[]
        {
            "😂:u-1",
            "👍:u-2",
            "😂:u-2",
            "😂:u-1", // duplicate entry for same user+emoji
            "malformed-entry",
            "🔥:u-3"
        };

        var groups = ChatReactionHelper.BuildGroups(reactions, currentUserId: "u-2");

        Assert.Equal(3, groups.Count);

        Assert.Equal("😂", groups[0].Emoji);
        Assert.Equal(2, groups[0].Count);
        Assert.Equal(new[] { "u-1", "u-2" }, groups[0].UserIds);
        Assert.True(groups[0].HasReacted);

        Assert.Equal("👍", groups[1].Emoji);
        Assert.Equal(1, groups[1].Count);
        Assert.True(groups[1].HasReacted);

        Assert.Equal("🔥", groups[2].Emoji);
        Assert.Equal(1, groups[2].Count);
        Assert.False(groups[2].HasReacted);
    }

    [Theory]
    [InlineData("🔥", "🔥")]
    [InlineData("👍", "👍")]
    [InlineData("🎉", "😂")]
    [InlineData(null, "😂")]
    [InlineData("", "😂")]
    public void ResolveInitialEmoji_SelectsRequestedWhenPresent_OtherwiseFallsBackToFirst(
        string? requestedEmoji,
        string expectedSelected)
    {
        var groups = ChatReactionHelper.BuildGroups(new[] { "😂:u-1", "👍:u-2", "🔥:u-3" });

        var selected = ChatReactionHelper.ResolveInitialEmoji(groups, requestedEmoji);

        Assert.Equal(expectedSelected, selected);
    }

    [Fact]
    public void ResolveInitialEmoji_ReturnsNullWhenEmpty()
    {
        Assert.Null(ChatReactionHelper.ResolveInitialEmoji(Array.Empty<ChatReactionGroup>(), "👍"));
    }

    [Fact]
    public void ResolveReactors_SortsAlphabetically_AndFallsBackToUnknownUserForMissingEmployees()
    {
        var employees = new List<Employee>
        {
            new() { Id = "u-1", FirstName = "Sophie", LastName = "Martin" },
            new() { Id = "u-2", FirstName = "Alex", LastName = "Tremblay" }
        };

        var resolved = ChatReactionHelper.ResolveReactors(
            new[] { "u-1", "u-missing", "u-2" },
            employees,
            "Unknown User");

        Assert.Equal(3, resolved.Count);
        Assert.Equal("Alex Tremblay", resolved[0].FullName);
        Assert.Equal("Sophie Martin", resolved[1].FullName);
        Assert.Equal("Unknown User", resolved[2].FullName);
        Assert.Equal("u-missing", resolved[2].Id);
    }
}
