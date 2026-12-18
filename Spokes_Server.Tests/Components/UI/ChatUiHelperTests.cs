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

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("Hello @[Alex Tremblay] and @[Sophie Martin]!", "Hello @Alex Tremblay and @Sophie Martin!")]
    [InlineData("Line 1\r\nLine 2\nLine 3\rLine 4", "Line 1 Line 2 Line 3 Line 4")]
    [InlineData("Hey @[Alex Tremblay]\r\nPlease review the deployment notes.", "Hey @Alex Tremblay Please review the deployment notes.")]
    public void FormatSingleLinePreview_FlattensNewlinesAndUnwrapsMentions(string? input, string expected)
    {
        Assert.Equal(expected, ChatUiHelper.FormatSingleLinePreview(input));
    }

    [Fact]
    public void FormatSingleLinePreview_PreservesDesktopLengthStringsAndCapsOversizedPayloads()
    {
        var desktopLengthMessage = new string('a', 180);
        Assert.Equal(desktopLengthMessage, ChatUiHelper.FormatSingleLinePreview(desktopLengthMessage));

        var exactLimit = new string('b', ChatUiHelper.DefaultPreviewMaxLength);
        Assert.Equal(exactLimit, ChatUiHelper.FormatSingleLinePreview(exactLimit));

        var oversized = new string('c', ChatUiHelper.DefaultPreviewMaxLength + 50);
        var capped = ChatUiHelper.FormatSingleLinePreview(oversized);
        Assert.Equal(ChatUiHelper.DefaultPreviewMaxLength + 1, capped.Length);
        Assert.EndsWith("…", capped);
    }

    [Fact]
    public void FormatSingleLinePreview_DoesNotSplitUtf16SurrogatePairAtCapBoundary()
    {
        // 4 ASCII chars + 2-code-unit emoji (indices 4 and 5) => maxLength 5 lands on high surrogate
        var input = "test🎉tail";
        var capped = ChatUiHelper.FormatSingleLinePreview(input, maxLength: 5);
        Assert.Equal("test…", capped);
    }
}
