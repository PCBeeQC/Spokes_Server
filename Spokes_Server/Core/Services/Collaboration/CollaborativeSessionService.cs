using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Core.Services.Collaboration;

/// <summary>
/// Singleton in-process real-time collaborative editing hub for Blazor Server.
/// Coordinates shared live document sessions across circuits with per-field soft locking
/// (60-second inactivity auto-release kept alive by typing heartbeats), character-level OT text channels,
/// debounced auto-save, persist-on-first-edit for new drafts, and instant disconnect cleanup.
/// </summary>
public sealed class CollaborativeSessionService : IDisposable
{
    public static readonly TimeSpan DefaultAutoSaveDebounce = TimeSpan.FromMilliseconds(600);
    public static readonly TimeSpan DefaultFieldLockIdleTimeout = TimeSpan.FromSeconds(60);

    private static readonly string[] CollaboratorPalette =
    [
        "#2563EB", // Royal Blue
        "#D97706", // Amber
        "#059669", // Emerald
        "#DB2777", // Pink
        "#7C3AED", // Violet
        "#0891B2", // Cyan
        "#DC2626", // Red
        "#4F46E5"  // Indigo
    ];

    private readonly EntityChangeBus _changeBus;
    private readonly ILogger<CollaborativeSessionService>? _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _autoSaveDebounce;
    private readonly TimeSpan _lockIdleTimeout;

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly Timer _lockSweepTimer;
    private bool _disposed;

    public CollaborativeSessionService(
        EntityChangeBus changeBus,
        ILogger<CollaborativeSessionService>? logger = null)
        : this(changeBus, DefaultAutoSaveDebounce, DefaultFieldLockIdleTimeout, () => DateTime.UtcNow, logger)
    {
    }

    internal CollaborativeSessionService(
        EntityChangeBus changeBus,
        TimeSpan autoSaveDebounce,
        TimeSpan lockIdleTimeout,
        Func<DateTime> utcNow,
        ILogger<CollaborativeSessionService>? logger = null)
    {
        _changeBus = changeBus ?? throw new ArgumentNullException(nameof(changeBus));
        _autoSaveDebounce = autoSaveDebounce;
        _lockIdleTimeout = lockIdleTimeout;
        _utcNow = utcNow;
        _logger = logger;

        _changeBus.OnChanged += HandleExternalEntityChange;
        _lockSweepTimer = new Timer(_ => SweepExpiredFieldLocks(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    public static string BuildSessionKey<T>(string entityId) where T : class, IDataEntity =>
        BuildSessionKey(typeof(T), entityId);

    public static string BuildSessionKey(Type entityType, string entityId) =>
        $"{entityType.Name}:{entityId}";

    public static string ResolveAccentColor(string employeeId, string? profileColor = null)
    {
        if (HexColorHelper.TryNormalizeHex(profileColor, out var normalized))
        {
            return normalized;
        }
        int hash = string.IsNullOrEmpty(employeeId) ? 0 : StringComparer.Ordinal.GetHashCode(employeeId);
        return CollaboratorPalette[(hash & 0x7FFFFFFF) % CollaboratorPalette.Length];
    }

    public CollaborativeSessionHandle<T> JoinOrCreate<T>(
        string entityId,
        Func<T> initialEntityFactory,
        Action<T, string?, string?> persistAction,
        string circuitId,
        string employeeId,
        string displayName,
        string? profileColor = null,
        bool isReadOnly = false,
        bool isPersisted = true,
        CollaborativeSaveMode saveMode = CollaborativeSaveMode.AutoSave)
        where T : class, IDataEntity
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(initialEntityFactory);
        ArgumentNullException.ThrowIfNull(persistAction);
        ArgumentException.ThrowIfNullOrWhiteSpace(circuitId);

        var sessionKey = BuildSessionKey<T>(entityId);
        Action<object, string?, string?> wrappedPersist = (obj, originCircuit, actorId) => persistAction((T)obj, originCircuit, actorId);
        var entry = _sessions.AddOrUpdate(
            sessionKey,
            _ => CreateSessionEntry(sessionKey, entityId, initialEntityFactory, isPersisted, saveMode),
            (_, existing) =>
            {
                if (existing.EntityType != typeof(T))
                {
                    return CreateSessionEntry(sessionKey, entityId, initialEntityFactory, isPersisted, saveMode);
                }
                lock (existing.Sync)
                {
                    if (isPersisted) existing.IsPersisted = true;
                }
                return existing;
            });

        var color = ResolveAccentColor(employeeId, profileColor);
        var participant = new CollaboratorInfo(circuitId, employeeId, displayName, color, isReadOnly, _utcNow());

        CollaborativeStateUpdate update;
        lock (entry.Sync)
        {
            entry.Participants[circuitId] = participant;
            entry.PersistDelegatesByCircuit[circuitId] = wrappedPersist;
            update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: employeeId);
        }

        entry.RaiseStateChanged(update);
        return new CollaborativeSessionHandle<T>(this, entry, circuitId, employeeId);
    }

    /// <summary>
    /// Called immediately by <see cref="PresenceCircuitHandler"/> when a browser WebSocket drops.
    /// Releases all field soft-locks held by the circuit so collaborators are never blocked.
    /// </summary>
    public void HandleCircuitConnectionDown(string? circuitId)
    {
        if (string.IsNullOrWhiteSpace(circuitId)) return;

        foreach (var entry in _sessions.Values)
        {
            CollaborativeStateUpdate? update = null;
            List<CollaborativeCursorUpdate>? cursorUpdates = null;
            lock (entry.Sync)
            {
                if (ReleaseLocksForCircuitLocked(entry, circuitId))
                {
                    update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: null);
                }
                cursorUpdates = ReleaseCursorsForCircuitLocked(entry, circuitId);
            }
            if (update != null) entry.RaiseStateChanged(update);
            RaiseCursorUpdates(entry, cursorUpdates);
        }
    }

    /// <summary>
    /// Called by <see cref="PresenceCircuitHandler.OnCircuitClosedAsync"/> when a Blazor circuit terminates.
    /// Removes the circuit from all active sessions, releases locks, and flushes pending auto-saves.
    /// </summary>
    public void HandleCircuitDisconnected(string? circuitId)
    {
        if (string.IsNullOrWhiteSpace(circuitId)) return;

        foreach (var kv in _sessions.ToArray())
        {
            LeaveInternal(kv.Value, circuitId);
        }
    }

    /// <summary>
    /// Flushes any pending debounced auto-save for a session immediately.
    /// </summary>
    public void FlushSession(string sessionKey)
    {
        if (_sessions.TryGetValue(sessionKey, out var entry))
        {
            PersistNow(entry, originCircuitId: null, actorEmployeeId: null);
        }
    }

    internal void Leave(SessionEntry entry, string circuitId) => LeaveInternal(entry, circuitId);

    private void LeaveInternal(SessionEntry entry, string circuitId)
    {
        bool shouldFlush = false;
        bool shouldRemoveSession = false;
        Action<object, string?, string?>? flushDelegate = null;
        string? leavingActorId = null;
        CollaborativeStateUpdate? update = null;
        List<CollaborativeCursorUpdate>? cursorUpdates = null;

        lock (entry.Sync)
        {
            bool hadParticipant = entry.Participants.TryGetValue(circuitId, out var leavingParticipant);
            bool isLastWritableLeaving = hadParticipant &&
                                         leavingParticipant != null &&
                                         !leavingParticipant.IsReadOnly &&
                                         entry.Participants.Values.Count(p => !p.IsReadOnly) == 1;
            leavingActorId = leavingParticipant?.EmployeeId;

            if (isLastWritableLeaving && entry.SaveMode == CollaborativeSaveMode.AutoSave && entry.HasPendingAutoSave)
            {
                shouldFlush = true;
                flushDelegate = entry.ResolveWritablePersistDelegateLocked(circuitId);
            }

            bool removedParticipant = entry.Participants.Remove(circuitId);
            entry.PersistDelegatesByCircuit.Remove(circuitId);

            bool releasedLocks = ReleaseLocksForCircuitLocked(entry, circuitId);
            cursorUpdates = ReleaseCursorsForCircuitLocked(entry, circuitId);

            if (!removedParticipant && !releasedLocks && (cursorUpdates == null || cursorUpdates.Count == 0))
            {
                return;
            }

            if (entry.Participants.Count == 0)
            {
                shouldRemoveSession = true;
            }
            else if (removedParticipant || releasedLocks)
            {
                update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: null);
            }
        }

        if (shouldFlush)
        {
            PersistNow(entry, originCircuitId: circuitId, actorEmployeeId: leavingActorId, explicitPersistDelegate: flushDelegate);
        }

        if (shouldRemoveSession)
        {
            lock (entry.Sync)
            {
                // Double-check no new participant joined while flushing.
                if (entry.Participants.Count == 0)
                {
                    entry.DisposeDebounceTimerLocked();
                    _sessions.TryRemove(new KeyValuePair<string, SessionEntry>(entry.SessionKey, entry));
                }
            }
        }
        else
        {
            if (update != null) entry.RaiseStateChanged(update);
            RaiseCursorUpdates(entry, cursorUpdates);
        }
    }

    internal bool ApplyMutation<T>(
        SessionEntry entry,
        string circuitId,
        string employeeId,
        Func<T, bool> mutator,
        bool persistImmediately = false,
        bool allowWhenReadOnlyOverride = false)
        where T : class, IDataEntity
    {
        CollaborativeStateUpdate? update = null;
        bool needsImmediatePersist = false;
        bool needsDebouncedPersist = false;

        lock (entry.Sync)
        {
            if (entry.IsDeleted) return false;
            if (entry.IsReadOnlyOverride && !allowWhenReadOnlyOverride) return false;
            if (entry.Participants.TryGetValue(circuitId, out var p) && p.IsReadOnly && !allowWhenReadOnlyOverride)
            {
                return false;
            }

            var entity = (T)entry.WorkingCopy;
            if (!mutator(entity))
            {
                return false;
            }

            RecordMutationLocked(entry, circuitId, employeeId, persistImmediately, out needsImmediatePersist, out needsDebouncedPersist);
            update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: employeeId);
        }

        if (update != null) entry.RaiseStateChanged(update);
        DispatchMutationPersistence(entry, circuitId, employeeId, needsImmediatePersist, needsDebouncedPersist);

        return true;
    }

    internal CollaborativeTextUpdate? ApplyTextOp<T>(
        SessionEntry entry,
        string fieldKey,
        string circuitId,
        string employeeId,
        TextEditOp incomingOp,
        Func<T, string?> getter,
        Action<T, string> setter)
        where T : class, IDataEntity
    {
        CollaborativeTextUpdate textUpdate;
        CollaborativeStateUpdate stateUpdate;
        CollaborativeCursorUpdate? cursorUpdate = null;
        bool needsImmediatePersist;
        bool needsDebouncedPersist;

        lock (entry.Sync)
        {
            if (entry.IsDeleted || entry.IsReadOnlyOverride) return null;
            if (!entry.Participants.TryGetValue(circuitId, out var p) || p.IsReadOnly) return null;

            var entity = (T)entry.WorkingCopy;
            var channel = GetOrCreateTextChannelLocked(entry, fieldKey, entity, getter);

            var appliedOp = channel.ApplyIncoming(incomingOp);
            setter(entity, channel.Text);
            RecordMutationLocked(entry, circuitId, employeeId, persistImmediately: false, out needsImmediatePersist, out needsDebouncedPersist);

            cursorUpdate = TransformCursorsAfterTextOpLocked(entry, fieldKey, circuitId, p, appliedOp, channel.Text.Length);

            textUpdate = new CollaborativeTextUpdate(
                entry.SessionKey,
                fieldKey,
                appliedOp,
                channel.Version,
                channel.Text,
                circuitId,
                employeeId);

            stateUpdate = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: employeeId, textOpFieldKey: fieldKey);
        }

        entry.RaiseTextChanged(textUpdate);
        if (cursorUpdate != null) entry.RaiseCursorChanged(cursorUpdate);
        entry.RaiseStateChanged(stateUpdate);
        DispatchMutationPersistence(entry, circuitId, employeeId, needsImmediatePersist, needsDebouncedPersist);

        return textUpdate;
    }

    internal static (string Text, long Version) GetOrInitTextChannel<T>(
        SessionEntry entry,
        string fieldKey,
        Func<T, string?> getter)
        where T : class, IDataEntity
    {
        lock (entry.Sync)
        {
            var channel = GetOrCreateTextChannelLocked(entry, fieldKey, (T)entry.WorkingCopy, getter);
            return (channel.Text, channel.Version);
        }
    }

    internal CollaborativeTextUpdate? ReplaceTextField<T>(
        SessionEntry entry,
        string fieldKey,
        string circuitId,
        string employeeId,
        string newText,
        Func<T, string?> getter,
        Action<T, string> setter,
        bool persistImmediately = false)
        where T : class, IDataEntity
    {
        CollaborativeTextUpdate textUpdate;
        CollaborativeStateUpdate stateUpdate;
        CollaborativeCursorUpdate? cursorUpdate = null;
        bool needsImmediatePersist;
        bool needsDebouncedPersist;

        lock (entry.Sync)
        {
            if (entry.IsDeleted || entry.IsReadOnlyOverride) return null;
            if (entry.Participants.TryGetValue(circuitId, out var p) && p.IsReadOnly) return null;

            var entity = (T)entry.WorkingCopy;
            var channel = GetOrCreateTextChannelLocked(entry, fieldKey, entity, getter);

            var appliedOp = channel.ResetText(newText, circuitId);
            setter(entity, channel.Text);
            RecordMutationLocked(entry, circuitId, employeeId, persistImmediately, out needsImmediatePersist, out needsDebouncedPersist);
            cursorUpdate = ClampCursorsForFieldLocked(entry, fieldKey, circuitId, channel.Text.Length);

            textUpdate = new CollaborativeTextUpdate(
                entry.SessionKey,
                fieldKey,
                appliedOp,
                channel.Version,
                channel.Text,
                circuitId,
                employeeId);
            stateUpdate = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: employeeId, textOpFieldKey: fieldKey);
        }

        entry.RaiseTextChanged(textUpdate);
        if (cursorUpdate != null) entry.RaiseCursorChanged(cursorUpdate);
        entry.RaiseStateChanged(stateUpdate);
        DispatchMutationPersistence(entry, circuitId, employeeId, needsImmediatePersist, needsDebouncedPersist);

        return textUpdate;
    }

    private static TextOtChannel GetOrCreateTextChannelLocked<T>(
        SessionEntry entry,
        string fieldKey,
        T entity,
        Func<T, string?> getter)
        where T : class, IDataEntity
    {
        if (!entry.TextChannels.TryGetValue(fieldKey, out var channel))
        {
            channel = new TextOtChannel(getter(entity) ?? string.Empty);
            entry.TextChannels[fieldKey] = channel;
        }
        return channel;
    }

    private void RecordMutationLocked(
        SessionEntry entry,
        string circuitId,
        string employeeId,
        bool persistImmediately,
        out bool needsImmediatePersist,
        out bool needsDebouncedPersist)
    {
        needsImmediatePersist = false;
        needsDebouncedPersist = false;
        entry.DocumentVersion++;
        entry.LastMutationCircuitId = circuitId;
        entry.LastMutationActorId = employeeId;
        RefreshCircuitLocksLocked(entry, circuitId, _utcNow());

        if (entry.SaveMode == CollaborativeSaveMode.AutoSave)
        {
            entry.HasPendingAutoSave = true;
            entry.SaveState = CollaborativeSaveState.Saving;
            // Persist-on-first-edit: brand-new unsaved drafts persist immediately on first meaningful mutation.
            if (!entry.IsPersisted || persistImmediately)
            {
                needsImmediatePersist = true;
            }
            else
            {
                needsDebouncedPersist = true;
            }
        }
        else
        {
            entry.HasUnsavedChanges = true;
            entry.SaveState = CollaborativeSaveState.Unsaved;
        }
    }

    private void DispatchMutationPersistence(
        SessionEntry entry,
        string circuitId,
        string employeeId,
        bool needsImmediatePersist,
        bool needsDebouncedPersist)
    {
        if (needsImmediatePersist)
        {
            PersistNow(entry, circuitId, employeeId);
        }
        else if (needsDebouncedPersist)
        {
            ScheduleDebouncedPersist(entry);
        }
    }

    internal bool AcquireFieldFocus(SessionEntry entry, string fieldKey, string circuitId)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return false;

        CollaborativeStateUpdate? update = null;
        bool acquired;
        var now = _utcNow();

        lock (entry.Sync)
        {
            PruneExpiredLocksLocked(entry, now);

            if (!entry.Participants.TryGetValue(circuitId, out var participant) || participant.IsReadOnly || entry.IsReadOnlyOverride)
            {
                return false;
            }

            if (entry.FieldLocks.TryGetValue(fieldKey, out var existing) &&
                !string.Equals(existing.CircuitId, circuitId, StringComparison.Ordinal))
            {
                return false;
            }

            // A single circuit can actively focus only one scalar field at a time; release any
            // previous lock held by this same circuit without affecting any other circuit's locks.
            bool releasedOtherSelfLock = ReleaseOtherLocksForCircuitLocked(entry, circuitId, exceptFieldKey: fieldKey);

            var newLock = existing != null
                ? existing with { LastActivityUtc = now }
                : new FieldFocusLock(fieldKey, circuitId, participant.EmployeeId, participant.DisplayName, participant.AccentColor, now, now);

            bool changed = existing == null || releasedOtherSelfLock;
            entry.FieldLocks[fieldKey] = newLock;
            acquired = true;

            if (changed)
            {
                update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: participant.EmployeeId);
            }
        }

        if (update != null) entry.RaiseStateChanged(update);
        return acquired;
    }

    internal static void ReleaseFieldFocus(SessionEntry entry, string fieldKey, string circuitId)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return;

        CollaborativeStateUpdate? update = null;
        lock (entry.Sync)
        {
            if (entry.FieldLocks.TryGetValue(fieldKey, out var existing) &&
                string.Equals(existing.CircuitId, circuitId, StringComparison.Ordinal))
            {
                entry.FieldLocks.Remove(fieldKey);
                update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: existing.EmployeeId);
            }
        }

        if (update != null) entry.RaiseStateChanged(update);
    }

    internal void TouchFieldFocus(SessionEntry entry, string fieldKey, string circuitId)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return;

        var now = _utcNow();
        lock (entry.Sync)
        {
            if (entry.FieldLocks.TryGetValue(fieldKey, out var existing) &&
                string.Equals(existing.CircuitId, circuitId, StringComparison.Ordinal))
            {
                entry.FieldLocks[fieldKey] = existing with { LastActivityUtc = now };
            }
        }
    }

    internal static IReadOnlyList<TextCursorPosition> GetTextCursors(SessionEntry entry, string fieldKey)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return [];
        lock (entry.Sync)
        {
            return BuildFieldCursorListLocked(entry, fieldKey);
        }
    }

    internal void UpdateTextCursor(SessionEntry entry, string fieldKey, string circuitId, int selectionStart, int selectionEnd)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return;

        CollaborativeCursorUpdate? cursorUpdate = null;
        var now = _utcNow();

        lock (entry.Sync)
        {
            if (entry.IsDeleted || entry.IsReadOnlyOverride) return;
            if (!entry.Participants.TryGetValue(circuitId, out var participant) || participant.IsReadOnly) return;

            int maxLen = entry.TextChannels.TryGetValue(fieldKey, out var channel)
                ? channel.Text.Length
                : int.MaxValue;
            int clampedStart = Math.Clamp(selectionStart, 0, maxLen);
            int clampedEnd = Math.Clamp(selectionEnd, 0, maxLen);

            var key = (fieldKey, circuitId);
            if (entry.TextCursors.TryGetValue(key, out var existing) &&
                existing.SelectionStart == clampedStart &&
                existing.SelectionEnd == clampedEnd)
            {
                entry.TextCursors[key] = existing with { UpdatedAtUtc = now };
                return;
            }

            entry.TextCursors[key] = new TextCursorPosition(
                fieldKey,
                circuitId,
                participant.EmployeeId,
                participant.DisplayName,
                participant.AccentColor,
                clampedStart,
                clampedEnd,
                now);

            cursorUpdate = new CollaborativeCursorUpdate(
                entry.SessionKey,
                fieldKey,
                circuitId,
                BuildFieldCursorListLocked(entry, fieldKey));
        }

        if (cursorUpdate != null) entry.RaiseCursorChanged(cursorUpdate);
    }

    internal static void ClearTextCursor(SessionEntry entry, string fieldKey, string circuitId)
    {
        if (string.IsNullOrWhiteSpace(fieldKey)) return;

        CollaborativeCursorUpdate? cursorUpdate = null;
        lock (entry.Sync)
        {
            if (entry.TextCursors.Remove((fieldKey, circuitId)))
            {
                cursorUpdate = new CollaborativeCursorUpdate(
                    entry.SessionKey,
                    fieldKey,
                    circuitId,
                    BuildFieldCursorListLocked(entry, fieldKey));
            }
        }

        if (cursorUpdate != null) entry.RaiseCursorChanged(cursorUpdate);
    }

    internal void SetParticipantReadOnly(SessionEntry entry, string circuitId, bool isReadOnly)
    {
        CollaborativeStateUpdate? update = null;
        List<CollaborativeCursorUpdate>? cursorUpdates = null;
        bool shouldFlush = false;
        Action<object, string?, string?>? flushDelegate = null;
        string? actorId = null;

        lock (entry.Sync)
        {
            if (entry.Participants.TryGetValue(circuitId, out var existing) && existing.IsReadOnly != isReadOnly)
            {
                actorId = existing.EmployeeId;
                if (isReadOnly)
                {
                    bool isLastWritable = entry.Participants.Values.Count(p => !p.IsReadOnly) == 1;
                    if (isLastWritable && entry.SaveMode == CollaborativeSaveMode.AutoSave && entry.HasPendingAutoSave)
                    {
                        shouldFlush = true;
                        flushDelegate = entry.ResolveWritablePersistDelegateLocked(circuitId);
                    }
                    ReleaseLocksForCircuitLocked(entry, circuitId);
                    cursorUpdates = ReleaseCursorsForCircuitLocked(entry, circuitId);
                }

                entry.Participants[circuitId] = existing with { IsReadOnly = isReadOnly };
                update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: existing.EmployeeId);
            }
        }

        if (shouldFlush)
        {
            PersistNow(entry, originCircuitId: circuitId, actorEmployeeId: actorId, explicitPersistDelegate: flushDelegate);
        }

        if (update != null) entry.RaiseStateChanged(update);
        RaiseCursorUpdates(entry, cursorUpdates);
    }

    internal static void SetSaveMode(SessionEntry entry, CollaborativeSaveMode saveMode)
    {
        CollaborativeStateUpdate update;
        lock (entry.Sync)
        {
            entry.SaveMode = saveMode;
            update = BuildStateUpdateLocked(entry, originCircuitId: null, actorEmployeeId: null);
        }
        entry.RaiseStateChanged(update);
    }

    internal async Task<bool> CommitExplicitAsync<T>(
        SessionEntry entry,
        string circuitId,
        string employeeId,
        Func<T, Task<bool>> commitAction)
        where T : class, IDataEntity
    {
        T snapshot;
        lock (entry.Sync)
        {
            snapshot = ((T)entry.WorkingCopy).DeepClone()!;
            entry.SaveState = CollaborativeSaveState.Saving;
        }

        try
        {
            bool ok;
            using (EntityMutationContext.Push(circuitId, employeeId))
            {
                ok = await commitAction(snapshot);
            }

            CollaborativeStateUpdate update;
            lock (entry.Sync)
            {
                if (ok)
                {
                    entry.WorkingCopy = snapshot.DeepClone()!;
                    entry.IsPersisted = true;
                    entry.HasUnsavedChanges = false;
                    entry.HasPendingAutoSave = false;
                    entry.SaveState = CollaborativeSaveState.Saved;
                    entry.DocumentVersion++;
                }
                else
                {
                    entry.SaveState = entry.HasUnsavedChanges ? CollaborativeSaveState.Unsaved : CollaborativeSaveState.Idle;
                }
                update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: employeeId);
            }
            entry.RaiseStateChanged(update);
            return ok;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Explicit commit failed for session {SessionKey}", entry.SessionKey);
            CollaborativeStateUpdate update;
            lock (entry.Sync)
            {
                entry.SaveState = CollaborativeSaveState.Error;
                update = BuildStateUpdateLocked(entry, originCircuitId: circuitId, actorEmployeeId: employeeId);
            }
            entry.RaiseStateChanged(update);
            throw;
        }
    }

    internal static T CloneWorkingCopy<T>(SessionEntry entry) where T : class, IDataEntity
    {
        lock (entry.Sync)
        {
            return ((T)entry.WorkingCopy).DeepClone()!;
        }
    }

    internal CollaborativeStateUpdate GetCurrentSnapshot(SessionEntry entry)
    {
        lock (entry.Sync)
        {
            PruneExpiredLocksLocked(entry, _utcNow());
            return BuildStateUpdateLocked(entry, originCircuitId: null, actorEmployeeId: null);
        }
    }

    internal static void ReloadFromExternal<T>(SessionEntry entry, T freshEntity, bool isReadOnlyOverride = false, string? readOnlyReason = null)
        where T : class, IDataEntity
    {
        CollaborativeStateUpdate update;
        lock (entry.Sync)
        {
            entry.WorkingCopy = freshEntity.DeepClone()!;
            entry.TextChannels.Clear();
            entry.IsReadOnlyOverride = isReadOnlyOverride;
            entry.ReadOnlyOverrideReason = readOnlyReason;
            if (isReadOnlyOverride) entry.FieldLocks.Clear();
            entry.DocumentVersion++;
            update = BuildStateUpdateLocked(entry, originCircuitId: null, actorEmployeeId: null);
        }
        entry.RaiseStateChanged(update);
    }

    private static SessionEntry CreateSessionEntry<T>(
        string sessionKey,
        string entityId,
        Func<T> initialEntityFactory,
        bool isPersisted,
        CollaborativeSaveMode saveMode)
        where T : class, IDataEntity
    {
        var initial = initialEntityFactory().DeepClone()
            ?? throw new InvalidOperationException($"Initial entity factory for {sessionKey} returned null.");
        return new SessionEntry(
            sessionKey,
            typeof(T),
            entityId,
            initial,
            isPersisted,
            saveMode);
    }

    private void ScheduleDebouncedPersist(SessionEntry entry)
    {
        lock (entry.Sync)
        {
            if (_disposed) return;
            entry.DisposeDebounceTimerLocked();
            entry.DebounceTimer = new Timer(_ =>
            {
                PersistNow(entry, entry.LastMutationCircuitId, entry.LastMutationActorId);
            }, null, _autoSaveDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void PersistNow(
        SessionEntry entry,
        string? originCircuitId,
        string? actorEmployeeId,
        Action<object, string?, string?>? explicitPersistDelegate = null)
    {
        object? snapshotToPersist = null;
        Action<object, string?, string?>? persistDelegate = null;
        string? effectiveCircuit;
        string? effectiveActor;

        lock (entry.Sync)
        {
            entry.DisposeDebounceTimerLocked();
            if (!entry.HasPendingAutoSave || entry.IsDeleted)
            {
                return;
            }

            effectiveCircuit = originCircuitId ?? entry.LastMutationCircuitId;
            effectiveActor = actorEmployeeId ?? entry.LastMutationActorId;
            persistDelegate = explicitPersistDelegate ?? entry.ResolveWritablePersistDelegateLocked(effectiveCircuit);
            if (persistDelegate == null)
            {
                return;
            }

            // Clone via JSON inside the session lock so disk serialization never races with subsequent edits.
            snapshotToPersist = CloneUntyped(entry.WorkingCopy, entry.EntityType);
            entry.HasPendingAutoSave = false;
            entry.SuppressNextBusOriginToken = Guid.NewGuid().ToString("N");
        }

        if (snapshotToPersist == null || persistDelegate == null) return;

        var busTag = $"collab:{entry.SessionKey}:{entry.SuppressNextBusOriginToken}";
        try
        {
            using (EntityMutationContext.Push(busTag, effectiveActor))
            {
                persistDelegate(snapshotToPersist, busTag, effectiveActor);
            }

            CollaborativeStateUpdate update;
            lock (entry.Sync)
            {
                entry.IsPersisted = true;
                entry.HasUnsavedChanges = false;
                entry.SaveState = entry.HasPendingAutoSave ? CollaborativeSaveState.Saving : CollaborativeSaveState.Saved;
                update = BuildStateUpdateLocked(entry, originCircuitId: effectiveCircuit, actorEmployeeId: effectiveActor);
            }
            entry.RaiseStateChanged(update);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Auto-save persistence failed for collaborative session {SessionKey}", entry.SessionKey);
            CollaborativeStateUpdate update;
            lock (entry.Sync)
            {
                entry.HasPendingAutoSave = true;
                entry.SaveState = CollaborativeSaveState.Error;
                update = BuildStateUpdateLocked(entry, originCircuitId: effectiveCircuit, actorEmployeeId: effectiveActor);
            }
            entry.RaiseStateChanged(update);
        }
    }

    private void HandleExternalEntityChange(EntityChangeEvent evt)
    {
        var sessionKey = BuildSessionKey(evt.EntityType, evt.EntityId);
        if (!_sessions.TryGetValue(sessionKey, out var entry)) return;

        // Ignore our own collaborative auto-saves (tagged with "collab:{SessionKey}:...").
        if (!string.IsNullOrEmpty(evt.OriginCircuitId) &&
            evt.OriginCircuitId.StartsWith($"collab:{sessionKey}:", StringComparison.Ordinal))
        {
            return;
        }

        if (evt.Kind == EntityChangeKind.Deleted)
        {
            CollaborativeStateUpdate update;
            lock (entry.Sync)
            {
                entry.IsDeleted = true;
                entry.IsReadOnlyOverride = true;
                entry.FieldLocks.Clear();
                entry.TextCursors.Clear();
                entry.DisposeDebounceTimerLocked();
                update = BuildStateUpdateLocked(entry, originCircuitId: evt.OriginCircuitId, actorEmployeeId: evt.ActorEmployeeId);
            }
            entry.RaiseStateChanged(update);
            return;
        }

        // Notify subscribers of external non-session repository save (e.g., status change Draft -> Final from viewer).
        entry.RaiseExternalSaved(evt);
    }

    private void SweepExpiredFieldLocks()
    {
        if (_disposed) return;
        var now = _utcNow();

        foreach (var entry in _sessions.Values)
        {
            CollaborativeStateUpdate? update = null;
            List<CollaborativeCursorUpdate>? cursorUpdates = null;
            lock (entry.Sync)
            {
                if (PruneExpiredLocksLocked(entry, now))
                {
                    update = BuildStateUpdateLocked(entry, originCircuitId: null, actorEmployeeId: null);
                }
                cursorUpdates = PruneExpiredCursorsLocked(entry, now);
            }
            if (update != null) entry.RaiseStateChanged(update);
            RaiseCursorUpdates(entry, cursorUpdates);
        }
    }

    private bool PruneExpiredLocksLocked(SessionEntry entry, DateTime nowUtc)
    {
        if (entry.FieldLocks.Count == 0) return false;
        List<string>? expired = null;
        foreach (var kv in entry.FieldLocks)
        {
            if (nowUtc - kv.Value.LastActivityUtc >= _lockIdleTimeout)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }
        if (expired == null) return false;
        foreach (var key in expired) entry.FieldLocks.Remove(key);
        return true;
    }

    private static bool ReleaseLocksForCircuitLocked(SessionEntry entry, string circuitId) =>
        ReleaseOtherLocksForCircuitLocked(entry, circuitId, exceptFieldKey: null);

    private static bool ReleaseOtherLocksForCircuitLocked(SessionEntry entry, string circuitId, string? exceptFieldKey)
    {
        if (entry.FieldLocks.Count == 0) return false;
        List<string>? toRemove = null;
        foreach (var kv in entry.FieldLocks)
        {
            if (string.Equals(kv.Value.CircuitId, circuitId, StringComparison.Ordinal) &&
                (exceptFieldKey == null || !string.Equals(kv.Key, exceptFieldKey, StringComparison.Ordinal)))
            {
                toRemove ??= [];
                toRemove.Add(kv.Key);
            }
        }
        if (toRemove == null) return false;
        foreach (var key in toRemove) entry.FieldLocks.Remove(key);
        return true;
    }

    private static void RefreshCircuitLocksLocked(SessionEntry entry, string circuitId, DateTime nowUtc)
    {
        if (entry.FieldLocks.Count == 0) return;
        List<string>? keys = null;
        foreach (var kv in entry.FieldLocks)
        {
            if (string.Equals(kv.Value.CircuitId, circuitId, StringComparison.Ordinal))
            {
                keys ??= [];
                keys.Add(kv.Key);
            }
        }
        if (keys == null) return;
        foreach (var key in keys)
        {
            entry.FieldLocks[key] = entry.FieldLocks[key] with { LastActivityUtc = nowUtc };
        }
    }

    private CollaborativeCursorUpdate? TransformCursorsAfterTextOpLocked(
        SessionEntry entry,
        string fieldKey,
        string authorCircuitId,
        CollaboratorInfo author,
        TextEditOp appliedOp,
        int textLength)
    {
        var now = _utcNow();
        bool changed = false;

        // Transform all other circuits' cursors on this field through the applied OT op.
        var matchingKeys = entry.TextCursors.Keys
            .Where(k => string.Equals(k.FieldKey, fieldKey, StringComparison.Ordinal))
            .ToList();

        foreach (var key in matchingKeys)
        {
            if (string.Equals(key.CircuitId, authorCircuitId, StringComparison.Ordinal))
            {
                continue;
            }

            var existing = entry.TextCursors[key];
            int newStart = Math.Clamp(TextOtEngine.TransformCursor(existing.SelectionStart, appliedOp), 0, textLength);
            int newEnd = Math.Clamp(TextOtEngine.TransformCursor(existing.SelectionEnd, appliedOp), 0, textLength);
            if (newStart != existing.SelectionStart || newEnd != existing.SelectionEnd)
            {
                entry.TextCursors[key] = existing with { SelectionStart = newStart, SelectionEnd = newEnd };
                changed = true;
            }
        }

        // Advance the author's caret to the end of their applied edit so remote users see live typing progress.
        int authorCaret = Math.Clamp(appliedOp.Position + appliedOp.InsertText.Length, 0, textLength);
        var authorKey = (fieldKey, authorCircuitId);
        entry.TextCursors[authorKey] = new TextCursorPosition(
            fieldKey,
            authorCircuitId,
            author.EmployeeId,
            author.DisplayName,
            author.AccentColor,
            authorCaret,
            authorCaret,
            now);
        changed = true;

        return changed
            ? new CollaborativeCursorUpdate(entry.SessionKey, fieldKey, authorCircuitId, BuildFieldCursorListLocked(entry, fieldKey))
            : null;
    }

    private static CollaborativeCursorUpdate? ClampCursorsForFieldLocked(
        SessionEntry entry,
        string fieldKey,
        string originCircuitId,
        int textLength)
    {
        var matchingKeys = entry.TextCursors.Keys
            .Where(k => string.Equals(k.FieldKey, fieldKey, StringComparison.Ordinal))
            .ToList();

        if (matchingKeys.Count == 0) return null;

        bool changed = false;
        foreach (var key in matchingKeys)
        {
            var existing = entry.TextCursors[key];
            int clampedStart = Math.Clamp(existing.SelectionStart, 0, textLength);
            int clampedEnd = Math.Clamp(existing.SelectionEnd, 0, textLength);
            if (clampedStart != existing.SelectionStart || clampedEnd != existing.SelectionEnd)
            {
                entry.TextCursors[key] = existing with { SelectionStart = clampedStart, SelectionEnd = clampedEnd };
                changed = true;
            }
        }

        return changed
            ? new CollaborativeCursorUpdate(entry.SessionKey, fieldKey, originCircuitId, BuildFieldCursorListLocked(entry, fieldKey))
            : null;
    }

    private static List<CollaborativeCursorUpdate>? ReleaseCursorsForCircuitLocked(SessionEntry entry, string circuitId)
    {
        if (entry.TextCursors.Count == 0) return null;
        List<(string FieldKey, string CircuitId)>? toRemove = null;
        HashSet<string>? affectedFields = null;

        foreach (var key in entry.TextCursors.Keys)
        {
            if (string.Equals(key.CircuitId, circuitId, StringComparison.Ordinal))
            {
                toRemove ??= [];
                affectedFields ??= new(StringComparer.Ordinal);
                toRemove.Add(key);
                affectedFields.Add(key.FieldKey);
            }
        }

        if (toRemove == null || affectedFields == null) return null;
        foreach (var key in toRemove) entry.TextCursors.Remove(key);

        var updates = new List<CollaborativeCursorUpdate>(affectedFields.Count);
        foreach (var fieldKey in affectedFields)
        {
            updates.Add(new CollaborativeCursorUpdate(entry.SessionKey, fieldKey, circuitId, BuildFieldCursorListLocked(entry, fieldKey)));
        }
        return updates;
    }

    private List<CollaborativeCursorUpdate>? PruneExpiredCursorsLocked(SessionEntry entry, DateTime nowUtc)
    {
        if (entry.TextCursors.Count == 0) return null;
        // Give remote text cursors a generous idle window (2x field lock timeout, e.g. 30s) before pruning abandoned carets.
        var cursorTimeout = _lockIdleTimeout + _lockIdleTimeout;
        List<(string FieldKey, string CircuitId)>? expired = null;
        HashSet<string>? affectedFields = null;

        foreach (var kv in entry.TextCursors)
        {
            if (nowUtc - kv.Value.UpdatedAtUtc >= cursorTimeout)
            {
                expired ??= [];
                affectedFields ??= new(StringComparer.Ordinal);
                expired.Add(kv.Key);
                affectedFields.Add(kv.Key.FieldKey);
            }
        }

        if (expired == null || affectedFields == null) return null;
        foreach (var key in expired) entry.TextCursors.Remove(key);

        var updates = new List<CollaborativeCursorUpdate>(affectedFields.Count);
        foreach (var fieldKey in affectedFields)
        {
            updates.Add(new CollaborativeCursorUpdate(entry.SessionKey, fieldKey, null, BuildFieldCursorListLocked(entry, fieldKey)));
        }
        return updates;
    }

    private static List<TextCursorPosition> BuildFieldCursorListLocked(SessionEntry entry, string fieldKey)
    {
        var list = new List<TextCursorPosition>();
        foreach (var kv in entry.TextCursors)
        {
            if (string.Equals(kv.Key.FieldKey, fieldKey, StringComparison.Ordinal))
            {
                list.Add(kv.Value);
            }
        }
        return list;
    }

    private static void RaiseCursorUpdates(SessionEntry entry, List<CollaborativeCursorUpdate>? updates)
    {
        if (updates == null || updates.Count == 0) return;
        foreach (var u in updates)
        {
            entry.RaiseCursorChanged(u);
        }
    }

    private static CollaborativeStateUpdate BuildStateUpdateLocked(
        SessionEntry entry,
        string? originCircuitId,
        string? actorEmployeeId,
        string? textOpFieldKey = null)
    {
        return new CollaborativeStateUpdate(
            entry.SessionKey,
            entry.DocumentVersion,
            originCircuitId,
            actorEmployeeId,
            entry.SaveState,
            entry.IsPersisted,
            entry.HasUnsavedChanges,
            entry.IsReadOnlyOverride,
            entry.ReadOnlyOverrideReason,
            entry.IsDeleted,
            entry.Participants.Values.OrderBy(p => p.JoinedAtUtc).ToList(),
            new Dictionary<string, FieldFocusLock>(entry.FieldLocks, StringComparer.Ordinal),
            textOpFieldKey);
    }

    private static object CloneUntyped(object source, Type type)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(source, type);
        return System.Text.Json.JsonSerializer.Deserialize(json, type)
            ?? throw new InvalidOperationException($"Failed to clone entity of type {type.Name}.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _changeBus.OnChanged -= HandleExternalEntityChange;
        _lockSweepTimer.Dispose();

        foreach (var entry in _sessions.Values)
        {
            lock (entry.Sync)
            {
                entry.DisposeDebounceTimerLocked();
            }
        }
        _sessions.Clear();
    }

    internal sealed class SessionEntry
    {
        public string SessionKey { get; }
        public Type EntityType { get; }
        public string EntityId { get; }
        public object Sync { get; } = new();
        public object WorkingCopy { get; set; }
        public Dictionary<string, Action<object, string?, string?>> PersistDelegatesByCircuit { get; } = new(StringComparer.Ordinal);

        public Action<object, string?, string?>? ResolveWritablePersistDelegateLocked(string? preferredCircuitId)
        {
            if (!string.IsNullOrEmpty(preferredCircuitId) &&
                Participants.TryGetValue(preferredCircuitId, out var preferredParticipant) &&
                !preferredParticipant.IsReadOnly &&
                PersistDelegatesByCircuit.TryGetValue(preferredCircuitId, out var preferred))
            {
                return preferred;
            }
            foreach (var (cid, participant) in Participants)
            {
                if (!participant.IsReadOnly && PersistDelegatesByCircuit.TryGetValue(cid, out var writable))
                {
                    return writable;
                }
            }
            return null;
        }
        public bool IsPersisted { get; set; }
        public CollaborativeSaveMode SaveMode { get; set; }
        public CollaborativeSaveState SaveState { get; set; }
        public bool HasPendingAutoSave { get; set; }
        public bool HasUnsavedChanges { get; set; }
        public bool IsReadOnlyOverride { get; set; }
        public string? ReadOnlyOverrideReason { get; set; }
        public bool IsDeleted { get; set; }
        public long DocumentVersion { get; set; }
        public string? LastMutationCircuitId { get; set; }
        public string? LastMutationActorId { get; set; }
        public string? SuppressNextBusOriginToken { get; set; }
        public Timer? DebounceTimer { get; set; }

        public Dictionary<string, CollaboratorInfo> Participants { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, FieldFocusLock> FieldLocks { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, TextOtChannel> TextChannels { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string FieldKey, string CircuitId), TextCursorPosition> TextCursors { get; } = new();

        public event Action<CollaborativeStateUpdate>? StateChanged;
        public event Action<CollaborativeTextUpdate>? TextChanged;
        public event Action<CollaborativeCursorUpdate>? CursorChanged;
        public event Action<EntityChangeEvent>? ExternalSaved;

        public SessionEntry(
            string sessionKey,
            Type entityType,
            string entityId,
            object workingCopy,
            bool isPersisted,
            CollaborativeSaveMode saveMode)
        {
            SessionKey = sessionKey;
            EntityType = entityType;
            EntityId = entityId;
            WorkingCopy = workingCopy;
            IsPersisted = isPersisted;
            SaveMode = saveMode;
            SaveState = isPersisted ? CollaborativeSaveState.Saved : CollaborativeSaveState.Idle;
        }

        public void RaiseStateChanged(CollaborativeStateUpdate update)
        {
            var handlers = StateChanged;
            if (handlers == null) return;
            foreach (var h in handlers.GetInvocationList())
            {
                try { ((Action<CollaborativeStateUpdate>)h)(update); } catch { }
            }
        }

        public void RaiseTextChanged(CollaborativeTextUpdate update)
        {
            var handlers = TextChanged;
            if (handlers == null) return;
            foreach (var h in handlers.GetInvocationList())
            {
                try { ((Action<CollaborativeTextUpdate>)h)(update); } catch { }
            }
        }

        public void RaiseCursorChanged(CollaborativeCursorUpdate update)
        {
            var handlers = CursorChanged;
            if (handlers == null) return;
            foreach (var h in handlers.GetInvocationList())
            {
                try { ((Action<CollaborativeCursorUpdate>)h)(update); } catch { }
            }
        }

        public void RaiseExternalSaved(EntityChangeEvent evt)
        {
            var handlers = ExternalSaved;
            if (handlers == null) return;
            foreach (var h in handlers.GetInvocationList())
            {
                try { ((Action<EntityChangeEvent>)h)(evt); } catch { }
            }
        }

        public void DisposeDebounceTimerLocked()
        {
            DebounceTimer?.Dispose();
            DebounceTimer = null;
        }
    }
}

/// <summary>
/// Per-circuit disposable handle to an active <see cref="CollaborativeSessionService"/> session.
/// </summary>
public sealed class CollaborativeSessionHandle<T> : IDisposable where T : class, IDataEntity
{
    private readonly CollaborativeSessionService _service;
    private readonly CollaborativeSessionService.SessionEntry _entry;
    private bool _disposed;

    internal CollaborativeSessionHandle(
        CollaborativeSessionService service,
        CollaborativeSessionService.SessionEntry entry,
        string circuitId,
        string employeeId)
    {
        _service = service;
        _entry = entry;
        CircuitId = circuitId;
        EmployeeId = employeeId;
    }

    public string SessionKey => _entry.SessionKey;
    public string CircuitId { get; }
    public string EmployeeId { get; }

    public event Action<CollaborativeStateUpdate>? OnStateChanged
    {
        add => _entry.StateChanged += value;
        remove => _entry.StateChanged -= value;
    }

    public event Action<CollaborativeTextUpdate>? OnTextChanged
    {
        add => _entry.TextChanged += value;
        remove => _entry.TextChanged -= value;
    }

    public event Action<CollaborativeCursorUpdate>? OnCursorChanged
    {
        add => _entry.CursorChanged += value;
        remove => _entry.CursorChanged -= value;
    }

    public event Action<EntityChangeEvent>? OnExternalSaved
    {
        add => _entry.ExternalSaved += value;
        remove => _entry.ExternalSaved -= value;
    }

    public T GetWorkingCopyClone() => CollaborativeSessionService.CloneWorkingCopy<T>(_entry);
    public CollaborativeStateUpdate GetSnapshot() => _service.GetCurrentSnapshot(_entry);

    public bool Mutate(Func<T, bool> mutator, bool persistImmediately = false, bool allowWhenReadOnlyOverride = false) =>
        !_disposed && _service.ApplyMutation(_entry, CircuitId, EmployeeId, mutator, persistImmediately, allowWhenReadOnlyOverride);

    public bool Mutate(Action<T> mutator, bool persistImmediately = false, bool allowWhenReadOnlyOverride = false) =>
        Mutate(entity => { mutator(entity); return true; }, persistImmediately, allowWhenReadOnlyOverride);

    public (string Text, long Version) GetOrInitTextChannel(string fieldKey, Func<T, string?> getter) =>
        CollaborativeSessionService.GetOrInitTextChannel(_entry, fieldKey, getter);

    public CollaborativeTextUpdate? ApplyTextOp(string fieldKey, TextEditOp op, Func<T, string?> getter, Action<T, string> setter) =>
        _disposed ? null : _service.ApplyTextOp(_entry, fieldKey, CircuitId, EmployeeId, op, getter, setter);

    public CollaborativeTextUpdate? ReplaceTextField(string fieldKey, string newText, Func<T, string?> getter, Action<T, string> setter, bool persistImmediately = false) =>
        _disposed ? null : _service.ReplaceTextField(_entry, fieldKey, CircuitId, EmployeeId, newText, getter, setter, persistImmediately);

    public IReadOnlyList<TextCursorPosition> GetTextCursors(string fieldKey) =>
        CollaborativeSessionService.GetTextCursors(_entry, fieldKey);

    public void UpdateTextCursor(string fieldKey, int selectionStart, int selectionEnd)
    {
        if (!_disposed) _service.UpdateTextCursor(_entry, fieldKey, CircuitId, selectionStart, selectionEnd);
    }

    public void ClearTextCursor(string fieldKey)
    {
        if (!_disposed) CollaborativeSessionService.ClearTextCursor(_entry, fieldKey, CircuitId);
    }

    public bool AcquireFieldFocus(string fieldKey) =>
        !_disposed && _service.AcquireFieldFocus(_entry, fieldKey, CircuitId);

    public void ReleaseFieldFocus(string fieldKey)
    {
        if (!_disposed) CollaborativeSessionService.ReleaseFieldFocus(_entry, fieldKey, CircuitId);
    }

    public void TouchFieldFocus(string fieldKey)
    {
        if (!_disposed) _service.TouchFieldFocus(_entry, fieldKey, CircuitId);
    }

    public void SetReadOnly(bool isReadOnly)
    {
        if (!_disposed) _service.SetParticipantReadOnly(_entry, CircuitId, isReadOnly);
    }

    public void SetSaveMode(CollaborativeSaveMode mode)
    {
        if (!_disposed) CollaborativeSessionService.SetSaveMode(_entry, mode);
    }

    public Task<bool> CommitExplicitAsync(Func<T, Task<bool>> commitAction) =>
        _service.CommitExplicitAsync(_entry, CircuitId, EmployeeId, commitAction);

    public void ReloadFromExternal(T freshEntity, bool isReadOnlyOverride = false, string? readOnlyReason = null) =>
        CollaborativeSessionService.ReloadFromExternal(_entry, freshEntity, isReadOnlyOverride, readOnlyReason);

    public void Flush() => _service.FlushSession(_entry.SessionKey);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _service.Leave(_entry, CircuitId);
    }
}
