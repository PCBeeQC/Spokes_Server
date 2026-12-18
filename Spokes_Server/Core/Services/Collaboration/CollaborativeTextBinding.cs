using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Services.Collaboration;

/// <summary>
/// Type-erased strongly-backed binding connecting any rich-text or Markdown editor component
/// (<c>MarkdownEditor</c>, <c>SpokesRichTextEditor</c>) to a <see cref="CollaborativeSessionHandle{T}"/>
/// OT text channel and live remote cursor stream without reflection or stringly-typed property access.
/// </summary>
public sealed class CollaborativeTextBinding : IDisposable
{
    private readonly Func<(string Text, long Version)> _getChannel;
    private readonly Func<TextEditOp, CollaborativeTextUpdate?> _applyOp;
    private readonly Func<string, bool, CollaborativeTextUpdate?> _replaceText;
    private readonly Func<IReadOnlyList<TextCursorPosition>> _getCursors;
    private readonly Action<int, int> _updateCursor;
    private readonly Action _clearCursor;
    private readonly Action<Action<CollaborativeTextUpdate>> _subscribeText;
    private readonly Action<Action<CollaborativeTextUpdate>> _unsubscribeText;
    private readonly Action<Action<CollaborativeCursorUpdate>> _subscribeCursors;
    private readonly Action<Action<CollaborativeCursorUpdate>> _unsubscribeCursors;
    private readonly Action<string> _acquireFocus;
    private readonly Action<string> _releaseFocus;
    private Action<CollaborativeTextUpdate>? _localTextHandler;
    private Action<CollaborativeCursorUpdate>? _localCursorHandler;
    private bool _disposed;

    private CollaborativeTextBinding(
        string sessionKey,
        string fieldKey,
        string circuitId,
        Func<(string Text, long Version)> getChannel,
        Func<TextEditOp, CollaborativeTextUpdate?> applyOp,
        Func<string, bool, CollaborativeTextUpdate?> replaceText,
        Func<IReadOnlyList<TextCursorPosition>> getCursors,
        Action<int, int> updateCursor,
        Action clearCursor,
        Action<Action<CollaborativeTextUpdate>> subscribeText,
        Action<Action<CollaborativeTextUpdate>> unsubscribeText,
        Action<Action<CollaborativeCursorUpdate>> subscribeCursors,
        Action<Action<CollaborativeCursorUpdate>> unsubscribeCursors,
        Action<string> acquireFocus,
        Action<string> releaseFocus)
    {
        SessionKey = sessionKey;
        FieldKey = fieldKey;
        CircuitId = circuitId;
        _getChannel = getChannel;
        _applyOp = applyOp;
        _replaceText = replaceText;
        _getCursors = getCursors;
        _updateCursor = updateCursor;
        _clearCursor = clearCursor;
        _subscribeText = subscribeText;
        _unsubscribeText = unsubscribeText;
        _subscribeCursors = subscribeCursors;
        _unsubscribeCursors = unsubscribeCursors;
        _acquireFocus = acquireFocus;
        _releaseFocus = releaseFocus;
    }

    public string SessionKey { get; }
    public string FieldKey { get; }
    public string CircuitId { get; }

    public event Action<CollaborativeTextUpdate>? OnRemoteTextOp;
    public event Action<CollaborativeCursorUpdate>? OnRemoteCursorsChanged;

    public static CollaborativeTextBinding Create<T>(
        CollaborativeSessionHandle<T> handle,
        string fieldKey,
        Func<T, string?> getter,
        Action<T, string> setter)
        where T : class, IDataEntity
    {
        var binding = new CollaborativeTextBinding(
            handle.SessionKey,
            fieldKey,
            handle.CircuitId,
            () => handle.GetOrInitTextChannel(fieldKey, getter),
            op => handle.ApplyTextOp(fieldKey, op, getter, setter),
            (text, persistImmediately) => handle.ReplaceTextField(fieldKey, text, getter, setter, persistImmediately),
            () => handle.GetTextCursors(fieldKey),
            (start, end) => handle.UpdateTextCursor(fieldKey, start, end),
            () => handle.ClearTextCursor(fieldKey),
            h => handle.OnTextChanged += h,
            h => handle.OnTextChanged -= h,
            h => handle.OnCursorChanged += h,
            h => handle.OnCursorChanged -= h,
            fk => handle.AcquireFieldFocus(fk),
            fk => handle.ReleaseFieldFocus(fk));

        binding._localTextHandler = update =>
        {
            if (!string.Equals(update.FieldKey, fieldKey, StringComparison.Ordinal)) return;
            binding.OnRemoteTextOp?.Invoke(update);
        };
        binding._subscribeText(binding._localTextHandler);

        binding._localCursorHandler = update =>
        {
            if (!string.Equals(update.FieldKey, fieldKey, StringComparison.Ordinal)) return;
            binding.OnRemoteCursorsChanged?.Invoke(update);
        };
        binding._subscribeCursors(binding._localCursorHandler);

        return binding;
    }

    public (string Text, long Version) GetSnapshot() => _getChannel();

    public IReadOnlyList<TextCursorPosition> GetRemoteCursors() =>
        _disposed
            ? []
            : _getCursors()
                .Where(c => !string.Equals(c.CircuitId, CircuitId, StringComparison.Ordinal))
                .ToList();

    public CollaborativeTextUpdate? ApplyLocalOp(int position, int deleteCount, string insertText, long baseVersion) =>
        _disposed
            ? null
            : _applyOp(new TextEditOp(position, deleteCount, insertText ?? string.Empty, baseVersion, CircuitId));

    public CollaborativeTextUpdate? ReplaceAll(string newText, bool persistImmediately = false) =>
        _disposed ? null : _replaceText(newText ?? string.Empty, persistImmediately);

    public void UpdateLocalCursor(int selectionStart, int selectionEnd)
    {
        if (!_disposed) _updateCursor(selectionStart, selectionEnd);
    }

    public void ClearLocalCursor()
    {
        if (!_disposed) _clearCursor();
    }

    public void NotifyFocused()
    {
        if (!_disposed) _acquireFocus(FieldKey);
    }

    public void NotifyBlurred()
    {
        if (!_disposed)
        {
            _clearCursor();
            _releaseFocus(FieldKey);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clearCursor();
        if (_localTextHandler != null)
        {
            _unsubscribeText(_localTextHandler);
            _localTextHandler = null;
        }
        if (_localCursorHandler != null)
        {
            _unsubscribeCursors(_localCursorHandler);
            _localCursorHandler = null;
        }
    }
}
