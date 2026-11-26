using Meminerva.Core.Model;
using Meminerva.Core.Utilities;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

public class IncrementalTests
{
    private const string ChargeId = "M:Shop.Orders.OrderService.Charge(System.Decimal)";
    private const string PlaceOrderId = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";

    [Fact]
    public void Manifest_detects_added_modified_and_removed_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.cs"), "class A {}");
            var v1 = FileManifest.Scan(dir);

            Assert.Empty(FileManifest.Scan(dir).ChangedFiles(v1));

            File.WriteAllText(Path.Combine(dir, "a.cs"), "class A { int x; }");
            File.WriteAllText(Path.Combine(dir, "b.cs"), "class B {}");
            var v2 = FileManifest.Scan(dir);
            var changed = v2.ChangedFiles(v1);

            Assert.Contains("a.cs", changed);
            Assert.Contains("b.cs", changed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Merge_reuses_unchanged_summaries_and_drops_changed_ones()
    {
        var v1 = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        await new SummaryPipeline(v1, new DeterministicSummarizer()).RunAsync();
        Assert.True(v1.Summaries.ContainsKey($"{ChargeId}::{SummaryLayer.Domain}"));

        // Modified source changes PlaceOrder's body (and thus its hash) but not Charge's neighborhood.
        var v2 = new RoslynCodeIndexer().IndexCompilation(
            TestCompilation.Create(source: SampleSource.ModifiedCode), "SampleShop");

        var report = GraphMerge.CarryOver(v2, v1);

        Assert.True(v2.Summaries.ContainsKey($"{ChargeId}::{SummaryLayer.Technical}"));
        Assert.False(v2.Summaries.ContainsKey($"{PlaceOrderId}::{SummaryLayer.Technical}"));
        Assert.True(report.SummariesReused > 0);
        Assert.True(report.SummariesDropped > 0);
    }

    [Fact]
    public async Task Fast_path_reuses_graph_when_nothing_changed()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.cs"), "class A {}");
            var manifest = FileManifest.Scan(dir);
            var graph = new CodeGraph { Root = "prev" };

            var result = await new IncrementalIndexer()
                .IndexAsync(Path.Combine(dir, "fake.sln"), graph, manifest);

            Assert.True(result.ReusedAll);
            Assert.Same(graph, result.Graph);
            Assert.Equal(0, result.ChangedFiles);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private const string OrderBefore =
        "namespace Shop; public sealed class OrderService { public bool Charge(decimal a) => a > 0m; }";

    private const string OrderAfter =
        "namespace Shop; public sealed class OrderService { public bool Charge(decimal a) => a != 0m; }";

    private const string NotifierSource =
        "namespace Shop; public sealed class EmailNotifier { public void Notify(string m) { } }";

    [Fact]
    public void Incremental_extraction_rebuilds_only_the_changed_file()
    {
        var indexer = new RoslynCodeIndexer();
        var full = indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", OrderBefore), ("B.cs", NotifierSource)), "Shop");

        var notifier = full.Nodes.Values.Single(n => n.Name == "EmailNotifier");
        var charge = full.Nodes.Values.Single(n => n.Name == "Charge");

        var updated = indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", OrderAfter), ("B.cs", NotifierSource)),
            "Shop",
            changedFiles: new[] { "A.cs" },
            seed: full);

        // Untouched file: the very same node object survives, so nothing was re-derived.
        Assert.Same(notifier, updated.Nodes[notifier.Id]);

        // Changed file: freshly extracted, and it really saw the new source.
        var reExtracted = updated.Nodes[charge.Id];
        Assert.NotSame(charge, reExtracted);
        Assert.Contains("!= 0m", reExtracted.GetExcerpt());
    }

    [Fact]
    public async Task Incremental_extraction_keeps_summaries_of_untouched_files()
    {
        var indexer = new RoslynCodeIndexer();
        var graph = indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", OrderBefore), ("B.cs", NotifierSource)), "Shop");
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        var notifier = graph.Nodes.Values.Single(n => n.Name == "EmailNotifier");
        var charge = graph.Nodes.Values.Single(n => n.Name == "Charge");
        Assert.True(graph.Summaries.ContainsKey($"{notifier.Id}::{SummaryLayer.Domain}"));
        Assert.True(graph.Summaries.ContainsKey($"{charge.Id}::{SummaryLayer.Domain}"));

        indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", OrderAfter), ("B.cs", NotifierSource)),
            "Shop",
            changedFiles: new[] { "A.cs" },
            seed: graph);

        // The untouched type keeps its summaries, so no paid-for work is thrown away ...
        Assert.True(graph.Summaries.ContainsKey($"{notifier.Id}::{SummaryLayer.Domain}"));
        // ... while the re-extracted symbol is invalidated and will be regenerated.
        Assert.False(graph.Summaries.ContainsKey($"{charge.Id}::{SummaryLayer.Domain}"));
    }


    private const string CallerSource =
        "namespace Shop; public sealed class Caller { public bool Go() => new Helper().Work(); }";

    private const string HelperBefore =
        "namespace Shop; public sealed class Helper { public bool Work() => true; }";

    private const string HelperAfter =
        "namespace Shop; public sealed class Helper { public bool Work() => 1 == 1; }";

    [Fact]
    public void Incremental_extraction_keeps_edges_from_untouched_files_into_the_changed_one()
    {
        var indexer = new RoslynCodeIndexer();
        var graph = indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", CallerSource), ("B.cs", HelperBefore)), "Shop");

        var go = graph.Nodes.Values.Single(n => n.Name == "Go");
        var work = graph.Nodes.Values.Single(n => n.Name == "Work");
        Assert.Contains(graph.Outgoing(go.Id, EdgeKind.Calls), e => e.TargetId == work.Id);

        // A.cs is UNTOUCHED and is not re-walked, so its call edge into B.cs must survive.
        indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", CallerSource), ("B.cs", HelperAfter)),
            "Shop",
            changedFiles: new[] { "B.cs" },
            seed: graph);

        Assert.Contains(graph.Outgoing(go.Id, EdgeKind.Calls), e => e.TargetId == work.Id);
    }

    [Fact]
    public async Task Merge_carries_rollups_over_instead_of_rebuilding_them_every_time()
    {
        var v1 = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        await new SummaryPipeline(v1, new DeterministicSummarizer()).RunAsync();

        var orderService = v1.Nodes.Values.Single(n => n.Name == "OrderService");
        var rollupKey = $"{orderService.Id}::{SummaryLayer.Rollup}";
        Assert.True(v1.Summaries.ContainsKey(rollupKey));

        // A rollup's hash covers its *inputs* - the member summaries - not its owner's source, so
        // comparing it to the type's hash never matched and every rollup was dropped on every re-index.
        Assert.NotEqual(orderService.SourceHash, v1.Summaries[rollupKey].SourceHash);

        var v2 = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        var report = GraphMerge.CarryOver(v2, v1);

        Assert.True(v2.Summaries.ContainsKey(rollupKey), "the rollup was dropped instead of carried over");
        Assert.True(report.SummariesReused > 0);
    }

    private const string TwoMethodsBefore =
        "namespace Shop; public sealed class OrderService { public bool Charge(decimal a) => a > 0m; public bool Other(decimal a) => a < 9m; }";

    private const string TwoMethodsAfter =
        "namespace Shop; public sealed class OrderService { public bool Charge(decimal a) => a != 0m; public bool Other(decimal a) => a < 9m; }";

    [Fact]
    public async Task Account_reports_what_a_surgical_re_index_invalidated()
    {
        var indexer = new RoslynCodeIndexer();
        var graph = indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", TwoMethodsBefore), ("B.cs", NotifierSource)), "Shop");
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        // Snapshot first: the indexer mutates the graph it is handed as a seed, so once it returns its
        // live collection IS the result and the records it removed are already gone from it.
        var before = graph.Summaries.Values.ToList();
        Assert.True(before.Count > 0);

        // Only Charge's body changes, but summaries are removed per FILE - so Other's summaries go too,
        // even though its own hash is untouched. B.cs is not re-walked, so its summaries must survive.
        indexer.IndexCompilation(
            TestCompilation.CreateFrom(("A.cs", TwoMethodsAfter), ("B.cs", NotifierSource)),
            "Shop", changedFiles: new[] { "A.cs" }, seed: graph);

        var report = GraphMerge.Account(graph, before);

        Assert.True(report.SummariesDropped > 0, "the invalidated summaries went unreported");
        Assert.True(report.SummariesReused > 0);
        Assert.Equal(before.Count, report.SummariesReused + report.SummariesDropped);

        // The invariant the first version broke: a summary removed with its file was still counted as
        // fine because its owner had been re-extracted with an unchanged hash.
        Assert.True(report.SummariesReused <= graph.Summaries.Count,
            $"reused={report.SummariesReused} exceeds the {graph.Summaries.Count} the graph holds");
    }

}
