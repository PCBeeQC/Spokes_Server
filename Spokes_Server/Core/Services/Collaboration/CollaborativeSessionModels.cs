using System;
using System.Collections.Generic;

namespace Spokes_Server.Core.Services.Collaboration;

public enum CollaborativeSaveMode
{
    /// <summary>
    /// Google Docs-style continuous persistence: mutations debounce-save automatically
    /// and flush immediately on structural actions or when the last editor closes.
    /// </summary>
    AutoSave,

    /// <summary>
    /// Shared live editing buffer with explicit commit (used when unlocking Final quotes/invoices
    /// or editing GL-posted bills/invoices that require confirmation or double-entry validation).
    /// </summary>
    ExplicitCommit
}

public enum CollaborativeSaveState
{
    Idle,
    Saving,
    Saved,
    Unsaved,
    Error
}

public sealed record CollaboratorInfo(
    string CircuitId,
    string EmployeeId,
    string DisplayName,
    string AccentColor,
    bool IsReadOnly,
    DateTime JoinedAtUtc);

public sealed record FieldFocusLock(
    string FieldKey,
    string CircuitId,
    string EmployeeId,
    string DisplayName,
    string AccentColor,
    DateTime AcquiredAtUtc,
    DateTime LastActivityUtc);

public sealed record CollaborativeStateUpdate(
    string SessionKey,
    long DocumentVersion,
    string? OriginCircuitId,
    string? ActorEmployeeId,
    CollaborativeSaveState SaveState,
    bool IsPersisted,
    bool HasUnsavedChanges,
    bool IsReadOnlyOverride,
    string? ReadOnlyOverrideReason,
    bool IsDeleted,
    IReadOnlyList<CollaboratorInfo> Participants,
    IReadOnlyDictionary<string, FieldFocusLock> FieldLocks,
    string? TextOpFieldKey = null);

public sealed record CollaborativeTextUpdate(
    string SessionKey,
    string FieldKey,
    TextEditOp Operation,
    long NewVersion,
    string FullText,
    string OriginCircuitId,
    string? ActorEmployeeId);

public sealed record TextCursorPosition(
    string FieldKey,
    string CircuitId,
    string EmployeeId,
    string DisplayName,
    string AccentColor,
    int SelectionStart,
    int SelectionEnd,
    DateTime UpdatedAtUtc);

public sealed record CollaborativeCursorUpdate(
    string SessionKey,
    string FieldKey,
    string? OriginCircuitId,
    IReadOnlyList<TextCursorPosition> Cursors);
