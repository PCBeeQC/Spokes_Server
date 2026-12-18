using Spokes_Server.Core.Data;

namespace Spokes_Server.Tests.Core.Data;

public sealed class ThreeWayJsonMergerTests
{
    private sealed class SampleItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public decimal Hours { get; set; }
        public decimal Rate { get; set; }
    }

    private sealed class SampleAudit
    {
        public DateTime Timestamp { get; set; }
        public string Action { get; set; } = string.Empty;
        public string By { get; set; } = string.Empty;
    }

    private sealed class SampleDoc : IDataEntity
    {
        public string Id { get; set; } = "doc-1";
        public string Title { get; set; } = "Estimate";
        public string Notes { get; set; } = "";
        public decimal TaxRate { get; set; } = 0.14975m;
        public List<SampleItem> Rows { get; set; } = [];
        public List<SampleAudit> History { get; set; } = [];
        public List<string> Tags { get; set; } = [];
    }

    [Fact]
    public void Merge_NonOverlappingScalarAndKeyedRowChanges_AutoMergesWithoutConflict()
    {
        var baseDoc = new SampleDoc
        {
            Title = "Initial",
            Notes = "Base notes",
            Rows = [new SampleItem { Id = "r1", Name = "Design", Hours = 10, Rate = 100 }],
            Tags = ["alpha", "beta"]
        };

        var localDraft = new SampleDoc
        {
            Title = "Alex Updated Title",
            Notes = "Base notes",
            Rows =
            [
                new SampleItem { Id = "r1", Name = "Design", Hours = 14, Rate = 100 },
                new SampleItem { Id = "r2", Name = "Assembly", Hours = 8, Rate = 120 }
            ],
            Tags = ["alpha", "beta", "gamma"]
        };

        var remoteCurrent = new SampleDoc
        {
            Title = "Initial",
            Notes = "Sophie updated notes",
            Rows =
            [
                new SampleItem { Id = "r1", Name = "Design", Hours = 10, Rate = 115 },
                new SampleItem { Id = "r3", Name = "Testing", Hours = 5, Rate = 95 }
            ],
            Tags = ["alpha", "delta"]
        };

        var result = ThreeWayJsonMerger.Merge(baseDoc, localDraft, remoteCurrent);

        Assert.True(result.HadConcurrentChanges);
        Assert.True(result.AutoMerged);
        Assert.Empty(result.ConflictingPaths);

        Assert.Equal("Alex Updated Title", result.MergedEntity.Title);
        Assert.Equal("Sophie updated notes", result.MergedEntity.Notes);

        Assert.Equal(3, result.MergedEntity.Rows.Count);
        var r1 = Assert.Single(result.MergedEntity.Rows, r => r.Id == "r1");
        Assert.Equal(14, r1.Hours);
        Assert.Equal(115, r1.Rate);
        Assert.Contains(result.MergedEntity.Rows, r => r.Id == "r2" && r.Name == "Assembly");
        Assert.Contains(result.MergedEntity.Rows, r => r.Id == "r3" && r.Name == "Testing");

        Assert.Contains("alpha", result.MergedEntity.Tags);
        Assert.DoesNotContain("beta", result.MergedEntity.Tags);
        Assert.Contains("gamma", result.MergedEntity.Tags);
        Assert.Contains("delta", result.MergedEntity.Tags);
    }

    [Fact]
    public void Merge_KeyedRowDeletedLocally_RemovedWhenUntouchedRemotely()
    {
        var baseDoc = new SampleDoc
        {
            Rows =
            [
                new SampleItem { Id = "r1", Name = "Keep", Hours = 4, Rate = 100 },
                new SampleItem { Id = "r2", Name = "Remove", Hours = 2, Rate = 100 }
            ]
        };

        var local = new SampleDoc
        {
            Rows = [new SampleItem { Id = "r1", Name = "Keep", Hours = 4, Rate = 100 }]
        };

        var remote = new SampleDoc
        {
            Title = "Remote renamed",
            Rows =
            [
                new SampleItem { Id = "r1", Name = "Keep", Hours = 4, Rate = 100 },
                new SampleItem { Id = "r2", Name = "Remove", Hours = 2, Rate = 100 }
            ]
        };

        var result = ThreeWayJsonMerger.Merge(baseDoc, local, remote);

        Assert.True(result.AutoMerged);
        Assert.Equal("Remote renamed", result.MergedEntity.Title);
        var only = Assert.Single(result.MergedEntity.Rows);
        Assert.Equal("r1", only.Id);
    }

    [Fact]
    public void Merge_AppendOnlyHistory_PreservesBothSidesEntries()
    {
        var t0 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var baseDoc = new SampleDoc
        {
            History = [new SampleAudit { Timestamp = t0, Action = "Created", By = "Alex" }]
        };
        var local = new SampleDoc
        {
            History =
            [
                new SampleAudit { Timestamp = t0, Action = "Created", By = "Alex" },
                new SampleAudit { Timestamp = t0.AddMinutes(5), Action = "Edited", By = "Alex" }
            ]
        };
        var remote = new SampleDoc
        {
            History =
            [
                new SampleAudit { Timestamp = t0, Action = "Created", By = "Alex" },
                new SampleAudit { Timestamp = t0.AddMinutes(3), Action = "Reviewed", By = "Sophie" }
            ]
        };

        var result = ThreeWayJsonMerger.Merge(baseDoc, local, remote);

        Assert.True(result.AutoMerged);
        Assert.Equal(3, result.MergedEntity.History.Count);
        Assert.Contains(result.MergedEntity.History, h => h.Action == "Reviewed" && h.By == "Sophie");
        Assert.Contains(result.MergedEntity.History, h => h.Action == "Edited" && h.By == "Alex");
    }

    [Fact]
    public void Merge_SameScalarFieldModifiedDifferently_ReportsConflictAndPreservesLocal()
    {
        var baseDoc = new SampleDoc { Title = "Original" };
        var local = new SampleDoc { Title = "Alex Title" };
        var remote = new SampleDoc { Title = "Sophie Title" };

        var result = ThreeWayJsonMerger.Merge(baseDoc, local, remote);

        Assert.True(result.HadConcurrentChanges);
        Assert.False(result.AutoMerged);
        Assert.Contains("Title", result.ConflictingPaths);
        Assert.Equal("Alex Title", result.MergedEntity.Title);
    }
}
