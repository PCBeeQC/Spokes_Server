using Spokes_Server.Core.Helpers;
using Xunit;

namespace Spokes_Server.Tests.Core.Helpers;

public class AutocompleteSearchHelperTests
{
    private sealed record SampleItem(string Name, string? Client = null, string? Code = null);

    [Fact]
    public void Search_MatchesCaseAndAccentInsensitively_AcrossPrimaryAndSecondaryFields()
    {
        var items = new[]
        {
            new SampleItem("Montréal Robotics Upgrade", Client: "Client Alpha Inc.", Code: "PRJ-101"),
            new SampleItem("Québec Conveyor Line", Client: "Northstar Corp.", Code: "PRJ-202"),
            new SampleItem("Toronto Warehouse", Client: "Acme Demo Inc.", Code: "PRJ-303")
        };

        var accentMatch = AutocompleteSearchHelper.Search(
            items,
            "montreal",
            i => i.Name,
            i => [i.Client, i.Code]);
        Assert.Single(accentMatch.Items);
        Assert.Equal(1, accentMatch.TotalCount);
        Assert.Equal("PRJ-101", accentMatch.Items[0].Code);

        var multiTokenCrossField = AutocompleteSearchHelper.Search(
            items,
            "quebec northstar",
            i => i.Name,
            i => [i.Client, i.Code]);
        Assert.Single(multiTokenCrossField.Items);
        Assert.Equal("PRJ-202", multiTokenCrossField.Items[0].Code);
    }

    [Fact]
    public void Search_RanksExactThenPrefixThenContainsThenSecondaryMatches()
    {
        var items = new[]
        {
            new SampleItem("Secondary Hit", Client: "Alpha Holdings"),
            new SampleItem("Project Alpha Sub", Client: "Other"),
            new SampleItem("Alpha Core", Client: "Other"),
            new SampleItem("Alpha", Client: "Other")
        };

        var page = AutocompleteSearchHelper.Search(
            items,
            "alpha",
            i => i.Name,
            i => [i.Client]);

        Assert.Equal(4, page.TotalCount);
        Assert.Equal(["Alpha", "Alpha Core", "Project Alpha Sub", "Secondary Hit"], page.Items.Select(i => i.Name).ToArray());
    }

    [Fact]
    public void Search_CapsReturnedItems_WhilePreservingExactTotalCount()
    {
        var items = Enumerable.Range(1, 120)
            .Select(i => new SampleItem($"Project {i:D3}"))
            .ToList();

        var emptyQueryPage = AutocompleteSearchHelper.Search(items, null, i => i.Name, maxItems: 50);
        Assert.Equal(50, emptyQueryPage.Items.Count);
        Assert.Equal(120, emptyQueryPage.TotalCount);
        Assert.Equal("Project 001", emptyQueryPage.Items[0].Name);

        var filteredPage = AutocompleteSearchHelper.Search(items, "Project", i => i.Name, maxItems: 50);
        Assert.Equal(50, filteredPage.Items.Count);
        Assert.Equal(120, filteredPage.TotalCount);
    }

    [Fact]
    public void Search_PreservesInputOrderOnEmptyQuery_WhenRequested()
    {
        var items = new[]
        {
            new SampleItem("Zebra"),
            new SampleItem("Alpha"),
            new SampleItem("Middle")
        };

        var preserved = AutocompleteSearchHelper.Search(items, "", i => i.Name, preserveInputOrderOnEmptyQuery: true);
        Assert.Equal(["Zebra", "Alpha", "Middle"], preserved.Items.Select(i => i.Name).ToArray());

        var sorted = AutocompleteSearchHelper.Search(items, "", i => i.Name, preserveInputOrderOnEmptyQuery: false);
        Assert.Equal(["Alpha", "Middle", "Zebra"], sorted.Items.Select(i => i.Name).ToArray());
    }

    [Fact]
    public void Search_RespectsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var items = new[] { new SampleItem("Alpha") };

        Assert.Throws<OperationCanceledException>(() =>
            AutocompleteSearchHelper.Search(items, "alpha", i => i.Name, cancellationToken: cts.Token));
    }
}
