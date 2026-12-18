using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Spokes_Server.Core.Services.Collaboration;

public sealed record UndoRedoCommand(
    string Description,
    Func<Task> UndoAsync,
    Func<Task> RedoAsync);

/// <summary>
/// Generalized per-circuit Undo/Redo command stack (Ctrl+Z / Ctrl+Shift+Z) scoped by optional
/// document/session key so multiple collaborative dialogs, pages, and Boards can maintain
/// independent per-user undo histories without reverting collaborators' concurrent edits.
/// </summary>
public sealed class SpokesUndoService
{
    public const string DefaultScopeKey = "default";
    private const int MaxDepth = 50;

    private sealed class ScopeStacks
    {
        public LinkedList<UndoRedoCommand> Undo { get; } = new();
        public Stack<UndoRedoCommand> Redo { get; } = new();
    }

    private readonly Dictionary<string, ScopeStacks> _scopes = new(StringComparer.Ordinal);

    private ScopeStacks GetScope(string? scopeKey)
    {
        var key = string.IsNullOrWhiteSpace(scopeKey) ? DefaultScopeKey : scopeKey;
        if (!_scopes.TryGetValue(key, out var stacks))
        {
            stacks = new ScopeStacks();
            _scopes[key] = stacks;
        }
        return stacks;
    }

    private ScopeStacks? TryGetScope(string? scopeKey)
    {
        var key = string.IsNullOrWhiteSpace(scopeKey) ? DefaultScopeKey : scopeKey;
        return _scopes.TryGetValue(key, out var stacks) ? stacks : null;
    }

    public bool CanUndo => CanUndoScope(DefaultScopeKey);
    public bool CanRedo => CanRedoScope(DefaultScopeKey);
    public string? NextUndoDescription => GetNextUndoDescription(DefaultScopeKey);
    public string? NextRedoDescription => GetNextRedoDescription(DefaultScopeKey);

    public bool CanUndoScope(string? scopeKey) => TryGetScope(scopeKey)?.Undo.Count > 0;
    public bool CanRedoScope(string? scopeKey) => TryGetScope(scopeKey)?.Redo.Count > 0;
    public string? GetNextUndoDescription(string? scopeKey) => TryGetScope(scopeKey)?.Undo.Last?.Value.Description;
    public string? GetNextRedoDescription(string? scopeKey)
    {
        var scope = TryGetScope(scopeKey);
        return scope != null && scope.Redo.Count > 0 ? scope.Redo.Peek().Description : null;
    }

    public event Action? OnStateChanged;
    public event Action<string>? OnScopeStateChanged;

    public void Record(string description, Func<Task> undoAsync, Func<Task> redoAsync, string? scopeKey = null)
    {
        var key = string.IsNullOrWhiteSpace(scopeKey) ? DefaultScopeKey : scopeKey;
        var stacks = GetScope(key);
        stacks.Undo.AddLast(new UndoRedoCommand(description, undoAsync, redoAsync));
        while (stacks.Undo.Count > MaxDepth)
        {
            stacks.Undo.RemoveFirst();
        }
        stacks.Redo.Clear();
        NotifyChanged(key);
    }

    public async Task<string?> UndoAsync(string? scopeKey = null)
    {
        var key = string.IsNullOrWhiteSpace(scopeKey) ? DefaultScopeKey : scopeKey;
        var stacks = TryGetScope(key);
        if (stacks?.Undo.Last == null) return null;

        var cmd = stacks.Undo.Last.Value;
        stacks.Undo.RemoveLast();
        await cmd.UndoAsync();
        stacks.Redo.Push(cmd);
        NotifyChanged(key);
        return cmd.Description;
    }

    public async Task<string?> RedoAsync(string? scopeKey = null)
    {
        var key = string.IsNullOrWhiteSpace(scopeKey) ? DefaultScopeKey : scopeKey;
        var stacks = TryGetScope(key);
        if (stacks == null || stacks.Redo.Count == 0) return null;

        var cmd = stacks.Redo.Pop();
        await cmd.RedoAsync();
        stacks.Undo.AddLast(cmd);
        NotifyChanged(key);
        return cmd.Description;
    }

    public void Clear(string? scopeKey = null)
    {
        var key = string.IsNullOrWhiteSpace(scopeKey) ? DefaultScopeKey : scopeKey;
        if (_scopes.Remove(key))
        {
            NotifyChanged(key);
        }
    }

    public void ClearAll()
    {
        if (_scopes.Count == 0) return;
        var keys = new List<string>(_scopes.Keys);
        _scopes.Clear();
        foreach (var key in keys)
        {
            OnScopeStateChanged?.Invoke(key);
        }
        OnStateChanged?.Invoke();
    }

    private void NotifyChanged(string scopeKey)
    {
        OnScopeStateChanged?.Invoke(scopeKey);
        OnStateChanged?.Invoke();
    }
}
