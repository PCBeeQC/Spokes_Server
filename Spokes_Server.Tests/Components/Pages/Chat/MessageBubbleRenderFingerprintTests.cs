using System;
using System.Collections.Generic;
using Spokes_Server.Components.Pages.Chat;
using Spokes_Server.Core.Models.Communication;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Chat;

public class MessageBubbleRenderFingerprintTests
{
    public static IEnumerable<object[]> SingleParameterChangeCases()
    {
        yield return new object[]
        {
            "channelKey",
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(101, false, false, false, "", null, null, null, 0, 0, false, false, null)),
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(101, false, false, false, "", null, "base64DecryptedChannelKey", null, 0, 0, false, false, null)),
            "base64DecryptedChannelKey"
        };
        yield return new object[]
        {
            "decryptedContent null->empty",
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(202, false, false, false, null, null, null, null, 0, 0, false, false, null)),
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(202, false, false, false, "", null, null, null, 0, 0, false, false, null)),
            string.Empty
        };
        yield return new object[]
        {
            "decryptedReplyContent null->empty",
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(303, false, false, false, "text", null, "key", null, 0, 0, false, false, null)),
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(303, false, false, false, "text", "", "key", null, 0, 0, false, false, null)),
            string.Empty
        };
        yield return new object[]
        {
            "isMobile",
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(505, false, false, false, "Hello", null, null, null, 0, 0, false, false, null, isMobile: false)),
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(505, false, false, false, "Hello", null, null, null, 0, 0, false, false, null, isMobile: true)),
            string.Empty
        };
        yield return new object[]
        {
            "showMoreMenu",
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(606, false, false, true, "Hello", null, null, null, 0, 0, false, null, null, isMobile: false, showMoreMenu: false)),
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(606, false, false, true, "Hello", null, null, null, 0, 0, false, null, null, isMobile: false, showMoreMenu: true)),
            string.Empty
        };
        yield return new object[]
        {
            "isActionSheetTarget",
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(607, false, false, true, "Hello", null, null, null, 0, 0, false, null, null, isMobile: true, showMoreMenu: false, isVoiceConnecting: null, isActionSheetTarget: false)),
            new Func<string>(() => MessageBubble.BuildRenderFingerprint(607, false, false, true, "Hello", null, null, null, 0, 0, false, null, null, isMobile: true, showMoreMenu: false, isVoiceConnecting: null, isActionSheetTarget: true)),
            string.Empty
        };
    }

    [Theory]
    [MemberData(nameof(SingleParameterChangeCases))]
    public void BuildRenderFingerprint_WhenSingleParameterChanges_ChangesFingerprint(
        string scenario,
        Func<string> buildBefore,
        Func<string> buildAfter,
        string expectedSubstring)
    {
        _ = scenario;
        var before = buildBefore();
        var after = buildAfter();

        Assert.NotEqual(before, after);
        if (!string.IsNullOrEmpty(expectedSubstring))
        {
            Assert.Contains(expectedSubstring, after);
        }
    }

    [Fact]
    public void BuildRenderFingerprint_WhenNoPropertiesChange_ProducesIdenticalFingerprint()
    {
        var readers = new List<string> { "user-1", "user-2" };

        var fingerprint1 = MessageBubble.BuildRenderFingerprint(
            dataVersionHash: 404,
            isEditing: false,
            isGrouped: false,
            isOwnMessage: true,
            decryptedContent: "Hello world",
            decryptedReplyContent: null,
            channelKey: "test-key-123",
            readReceiptUserIds: readers,
            linkPreviewsCount: 1,
            skeletonCount: 0,
            isExpanded: false,
            isInVoiceCall: false,
            currentVoiceChannelId: null);

        var fingerprint2 = MessageBubble.BuildRenderFingerprint(
            dataVersionHash: 404,
            isEditing: false,
            isGrouped: false,
            isOwnMessage: true,
            decryptedContent: "Hello world",
            decryptedReplyContent: null,
            channelKey: "test-key-123",
            readReceiptUserIds: readers,
            linkPreviewsCount: 1,
            skeletonCount: 0,
            isExpanded: false,
            isInVoiceCall: false,
            currentVoiceChannelId: null);

        Assert.Equal(fingerprint1, fingerprint2);
    }

    [Fact]
    public void BuildRenderFingerprint_WithLargeDecryptedContent_RemainsCompact()
    {
        var hugeText = new string('Z', 200_000);
        var fp = MessageBubble.BuildRenderFingerprint(
            dataVersionHash: 707,
            isEditing: false,
            isGrouped: false,
            isOwnMessage: false,
            decryptedContent: hugeText,
            decryptedReplyContent: hugeText,
            channelKey: "key",
            readReceiptUserIds: null,
            linkPreviewsCount: 0,
            skeletonCount: 0,
            isExpanded: false,
            isInVoiceCall: null,
            currentVoiceChannelId: null);

        Assert.True(fp.Length < 256, $"Expected compact fingerprint, got {fp.Length} chars.");
    }

    [Fact]
    public void ComputeMessageDataVersionHash_ChangesWhenContentReactionsOrEditsChange()
    {
        var msg = new ChatMessage { Id = "m1", Content = "hello" };
        int h1 = Spokes_Server.Components.Pages.Chat.Chat.ComputeMessageDataVersionHash(msg, null);
        int h1Repeat = Spokes_Server.Components.Pages.Chat.Chat.ComputeMessageDataVersionHash(msg, null);
        Assert.Equal(h1, h1Repeat);

        int hDec = Spokes_Server.Components.Pages.Chat.Chat.ComputeMessageDataVersionHash(msg, "decrypted");
        Assert.NotEqual(h1, hDec);

        msg.Reactions.Add("👍:u1");
        int hReact = Spokes_Server.Components.Pages.Chat.Chat.ComputeMessageDataVersionHash(msg, null);
        Assert.NotEqual(h1, hReact);

        msg.EditedAt = DateTime.UtcNow;
        int hEdit = Spokes_Server.Components.Pages.Chat.Chat.ComputeMessageDataVersionHash(msg, null);
        Assert.NotEqual(hReact, hEdit);
    }

    [Fact]
    public void MessageBubble_DoesNotExposeLargeStringWireParameters()
    {
        // Regression guard: Blazor Server's RenderBatchWriter serializes EVERY string component
        // parameter over SignalR into RenderBatch.Strings. Keep these non-string.
        var type = typeof(MessageBubble);
        Assert.Null(type.GetProperty("DataFingerprint"));
        Assert.Null(type.GetProperty("DecryptedContent"));
        Assert.Null(type.GetProperty("DecryptedReplyContent"));
        Assert.Equal(typeof(int), type.GetProperty(nameof(MessageBubble.DataVersionHash))?.PropertyType);
        Assert.Equal(typeof(IReadOnlyDictionary<string, string>), type.GetProperty(nameof(MessageBubble.DecryptedContents))?.PropertyType);
    }
}
