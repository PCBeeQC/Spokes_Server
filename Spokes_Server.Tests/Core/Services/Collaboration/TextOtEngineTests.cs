using Spokes_Server.Core.Services.Collaboration;

namespace Spokes_Server.Tests.Core.Services.Collaboration;

public sealed class TextOtEngineTests
{
    [Fact]
    public void Transform_ConcurrentInsertsAtDifferentPositions_ConvergeToIdenticalDocument()
    {
        const string initial = "Hello world";
        var opA = new TextEditOp(0, 0, ">>> ", 0, "circuit-A");
        var opB = new TextEditOp(initial.Length, 0, "!", 0, "circuit-B");

        // Order 1: A then B'
        var doc1 = TextOtEngine.Apply(initial, opA);
        var bAfterA = TextOtEngine.Transform(opB, opA);
        doc1 = TextOtEngine.Apply(doc1, bAfterA);

        // Order 2: B then A'
        var doc2 = TextOtEngine.Apply(initial, opB);
        var aAfterB = TextOtEngine.Transform(opA, opB);
        doc2 = TextOtEngine.Apply(doc2, aAfterB);

        Assert.Equal(">>> Hello world!", doc1);
        Assert.Equal(doc1, doc2);
    }

    [Fact]
    public void Transform_ConcurrentInsertsAtExactSamePosition_BreakTieDeterministically()
    {
        const string initial = "Scope:";
        var opA = new TextEditOp(6, 0, " Alpha", 0, "circuit-A");
        var opB = new TextEditOp(6, 0, " Beta", 0, "circuit-B");

        var doc1 = TextOtEngine.Apply(TextOtEngine.Apply(initial, opA), TextOtEngine.Transform(opB, opA));
        var doc2 = TextOtEngine.Apply(TextOtEngine.Apply(initial, opB), TextOtEngine.Transform(opA, opB));

        Assert.Equal("Scope: Alpha Beta", doc1);
        Assert.Equal(doc1, doc2);
    }

    [Fact]
    public void Transform_OverlappingDeletes_ConvergeWithoutThrowingOrDuplicatingDelete()
    {
        const string initial = "0123456789";
        var opA = new TextEditOp(2, 4, "", 0, "circuit-A"); // deletes "2345"
        var opB = new TextEditOp(4, 4, "", 0, "circuit-B"); // deletes "4567"

        var doc1 = TextOtEngine.Apply(TextOtEngine.Apply(initial, opA), TextOtEngine.Transform(opB, opA));
        var doc2 = TextOtEngine.Apply(TextOtEngine.Apply(initial, opB), TextOtEngine.Transform(opA, opB));

        Assert.Equal("0189", doc1);
        Assert.Equal(doc1, doc2);
    }

    [Fact]
    public void TextOtChannel_RebasesStaleConcurrentClientOps()
    {
        var channel = new TextOtChannel("Line 1\nLine 2");

        // Both Alex and Sophie start at version 0.
        // Alex inserts " (updated)" after "Line 1" (pos 6).
        var alexOp = channel.ApplyIncoming(new TextEditOp(6, 0, " (updated)", 0, "circuit-alex"));
        Assert.Equal(1, channel.Version);
        Assert.Equal("Line 1 (updated)\nLine 2", channel.Text);

        // Sophie (still at version 0) appends " - done" at the end (original pos 13).
        var sophieOp = channel.ApplyIncoming(new TextEditOp(13, 0, " - done", 0, "circuit-sophie"));
        Assert.Equal(2, channel.Version);
        Assert.Equal("Line 1 (updated)\nLine 2 - done", channel.Text);
        Assert.Equal(23, sophieOp.Position);
    }

    [Theory]
    [InlineData(5, 2, 0, "ABC", 8)]   // insert before cursor shifts right
    [InlineData(2, 5, 0, "ABC", 2)]   // insert after cursor leaves cursor intact
    [InlineData(10, 2, 3, "", 7)]     // delete before cursor shifts left
    [InlineData(4, 2, 5, "XY", 4)]    // cursor inside deleted span clamps to end of replacement
    public void TransformCursor_PreservesExpectedCaretPosition(
        int cursor, int opPos, int opDel, string opIns, int expected)
    {
        var op = new TextEditOp(opPos, opDel, opIns, 0, "circuit-remote");
        Assert.Equal(expected, TextOtEngine.TransformCursor(cursor, op));
    }
}
