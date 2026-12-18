using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Services.Collaboration;

namespace Spokes_Server.Tests.Core.Services.Collaboration;

public sealed class CollaborativeSessionServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly EntityChangeBus _bus = new();
    private readonly DiskPersistenceService _writer;
    private readonly SampleRepo _repo;
    private DateTime _fakeUtcNow = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly CollaborativeSessionService _sessions;

    private sealed class SampleDoc : IDataEntity
    {
        public string Id { get; set; } = "q-1";
        public string Title { get; set; } = "Draft Estimate";
        public string Body { get; set; } = "Initial scope";
        public decimal Hours { get; set; }
    }

    private sealed class SampleRepo(DiskPersistenceService writer, string basePath)
        : JsonRepository<SampleDoc>(writer, basePath, "*.json")
    {
        protected override string GetFilePath(SampleDoc item) => Path.Combine(_basePath, $"{item.Id}.json");
    }

    public CollaborativeSessionServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_CollabSess_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _writer = new DiskPersistenceService(Mock.Of<ILogger<DiskPersistenceService>>());
        _writer.AttachEntityChangeBus(_bus);
        _repo = new SampleRepo(_writer, _tempDir);
        _sessions = new CollaborativeSessionService(
            _bus,
            autoSaveDebounce: TimeSpan.FromMilliseconds(40),
            lockIdleTimeout: TimeSpan.FromSeconds(15),
            utcNow: () => _fakeUtcNow);
    }

    public void Dispose()
    {
        _sessions.Dispose();
        _writer.Dispose();
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void NewUnsavedDraft_OpenedAndClosedUntouched_IsNotPersistedToRepository()
    {
        using (var handle = _sessions.JoinOrCreate(
            "new-draft-1",
            () => new SampleDoc { Id = "new-draft-1", Title = "Untitled" },
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            circuitId: "c-alex",
            employeeId: "emp-alex",
            displayName: "Alex Tremblay",
            isPersisted: false))
        {
            Assert.False(handle.GetSnapshot().IsPersisted);
        }

        Assert.Null(_repo.GetById("new-draft-1"));
    }

    [Fact]
    public async Task NewUnsavedDraft_FirstEditPersistsImmediatelyAndSyncsToCollaborator()
    {
        using var alex = _sessions.JoinOrCreate(
            "new-draft-2",
            () => new SampleDoc { Id = "new-draft-2", Title = "Untitled" },
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            circuitId: "c-alex",
            employeeId: "emp-alex",
            displayName: "Alex Tremblay",
            isPersisted: false);

        using var sophie = _sessions.JoinOrCreate(
            "new-draft-2",
            () => new SampleDoc { Id = "new-draft-2", Title = "ShouldNotOverride" },
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            circuitId: "c-sophie",
            employeeId: "emp-sophie",
            displayName: "Sophie Martin",
            isPersisted: false);

        Assert.Equal(2, sophie.GetSnapshot().Participants.Count);

        alex.Mutate(d => d.Title = "Acme Automation Proposal");

        // Persist-on-first-edit saves immediately so disk/cache has the record right away.
        var persisted = _repo.GetById("new-draft-2");
        Assert.NotNull(persisted);
        Assert.Equal("Acme Automation Proposal", persisted.Title);
        Assert.Equal("Acme Automation Proposal", sophie.GetWorkingCopyClone().Title);

        // Concurrent non-overlapping edit by Sophie
        sophie.Mutate(d => d.Hours = 24m);
        _sessions.FlushSession(alex.SessionKey);
        await _writer.FlushAllAsync();

        var reloaded = new SampleRepo(_writer, _tempDir);
        reloaded.LoadFromDisk();
        var onDisk = reloaded.GetById("new-draft-2");
        Assert.NotNull(onDisk);
        Assert.Equal("Acme Automation Proposal", onDisk.Title);
        Assert.Equal(24m, onDisk.Hours);
    }

    [Fact]
    public void FieldFocusSoftLock_BlocksOtherUser_ExpiresAfter15sIdle_AndReleasesOnDisconnect()
    {
        _repo.Save(new SampleDoc { Id = "doc-lock" });

        using var alex = _sessions.JoinOrCreate(
            "doc-lock",
            () => _repo.GetById("doc-lock")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay");

        using var sophie = _sessions.JoinOrCreate(
            "doc-lock",
            () => _repo.GetById("doc-lock")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-sophie", "emp-sophie", "Sophie Martin");

        Assert.True(alex.AcquireFieldFocus("Hours"));
        Assert.False(sophie.AcquireFieldFocus("Hours"));
        Assert.Equal("Alex Tremblay", sophie.GetSnapshot().FieldLocks["Hours"].DisplayName);

        // Advance fake clock 16 seconds -> idle lock expires automatically and Sophie can acquire it.
        _fakeUtcNow = _fakeUtcNow.AddSeconds(16);
        Assert.True(sophie.AcquireFieldFocus("Hours"));
        Assert.Equal("Sophie Martin", alex.GetSnapshot().FieldLocks["Hours"].DisplayName);

        // Connection drop releases Sophie's lock immediately.
        _sessions.HandleCircuitConnectionDown("c-sophie");
        Assert.Empty(alex.GetSnapshot().FieldLocks);
    }

    [Fact]
    public void CollaborativeTextBinding_MergesConcurrentEditsViaOtAndBroadcastsRemoteOps()
    {
        _repo.Save(new SampleDoc { Id = "doc-ot", Body = "Hello world" });

        using var alex = _sessions.JoinOrCreate(
            "doc-ot",
            () => _repo.GetById("doc-ot")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay");

        using var sophie = _sessions.JoinOrCreate(
            "doc-ot",
            () => _repo.GetById("doc-ot")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-sophie", "emp-sophie", "Sophie Martin");

        using var alexText = CollaborativeTextBinding.Create(alex, "Body", d => d.Body, (d, v) => d.Body = v);
        using var sophieText = CollaborativeTextBinding.Create(sophie, "Body", d => d.Body, (d, v) => d.Body = v);

        var receivedBySophie = new List<CollaborativeTextUpdate>();
        sophieText.OnRemoteTextOp += upd => receivedBySophie.Add(upd);

        // Both edit against baseVersion 0 concurrently
        alexText.ApplyLocalOp(0, 0, "Hi! ", baseVersion: 0);
        sophieText.ApplyLocalOp(11, 0, "!!!", baseVersion: 0);

        Assert.Equal("Hi! Hello world!!!", alex.GetWorkingCopyClone().Body);
        Assert.Equal("Hi! Hello world!!!", sophie.GetWorkingCopyClone().Body);
        Assert.NotEmpty(receivedBySophie);
    }

    [Fact]
    public void ExternalEntityDelete_MarksSessionDeletedAndReadOnly()
    {
        _repo.Save(new SampleDoc { Id = "doc-del" });

        using var alex = _sessions.JoinOrCreate(
            "doc-del",
            () => _repo.GetById("doc-del")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay");

        _repo.Delete("doc-del", originCircuitId: "other-circuit");

        var snap = alex.GetSnapshot();
        Assert.True(snap.IsDeleted);
        Assert.True(snap.IsReadOnlyOverride);
        Assert.False(alex.Mutate(d => d.Title = "Should fail"));
    }

    [Fact]
    public void FieldFocus_SwitchesCleanlyPerCircuit_NeverDropsOtherUsersLock_AndDoesNotBumpDocumentVersion()
    {
        _repo.Save(new SampleDoc { Id = "doc-focus-iso", Title = "Initial" });

        using var alex = _sessions.JoinOrCreate(
            "doc-focus-iso",
            () => _repo.GetById("doc-focus-iso")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay");

        using var sophie = _sessions.JoinOrCreate(
            "doc-focus-iso",
            () => _repo.GetById("doc-focus-iso")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-sophie", "emp-sophie", "Sophie Martin");

        var initialDocVersion = alex.GetSnapshot().DocumentVersion;
        var alexUpdates = new List<CollaborativeStateUpdate>();
        alex.OnStateChanged += upd => alexUpdates.Add(upd);

        // Alex acquires Title
        Assert.True(alex.AcquireFieldFocus("Title"));
        // Sophie tries to acquire Title (already locked by Alex) -> rejected with ZERO broadcast
        int countBeforeReject = alexUpdates.Count;
        Assert.False(sophie.AcquireFieldFocus("Title"));
        Assert.Equal(countBeforeReject, alexUpdates.Count);

        // Sophie acquires a different field (Hours) -> Alex's Title lock stays intact, DocumentVersion unchanged
        Assert.True(sophie.AcquireFieldFocus("Hours"));
        var snap = alex.GetSnapshot();
        Assert.Equal(initialDocVersion, snap.DocumentVersion);
        Assert.Equal("c-alex", snap.FieldLocks["Title"].CircuitId);
        Assert.Equal("c-sophie", snap.FieldLocks["Hours"].CircuitId);

        // Sophie switches focus to Rate -> Sophie's old Hours lock auto-releases, Alex's Title lock stays intact
        Assert.True(sophie.AcquireFieldFocus("Rate"));
        snap = alex.GetSnapshot();
        Assert.Equal(initialDocVersion, snap.DocumentVersion);
        Assert.False(snap.FieldLocks.ContainsKey("Hours"));
        Assert.Equal("c-sophie", snap.FieldLocks["Rate"].CircuitId);
        Assert.Equal("c-alex", snap.FieldLocks["Title"].CircuitId);
    }

    [Fact]
    public void TextCursors_BroadcastWithoutStateChurn_TransformOnOtEdits_AndClearOnDisconnect()
    {
        _repo.Save(new SampleDoc { Id = "doc-cursors", Body = "Hello world from Spokes" });

        using var alex = _sessions.JoinOrCreate(
            "doc-cursors",
            () => _repo.GetById("doc-cursors")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay", profileColor: "#2563EB");

        using var sophie = _sessions.JoinOrCreate(
            "doc-cursors",
            () => _repo.GetById("doc-cursors")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-sophie", "emp-sophie", "Sophie Martin", profileColor: "#16A34A");

        using var alexText = CollaborativeTextBinding.Create(alex, "Body", d => d.Body, (d, v) => d.Body = v);
        using var sophieText = CollaborativeTextBinding.Create(sophie, "Body", d => d.Body, (d, v) => d.Body = v);

        var alexStateUpdates = new List<CollaborativeStateUpdate>();
        var sophieCursorUpdates = new List<CollaborativeCursorUpdate>();
        var alexCursorUpdates = new List<CollaborativeCursorUpdate>();
        alex.OnStateChanged += u => alexStateUpdates.Add(u);
        sophieText.OnRemoteCursorsChanged += u => sophieCursorUpdates.Add(u);
        alexText.OnRemoteCursorsChanged += u => alexCursorUpdates.Add(u);

        long initialDocVersion = alex.GetSnapshot().DocumentVersion;

        // Sophie selects "world" (6..11) -> broadcasts cursor update with ZERO state/version churn!
        sophieText.UpdateLocalCursor(6, 11);
        Assert.Empty(alexStateUpdates);
        Assert.Equal(initialDocVersion, alex.GetSnapshot().DocumentVersion);
        Assert.Single(alexText.GetRemoteCursors());
        Assert.Equal(6, alexText.GetRemoteCursors()[0].SelectionStart);
        Assert.Equal(11, alexText.GetRemoteCursors()[0].SelectionEnd);
        Assert.Equal("#16A34A", alexText.GetRemoteCursors()[0].AccentColor);

        // Alex inserts "Hey! " (5 chars) at position 0 -> Sophie's selection shifts cleanly to 11..16
        // AND Alex's cursor advances to 5..5!
        alexText.ApplyLocalOp(0, 0, "Hey! ", baseVersion: 0);
        var remoteSeenByAlex = alexText.GetRemoteCursors();
        Assert.Single(remoteSeenByAlex);
        Assert.Equal(11, remoteSeenByAlex[0].SelectionStart);
        Assert.Equal(16, remoteSeenByAlex[0].SelectionEnd);

        var remoteSeenBySophie = sophieText.GetRemoteCursors();
        Assert.Single(remoteSeenBySophie);
        Assert.Equal(5, remoteSeenBySophie[0].SelectionStart);
        Assert.Equal(5, remoteSeenBySophie[0].SelectionEnd);

        // Connection drop clears Sophie's remote cursor immediately.
        _sessions.HandleCircuitConnectionDown("c-sophie");
        Assert.Empty(alexText.GetRemoteCursors());
        Assert.NotEmpty(alexCursorUpdates);
        Assert.NotEmpty(sophieCursorUpdates);
    }

    [Fact]
    public void TouchFieldFocus_ExtendsLockWithoutBroadcasting_AndExpiresAfterIdleTimeout()
    {
        _repo.Save(new SampleDoc { Id = "doc-heartbeat", Title = "Draft" });

        using var alex = _sessions.JoinOrCreate(
            "doc-heartbeat",
            () => _repo.GetById("doc-heartbeat")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay");

        using var sophie = _sessions.JoinOrCreate(
            "doc-heartbeat",
            () => _repo.GetById("doc-heartbeat")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-sophie", "emp-sophie", "Sophie Martin");

        Assert.True(alex.AcquireFieldFocus("Title"));

        var sophieUpdates = new List<CollaborativeStateUpdate>();
        sophie.OnStateChanged += u => sophieUpdates.Add(u);

        // Advance 10s (within 15s test idle timeout), send typing heartbeat -> zero state churn, lock stays alive!
        _fakeUtcNow = _fakeUtcNow.AddSeconds(10);
        alex.TouchFieldFocus("Title");
        Assert.Empty(sophieUpdates);

        // Advance another 10s (20s total since acquire, 10s since heartbeat) -> Sophie STILL blocked!
        _fakeUtcNow = _fakeUtcNow.AddSeconds(10);
        Assert.False(sophie.AcquireFieldFocus("Title"));
        Assert.Equal("c-alex", sophie.GetSnapshot().FieldLocks["Title"].CircuitId);

        // Advance another 16s without heartbeat -> idle lock expires and Sophie can acquire it.
        _fakeUtcNow = _fakeUtcNow.AddSeconds(16);
        Assert.True(sophie.AcquireFieldFocus("Title"));
        Assert.Equal("c-sophie", alex.GetSnapshot().FieldLocks["Title"].CircuitId);
    }

    [Fact]
    public void ReadOnlyViewer_NeverClobbersWritablePersistDelegate_AndLastWritableLeaveFlushesBeforeRemoval()
    {
        _repo.Save(new SampleDoc { Id = "doc-ro-persist", Title = "Initial" });
        int readOnlyCalls = 0;

        var alex = _sessions.JoinOrCreate(
            "doc-ro-persist",
            () => _repo.GetById("doc-ro-persist")!,
            (doc, origin, actor) => _repo.Save(doc, origin, actor),
            "c-alex", "emp-alex", "Alex Tremblay",
            isReadOnly: false);

        using var viewer = _sessions.JoinOrCreate(
            "doc-ro-persist",
            () => _repo.GetById("doc-ro-persist")!,
            (_, _, _) => { readOnlyCalls++; },
            "c-viewer", "emp-viewer", "Read Only Viewer",
            isReadOnly: true);

        // Alex edits and immediately leaves while read-only viewer remains connected
        alex.Mutate(d => d.Title = "Edited Before Leaving");
        alex.Dispose();

        Assert.Equal(0, readOnlyCalls);
        Assert.Equal("Edited Before Leaving", _repo.GetById("doc-ro-persist")!.Title);
    }
}
