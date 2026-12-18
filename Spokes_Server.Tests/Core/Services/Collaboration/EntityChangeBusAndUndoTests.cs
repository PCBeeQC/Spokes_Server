using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Services.Collaboration;

namespace Spokes_Server.Tests.Core.Services.Collaboration;

public sealed class EntityChangeBusAndUndoTests : IDisposable
{
    private readonly string _tempDir;
    private readonly EntityChangeBus _bus = new();
    private readonly DiskPersistenceService _writer;
    private readonly CollabTestRepo _repo;

    private sealed class CollabDoc : IDataEntity
    {
        public string Id { get; set; } = "c1";
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public int Count { get; set; }
    }

    private sealed class CollabTestRepo(DiskPersistenceService writer, string basePath)
        : JsonRepository<CollabDoc>(writer, basePath, "*.json")
    {
        protected override string GetFilePath(CollabDoc item) => Path.Combine(_basePath, $"{item.Id}.json");
    }

    public EntityChangeBusAndUndoTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_CollabRepo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _writer = new DiskPersistenceService(Mock.Of<ILogger<DiskPersistenceService>>());
        _writer.AttachEntityChangeBus(_bus);
        _repo = new CollabTestRepo(_writer, _tempDir);
    }

    public void Dispose()
    {
        _writer.Dispose();
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void SaveAndDelete_PublishEventsWithRevisionAndOriginCircuit_AndIsolateThrowingSubscribers()
    {
        var received = new List<EntityChangeEvent>();
        using var throwingSub = _bus.Subscribe<CollabDoc>(_ => throw new InvalidOperationException("Simulated disposed circuit"));
        using var healthySub = _bus.Subscribe<CollabDoc>(e => received.Add(e), entityId: "c1");

        _repo.Save(new CollabDoc { Id = "c1", Title = "First" }, originCircuitId: "circuit-A", actorEmployeeId: "emp-alex");
        _repo.Save(new CollabDoc { Id = "c2", Title = "Other" }, originCircuitId: "circuit-B", actorEmployeeId: "emp-sophie");
        _repo.Delete("c1", originCircuitId: "circuit-A", actorEmployeeId: "emp-alex");

        Assert.Equal(2, received.Count);
        Assert.Equal(EntityChangeKind.Saved, received[0].Kind);
        Assert.Equal(1, received[0].Revision);
        Assert.Equal("circuit-A", received[0].OriginCircuitId);
        Assert.Equal("emp-alex", received[0].ActorEmployeeId);

        Assert.Equal(EntityChangeKind.Deleted, received[1].Kind);
        Assert.Equal(2, received[1].Revision);
    }

    [Fact]
    public async Task TryUpdate_UnderParallelContention_PreservesAllAtomicIncrementsOnDisk()
    {
        _repo.Save(new CollabDoc { Id = "counter", Count = 0 });

        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() =>
        {
            var ok = _repo.TryUpdate("counter", doc =>
            {
                doc.Count++;
                return true;
            }, out var _);
            Assert.True(ok);
        })));

        await _writer.FlushAllAsync();

        var reloaded = new CollabTestRepo(_writer, _tempDir);
        reloaded.LoadFromDisk();
        var persisted = reloaded.GetById("counter");
        Assert.NotNull(persisted);
        Assert.Equal(40, persisted.Count);
        Assert.Equal(41, _repo.GetRevision("counter"));
    }

    [Fact]
    public async Task SaveWithMerge_PreservesConcurrentNonOverlappingEditsAndPersistsToDisk()
    {
        var initial = new CollabDoc { Id = "doc-merge", Title = "V0", Description = "Desc0" };
        _repo.Save(initial);

        var baseForBob = _repo.GetById("doc-merge")!.DeepClone()!;
        var bobDraft = baseForBob.DeepClone()!;

        // Alex saves a Title edit first
        var alexEdit = _repo.GetById("doc-merge")!.DeepClone()!;
        alexEdit.Title = "Alex Title";
        _repo.Save(alexEdit, originCircuitId: "circuit-alex");

        // Bob saves a Description edit based on stale V0
        bobDraft.Description = "Bob Description";
        _repo.SaveWithMerge(baseForBob, bobDraft, out var mergeResult, originCircuitId: "circuit-bob");

        Assert.True(mergeResult.HadConcurrentChanges);
        Assert.True(mergeResult.AutoMerged);
        Assert.Empty(mergeResult.ConflictingPaths);

        await _writer.FlushAllAsync();
        var reloaded = new CollabTestRepo(_writer, _tempDir);
        reloaded.LoadFromDisk();
        var finalDoc = reloaded.GetById("doc-merge");
        Assert.NotNull(finalDoc);
        Assert.Equal("Alex Title", finalDoc.Title);
        Assert.Equal("Bob Description", finalDoc.Description);
    }

    [Fact]
    public async Task SpokesUndoService_IsolatesScopesAndClearsIndependently()
    {
        var undo = new SpokesUndoService();
        var docA = "A0";
        var docB = "B0";

        undo.Record("Edit A", () => { docA = "A0"; return Task.CompletedTask; }, () => { docA = "A1"; return Task.CompletedTask; }, scopeKey: "Quote:1");
        docA = "A1";

        undo.Record("Edit B", () => { docB = "B0"; return Task.CompletedTask; }, () => { docB = "B1"; return Task.CompletedTask; }, scopeKey: "Quote:2");
        docB = "B1";

        Assert.True(undo.CanUndoScope("Quote:1"));
        Assert.True(undo.CanUndoScope("Quote:2"));

        await undo.UndoAsync("Quote:1");
        Assert.Equal("A0", docA);
        Assert.Equal("B1", docB);

        undo.Clear("Quote:1");
        Assert.False(undo.CanRedoScope("Quote:1"));
        Assert.True(undo.CanUndoScope("Quote:2"));
    }

    [Fact]
    public async Task SaveWithMerge_WhenEntityDeletedConcurrently_DoesNotResurrectRecord()
    {
        var initial = new CollabDoc { Id = "doc-del-race", Title = "Original" };
        _repo.Save(initial);
        var baseSnapshot = _repo.GetById("doc-del-race")!.DeepClone()!;
        var draft = baseSnapshot.DeepClone()!;
        draft.Title = "Stale Edit";

        _repo.Delete("doc-del-race");
        _repo.SaveWithMerge(baseSnapshot, draft, out var mergeResult);

        Assert.True(mergeResult.SkippedDeleted);
        Assert.Null(_repo.GetById("doc-del-race"));

        await _writer.FlushAllAsync();
        var reloaded = new CollabTestRepo(_writer, _tempDir);
        reloaded.LoadFromDisk();
        Assert.Null(reloaded.GetById("doc-del-race"));
    }

    [Fact]
    public void Employee_ThreeWayMerge_PreservesMultiRolePermissionGroupIdsWithoutLegacyClobber()
    {
        var baseEmp = new Spokes_Server.Core.Models.HR.Employee
        {
            Id = "emp-merge-roles",
            FirstName = "Alex",
            LastName = "Tremblay",
            PermissionGroupIds = ["grp-a", "grp-b"]
        };
        var localDraft = baseEmp.DeepClone()!;
        localDraft.LastName = "Martin";

        var remoteCurrent = baseEmp.DeepClone()!;
        remoteCurrent.PermissionGroupIds = ["grp-b", "grp-c"];

        var result = ThreeWayJsonMerger.Merge(baseEmp, localDraft, remoteCurrent);
        Assert.Equal("Martin", result.MergedEntity.LastName);
        Assert.Equal(["grp-b", "grp-c"], result.MergedEntity.PermissionGroupIds);
    }
}
