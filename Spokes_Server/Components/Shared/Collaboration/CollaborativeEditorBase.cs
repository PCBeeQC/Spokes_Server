using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Collaboration;
using Spokes_Server.Core.Services.Communication.Presence;

namespace Spokes_Server.Components.Shared.Collaboration;

/// <summary>
/// Non-generic context cascaded by <see cref="CollaborativeEditorBase{T}"/> so child
/// <see cref="CollabField"/> and <see cref="CollaboratorPresenceBar"/> components can render
/// per-field focus soft-locks, live collaborator avatars, save status, and Undo/Redo controls
/// with minimal boilerplate.
/// </summary>
public sealed class CollaborativeEditorContext
{
    public string SessionKey { get; internal set; } = string.Empty;
    public string LocalCircuitId { get; internal set; } = string.Empty;
    public CollaborativeSaveMode SaveMode { get; internal set; } = CollaborativeSaveMode.AutoSave;
    public CollaborativeSaveState SaveState { get; internal set; } = CollaborativeSaveState.Idle;
    public bool IsPersisted { get; internal set; }
    public bool HasUnsavedChanges { get; internal set; }
    public bool IsReadOnly { get; internal set; }
    public bool IsDeleted { get; internal set; }
    public string? ReadOnlyOverrideReason { get; internal set; }
    public IReadOnlyList<CollaboratorInfo> Participants { get; internal set; } = [];
    public IReadOnlyDictionary<string, FieldFocusLock> FieldLocks { get; internal set; } = new Dictionary<string, FieldFocusLock>();

    public Func<string, bool>? AcquireFocus { get; internal set; }
    public Action<string>? ReleaseFocus { get; internal set; }
    public Action<string>? TouchFocus { get; internal set; }
    public Func<Task>? UndoAsync { get; internal set; }
    public Func<Task>? RedoAsync { get; internal set; }
    public Func<bool>? CanUndo { get; internal set; }
    public Func<bool>? CanRedo { get; internal set; }
    public Func<string?>? NextUndoLabel { get; internal set; }
    public Func<string?>? NextRedoLabel { get; internal set; }

    public event Action? OnChanged;

    internal void NotifyChanged()
    {
        var handlers = OnChanged;
        if (handlers == null) return;
        foreach (var h in handlers.GetInvocationList())
        {
            try { ((Action)h)(); } catch { }
        }
    }

    public FieldFocusLock? GetRemoteLock(string? fieldKey)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return null;
        if (FieldLocks.TryGetValue(fieldKey, out var fl) &&
            !string.Equals(fl.CircuitId, LocalCircuitId, StringComparison.Ordinal))
        {
            return fl;
        }
        return null;
    }

    public bool IsLockedByOther(string? fieldKey) => GetRemoteLock(fieldKey) != null;
}

/// <summary>
/// Reusable Blazor base component for real-time collaborative editors across
/// <c>Spokes_Server</c> and add-on modules. Handles session join/leave, live remote
/// state synchronization, per-field soft-locking, per-user Undo/Redo, keyboard shortcuts,
/// and circuit teardown cleanup.
/// </summary>
public abstract class CollaborativeEditorBase<T> : SpokesComponentBase where T : class, IDataEntity
{
    [Inject] protected CollaborativeSessionService CollabSessions { get; set; } = default!;
    [Inject] protected SpokesUndoService UndoService { get; set; } = default!;
    [Inject] protected UserCircuitContext CircuitContext { get; set; } = default!;
    [Inject] protected IJSRuntime CollabJs { get; set; } = default!;

    protected CollaborativeSessionHandle<T>? CollabSession { get; private set; }
    protected CollaborativeEditorContext CollabContext { get; } = new();
    protected T WorkingEntity { get; set; } = default!;

    private readonly List<CollaborativeTextBinding> _textBindings = [];
    private DotNetObjectReference<CollaborativeEditorBase<T>>? _shortcutRef;
    private string? _shortcutScopeId;
    private long _lastAppliedDocumentVersion = -1;
    private bool _lastIsDeleted;
    private bool _lastIsReadOnlyOverride;

    protected string LocalCircuitId => CircuitContext.CircuitInstanceId;
    protected string UndoScopeKey => CollabSession?.SessionKey ?? typeof(T).Name;

    protected void JoinCollaborativeSession(
        string entityId,
        Func<T> initialEntityFactory,
        Action<T, string?, string?> persistAction,
        Employee? currentUser,
        bool isReadOnly = false,
        bool isPersisted = true,
        CollaborativeSaveMode saveMode = CollaborativeSaveMode.AutoSave)
    {
        LeaveCollaborativeSession();

        var employeeId = currentUser?.Id ?? "anonymous";
        var displayName = !string.IsNullOrWhiteSpace(currentUser?.FullName)
            ? currentUser.FullName
            : (currentUser?.Email ?? "User");

        var handle = CollabSessions.JoinOrCreate(
            entityId,
            initialEntityFactory,
            persistAction,
            LocalCircuitId,
            employeeId,
            displayName,
            currentUser?.ProfileColor,
            isReadOnly: isReadOnly,
            isPersisted: isPersisted,
            saveMode: saveMode);

        CollabSession = handle;
        WorkingEntity = handle.GetWorkingCopyClone();

        CollabContext.SessionKey = handle.SessionKey;
        CollabContext.LocalCircuitId = LocalCircuitId;
        CollabContext.SaveMode = saveMode;
        CollabContext.IsReadOnly = isReadOnly;
        CollabContext.AcquireFocus = fk => CollabSession?.AcquireFieldFocus(fk) ?? false;
        CollabContext.ReleaseFocus = fk => CollabSession?.ReleaseFieldFocus(fk);
        CollabContext.TouchFocus = fk => CollabSession?.TouchFieldFocus(fk);
        CollabContext.UndoAsync = ExecuteUndoAsync;
        CollabContext.RedoAsync = ExecuteRedoAsync;
        CollabContext.CanUndo = () => UndoService.CanUndoScope(UndoScopeKey);
        CollabContext.CanRedo = () => UndoService.CanRedoScope(UndoScopeKey);
        CollabContext.NextUndoLabel = () => UndoService.GetNextUndoDescription(UndoScopeKey);
        CollabContext.NextRedoLabel = () => UndoService.GetNextRedoDescription(UndoScopeKey);

        var initialSnapshot = handle.GetSnapshot();
        _lastAppliedDocumentVersion = initialSnapshot.DocumentVersion;
        _lastIsDeleted = initialSnapshot.IsDeleted;
        _lastIsReadOnlyOverride = initialSnapshot.IsReadOnlyOverride;
        ApplySnapshotToContext(initialSnapshot);

        handle.OnStateChanged += HandleSessionStateChanged;
        handle.OnExternalSaved += HandleExternalEntitySaved;
        UndoService.OnScopeStateChanged += HandleUndoScopeStateChanged;
    }

    protected CollaborativeTextBinding CreateTextBinding(
        string fieldKey,
        Func<T, string?> getter,
        Action<T, string> setter)
    {
        if (CollabSession == null)
            throw new InvalidOperationException("JoinCollaborativeSession must be called before CreateTextBinding.");

        var binding = CollaborativeTextBinding.Create(CollabSession, fieldKey, getter, setter);
        _textBindings.Add(binding);
        return binding;
    }

    protected bool MutateSession(
        Action<T> mutator,
        string? undoDescription = null,
        Action<T>? inverseMutator = null,
        bool persistImmediately = false,
        bool allowWhenReadOnlyOverride = false)
    {
        if (CollabSession == null) return false;

        var ok = CollabSession.Mutate(mutator, persistImmediately, allowWhenReadOnlyOverride);
        if (!ok) return false;

        WorkingEntity = CollabSession.GetWorkingCopyClone();
        _lastAppliedDocumentVersion = CollabSession.GetSnapshot().DocumentVersion;
        OnLocalWorkingEntityUpdated();

        if (!string.IsNullOrWhiteSpace(undoDescription) && inverseMutator != null)
        {
            var scope = UndoScopeKey;
            UndoService.Record(
                undoDescription,
                () =>
                {
                    if (CollabSession != null && CollabSession.Mutate(inverseMutator, persistImmediately: true))
                    {
                        WorkingEntity = CollabSession.GetWorkingCopyClone();
                        _lastAppliedDocumentVersion = CollabSession.GetSnapshot().DocumentVersion;
                        OnRemoteOrUndoWorkingEntityUpdated();
                    }
                    return Task.CompletedTask;
                },
                () =>
                {
                    if (CollabSession != null && CollabSession.Mutate(mutator, persistImmediately: true))
                    {
                        WorkingEntity = CollabSession.GetWorkingCopyClone();
                        _lastAppliedDocumentVersion = CollabSession.GetSnapshot().DocumentVersion;
                        OnRemoteOrUndoWorkingEntityUpdated();
                    }
                    return Task.CompletedTask;
                },
                scopeKey: scope);
        }

        return true;
    }

    protected void UpdateSessionReadOnly(bool isReadOnly)
    {
        CollabContext.IsReadOnly = isReadOnly;
        CollabSession?.SetReadOnly(isReadOnly);
    }

    protected void UpdateSessionSaveMode(CollaborativeSaveMode saveMode)
    {
        CollabContext.SaveMode = saveMode;
        CollabSession?.SetSaveMode(saveMode);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await base.OnAfterRenderAsync(firstRender);
        if (firstRender && CollabSession != null && !IsDisposed)
        {
            try
            {
                _shortcutScopeId = $"collab-undo-{Guid.NewGuid():N}";
                _shortcutRef = DotNetObjectReference.Create(this);
                await CollabJs.InvokeVoidAsync("window.spokesCollab.registerUndoShortcuts", _shortcutScopeId, _shortcutRef);
            }
            catch
            {
                // Non-fatal if JS bridge isn't available (e.g. unit test / bUnit).
            }
        }
    }

    [JSInvokable]
    public async Task OnShortcutUndoAsync() => await ExecuteUndoAsync();

    [JSInvokable]
    public async Task OnShortcutRedoAsync() => await ExecuteRedoAsync();

    protected async Task ExecuteUndoAsync()
    {
        if (CollabContext.IsReadOnly || CollabContext.IsDeleted) return;
        await UndoService.UndoAsync(UndoScopeKey);
        await SafeInvokeAsync(() => { });
    }

    protected async Task ExecuteRedoAsync()
    {
        if (CollabContext.IsReadOnly || CollabContext.IsDeleted) return;
        await UndoService.RedoAsync(UndoScopeKey);
        await SafeInvokeAsync(() => { });
    }

    /// <summary>
    /// Hook for subclasses to synchronize derived local fields or stable table row references
    /// immediately after a local <see cref="MutateSession"/> succeeds.
    /// </summary>
    protected virtual void OnLocalWorkingEntityUpdated() { }

    /// <summary>
    /// Hook for subclasses to synchronize derived local fields (e.g. computed totals or helper refs)
    /// whenever <see cref="WorkingEntity"/> is updated by a remote collaborator or Undo/Redo.
    /// </summary>
    protected virtual void OnRemoteOrUndoWorkingEntityUpdated() { }

    /// <summary>
    /// Hook for subclasses to reload or downgrade to read-only when the entity is saved outside
    /// the collaborative session (e.g. status changed from Draft to Final in the viewer).
    /// </summary>
    protected virtual Task OnExternalRepositorySaveAsync(EntityChangeEvent evt) => Task.CompletedTask;

    private void HandleSessionStateChanged(CollaborativeStateUpdate update)
    {
        if (IsDisposed || CollabSession == null) return;

        // Dispatch onto the Blazor sync context WITHOUT automatically calling StateHasChanged()
        // on the entire parent editor. Pure focus/lock, participant, or save-status broadcasts only
        // notify CollabContext (re-rendering CollaboratorPresenceBar and the specific affected
        // CollabField(s)) so active user inputs NEVER lose DOM focus.
        _ = InvokeAsync(() =>
        {
            if (IsDisposed || CollabSession == null) return;

            bool isRemoteChange = !string.Equals(update.OriginCircuitId, LocalCircuitId, StringComparison.Ordinal);
            bool versionChanged = update.DocumentVersion != _lastAppliedDocumentVersion;
            bool lifecycleFlagsChanged = update.IsDeleted != _lastIsDeleted || update.IsReadOnlyOverride != _lastIsReadOnlyOverride;
            bool handledDirectlyByTextBinding = !string.IsNullOrEmpty(update.TextOpFieldKey)
                && !CollabContext.IsReadOnly
                && _textBindings.Any(b => string.Equals(b.FieldKey, update.TextOpFieldKey, StringComparison.Ordinal));

            _lastIsDeleted = update.IsDeleted;
            _lastIsReadOnlyOverride = update.IsReadOnlyOverride;

            ApplySnapshotToContext(update);

            if (versionChanged)
            {
                _lastAppliedDocumentVersion = update.DocumentVersion;
            }

            if (lifecycleFlagsChanged)
            {
                StateHasChanged();
                return;
            }

            if (isRemoteChange && versionChanged && !handledDirectlyByTextBinding)
            {
                WorkingEntity = CollabSession.GetWorkingCopyClone();
                OnRemoteOrUndoWorkingEntityUpdated();
                StateHasChanged();
            }
        });
    }

    private void HandleExternalEntitySaved(EntityChangeEvent evt)
    {
        if (IsDisposed) return;
        _ = SafeInvokeAsync(() => OnExternalRepositorySaveAsync(evt));
    }

    private void HandleUndoScopeStateChanged(string scopeKey)
    {
        if (IsDisposed || !string.Equals(scopeKey, UndoScopeKey, StringComparison.Ordinal)) return;
        CollabContext.NotifyChanged();
        _ = SafeInvokeAsync(() => { });
    }

    private void ApplySnapshotToContext(CollaborativeStateUpdate snapshot)
    {
        CollabContext.SaveState = snapshot.SaveState;
        CollabContext.IsPersisted = snapshot.IsPersisted;
        CollabContext.HasUnsavedChanges = snapshot.HasUnsavedChanges;
        CollabContext.IsDeleted = snapshot.IsDeleted;
        CollabContext.ReadOnlyOverrideReason = snapshot.ReadOnlyOverrideReason;
        CollabContext.Participants = snapshot.Participants;
        CollabContext.FieldLocks = snapshot.FieldLocks;
        if (snapshot.IsReadOnlyOverride || snapshot.IsDeleted)
        {
            CollabContext.IsReadOnly = true;
        }
        CollabContext.NotifyChanged();
    }

    protected void LeaveCollaborativeSession()
    {
        foreach (var b in _textBindings)
        {
            b.Dispose();
        }
        _textBindings.Clear();

        if (CollabSession != null)
        {
            var scopeKey = CollabSession.SessionKey;
            CollabSession.OnStateChanged -= HandleSessionStateChanged;
            CollabSession.OnExternalSaved -= HandleExternalEntitySaved;
            UndoService.OnScopeStateChanged -= HandleUndoScopeStateChanged;
            UndoService.Clear(scopeKey);
            CollabSession.Dispose();
            CollabSession = null;
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(_shortcutScopeId))
        {
            try
            {
                await CollabJs.InvokeVoidAsync("window.spokesCollab.unregisterUndoShortcuts", _shortcutScopeId);
            }
            catch
            {
                // Ignore circuit teardown disconnects.
            }
            _shortcutScopeId = null;
        }

        _shortcutRef?.Dispose();
        _shortcutRef = null;

        LeaveCollaborativeSession();
        await base.DisposeAsync();
    }
}
