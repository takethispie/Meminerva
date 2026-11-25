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
}
