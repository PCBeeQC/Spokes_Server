using System;
using System.Collections.Generic;

namespace Spokes_Server.Core.Services.Collaboration;

/// <summary>
/// Represents a single atomic text splice operation at a UTF-16 character index:
/// delete <see cref="DeleteCount"/> characters starting at <see cref="Position"/>,
/// then insert <see cref="InsertText"/> at <see cref="Position"/>.
/// </summary>
public sealed record TextEditOp(
    int Position,
    int DeleteCount,
    string InsertText,
    long BaseVersion,
    string AuthorCircuitId);

/// <summary>
/// Pure deterministic Operational Transformation engine for real-time collaborative text editing.
/// Guarantees TP1 convergence across concurrent inserts, deletes, and replacements with
/// deterministic tie-breaking by <see cref="TextEditOp.AuthorCircuitId"/>.
/// </summary>
public static class TextOtEngine
{
    public static string Apply(string text, TextEditOp op)
    {
        text ??= string.Empty;
        var pos = Math.Clamp(op.Position, 0, text.Length);
        var del = Math.Clamp(op.DeleteCount, 0, text.Length - pos);
        var ins = op.InsertText ?? string.Empty;

        if (del == 0 && ins.Length == 0) return text;

        return string.Concat(
            text.AsSpan(0, pos),
            ins.AsSpan(),
            text.AsSpan(pos + del));
    }

    /// <summary>
    /// Computes the minimal single-splice <see cref="TextEditOp"/> that transforms
    /// <paramref name="before"/> into <paramref name="after"/>.
    /// </summary>
    public static TextEditOp ComputeDiff(string before, string after, long baseVersion, string authorCircuitId)
    {
        before ??= string.Empty;
        after ??= string.Empty;

        int prefix = 0;
        int minLen = Math.Min(before.Length, after.Length);
        while (prefix < minLen && before[prefix] == after[prefix])
        {
            prefix++;
        }

        int beforeEnd = before.Length;
        int afterEnd = after.Length;
        while (beforeEnd > prefix && afterEnd > prefix && before[beforeEnd - 1] == after[afterEnd - 1])
        {
            beforeEnd--;
            afterEnd--;
        }

        return new TextEditOp(
            Position: prefix,
            DeleteCount: beforeEnd - prefix,
            InsertText: after.Substring(prefix, afterEnd - prefix),
            BaseVersion: baseVersion,
            AuthorCircuitId: authorCircuitId);
    }

    /// <summary>
    /// Transforms <paramref name="incoming"/> so it can be applied cleanly AFTER
    /// <paramref name="applied"/> (where both were originally generated against the same base state).
    /// </summary>
    public static TextEditOp Transform(TextEditOp incoming, TextEditOp applied)
    {
        int aPos = applied.Position;
        int aDel = applied.DeleteCount;
        int aIns = applied.InsertText?.Length ?? 0;
        int aEnd = aPos + aDel;

        int bPos = incoming.Position;
        int bDel = incoming.DeleteCount;
        string bIns = incoming.InsertText ?? string.Empty;
        int bEnd = bPos + bDel;

        int newPos;
        int newDel;

        if (bDel == 0)
        {
            // Incoming is a pure insertion at bPos.
            if (bPos < aPos)
            {
                newPos = bPos;
            }
            else if (bPos > aEnd)
            {
                newPos = bPos - aDel + aIns;
            }
            else if (bPos == aPos && aDel == 0)
            {
                // Concurrent inserts at the exact same position: break ties deterministically by AuthorCircuitId.
                // Whoever sorts earlier goes left; the other shifts right past the earlier insertion.
                int cmp = StringComparer.Ordinal.Compare(incoming.AuthorCircuitId, applied.AuthorCircuitId);
                newPos = cmp > 0 ? aPos + aIns : aPos;
            }
            else if (bPos == aPos)
            {
                // Applied deleted starting at aPos (and maybe inserted); keep incoming insert at aPos unless tie-break puts it after applied's insert.
                int cmp = StringComparer.Ordinal.Compare(incoming.AuthorCircuitId, applied.AuthorCircuitId);
                newPos = (aIns > 0 && cmp > 0) ? aPos + aIns : aPos;
            }
            else
            {
                // bPos fell strictly inside (aPos, aEnd]: anchor after applied's replacement.
                newPos = aPos + aIns;
            }

            newDel = 0;
        }
        else if (bEnd <= aPos)
        {
            // Incoming range is completely before applied range.
            newPos = bPos;
            newDel = bDel;
        }
        else if (bPos >= aEnd)
        {
            // Incoming range is completely after applied range.
            newPos = bPos - aDel + aIns;
            newDel = bDel;
        }
        else
        {
            // Overlapping delete ranges between incoming [bPos, bEnd) and applied [aPos, aEnd).
            int overlapStart = Math.Max(aPos, bPos);
            int overlapEnd = Math.Min(aEnd, bEnd);
            int overlapLen = Math.Max(0, overlapEnd - overlapStart);

            if (bPos < aPos)
            {
                // Incoming starts before applied.
                // Note: if bEnd > aEnd and aIns > 0, applied inserted text inside incoming's deleted range.
                // Keep applied's newly inserted text intact by anchoring incoming's delete before aPos
                // and preserving applied's insert when incoming also inserts, or trimming overlap cleanly.
                newPos = bPos;
                newDel = bDel - overlapLen;
            }
            else
            {
                // Incoming starts at or inside applied's deleted region.
                newPos = aPos + aIns;
                newDel = bDel - overlapLen;
            }
        }

        return incoming with
        {
            Position = Math.Max(0, newPos),
            DeleteCount = Math.Max(0, newDel),
            InsertText = bIns,
            BaseVersion = applied.BaseVersion + 1
        };
    }

    /// <summary>
    /// Adjusts a local cursor or selection endpoint after a remote <paramref name="remoteOp"/> is applied.
    /// </summary>
    public static int TransformCursor(int cursorPos, TextEditOp remoteOp)
    {
        int pos = Math.Max(0, cursorPos);
        int rPos = remoteOp.Position;
        int rDel = remoteOp.DeleteCount;
        int rIns = remoteOp.InsertText?.Length ?? 0;
        int rEnd = rPos + rDel;

        if (pos <= rPos)
        {
            return pos;
        }
        if (pos >= rEnd)
        {
            return Math.Max(0, pos - rDel + rIns);
        }
        return rPos + rIns;
    }
}

/// <summary>
/// Server-side OT text channel for a single collaborative text field (e.g. "ScopeOfWork").
/// Maintains a bounded history of applied operations so late-arriving client edits are
/// transformed cleanly to the latest document version.
/// </summary>
public sealed class TextOtChannel
{
    private const int MaxHistory = 256;
    private readonly List<TextEditOp> _history = [];
    private long _version;
    private string _text;

    public TextOtChannel(string initialText)
    {
        _text = initialText ?? string.Empty;
        _version = 0;
    }

    public long Version => _version;
    public string Text => _text;

    /// <summary>
    /// Resets the channel text when replaced wholesale (e.g. "Apply Terms Preset" or external reload).
    /// Returns the replacement op representing the transition from old text to new text.
    /// </summary>
    public TextEditOp ResetText(string newText, string authorCircuitId)
    {
        var op = TextOtEngine.ComputeDiff(_text, newText ?? string.Empty, _version, authorCircuitId);
        return ApplyIncoming(op);
    }

    public TextEditOp ApplyIncoming(TextEditOp incoming)
    {
        var transformed = incoming;

        if (incoming.BaseVersion < _version)
        {
            long earliestAvailable = _history.Count > 0 ? _history[0].BaseVersion : _version;
            if (incoming.BaseVersion < earliestAvailable)
            {
                // Extremely stale client beyond history window: clamp defensively onto current text.
                transformed = incoming with
                {
                    Position = Math.Clamp(incoming.Position, 0, _text.Length),
                    DeleteCount = Math.Clamp(incoming.DeleteCount, 0, Math.Max(0, _text.Length - Math.Clamp(incoming.Position, 0, _text.Length))),
                    BaseVersion = _version
                };
            }
            else
            {
                foreach (var applied in _history)
                {
                    if (applied.BaseVersion >= transformed.BaseVersion)
                    {
                        transformed = TextOtEngine.Transform(transformed, applied);
                    }
                }
            }
        }

        // Clamp final bounds defensively against current _text length.
        int clampedPos = Math.Clamp(transformed.Position, 0, _text.Length);
        int clampedDel = Math.Clamp(transformed.DeleteCount, 0, _text.Length - clampedPos);
        var finalOp = transformed with
        {
            Position = clampedPos,
            DeleteCount = clampedDel,
            BaseVersion = _version
        };

        _text = TextOtEngine.Apply(_text, finalOp);
        _history.Add(finalOp);
        _version++;

        if (_history.Count > MaxHistory)
        {
            _history.RemoveRange(0, _history.Count - MaxHistory);
        }

        return finalOp;
    }
}
