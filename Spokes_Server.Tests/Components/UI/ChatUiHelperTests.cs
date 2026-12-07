using Spokes_Server.Components.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.UI;

public class ChatUiHelperTests
{
    [Theory]
    [InlineData(null, 6, new[] { "👍", "❤️", "😂", "😮", "😢", "🔥" })]
    [InlineData(new string[0], 6, new[] { "👍", "❤️", "😂", "😮", "😢", "🔥" })]
    [InlineData(new[] { "🎉" }, 6, new[] { "🎉", "👍", "❤️", "😂", "😮", "😢" })]
    [InlineData(new[] { "😂", "🎉" }, 6, new[] { "😂", "🎉", "👍", "❤️", "😮", "😢" })]
    [InlineData(new[] { "🎉", "🚀", "✨", "🙌", "🥳", "💯", "🔥" }, 6, new[] { "🎉", "🚀", "✨", "🙌", "🥳", "💯" })]
    [InlineData(new[] { "🎉" }, 3, new[] { "🎉", "👍", "❤️" })]
    [InlineData(null, 3, new[] { "👍", "❤️", "😂" })]
    public void GetQuickReactEmojis_PadsRecentEmojisWithUniqueDefaultsUpToRequestedCount(
        string[]? recent,
        int count,
        string[] expected)
    {
        var actual = ChatUiHelper.GetQuickReactEmojis(recent, count);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GetQuickReactEmojis_IgnoresWhitespaceEntriesAndHandlesNonPositiveCount()
    {
        Assert.Empty(ChatUiHelper.GetQuickReactEmojis(["🎉"], 0));
        Assert.Equal(
            new[] { "🎉", "👍", "❤️" },
            ChatUiHelper.GetQuickReactEmojis(["", "   ", "🎉", "🎉"], 3));
    }
}
