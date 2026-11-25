using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Storage;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

public class SqliteStoreTests
{
    [Fact]
    public async Task Round_trips_a_full_graph_through_sqlite()
    {
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        DomainConceptExtractor.Extract(graph);

        var path = Path.Combine(Path.GetTempPath(), $"meminerva-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteGraphStore(path);
            await store.SaveAsync(graph);
            Assert.True(await store.ExistsAsync());

            var loaded = await store.LoadAsync();
            Assert.NotNull(loaded);

            Assert.Equal(graph.Nodes.Count, loaded!.Nodes.Count);
            Assert.Equal(graph.Edges.Count, loaded.Edges.Count);
            Assert.Equal(graph.Summaries.Count, loaded.Summaries.Count);
            Assert.Equal(graph.Concepts.Count, loaded.Concepts.Count);

            var placeOrder = loaded.Nodes.Values.First(n => n.Name == "PlaceOrder");
            Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", placeOrder.Id);
            Assert.Equal("Public", placeOrder.GetMeta("accessibility"));

            Assert.Contains(loaded.Outgoing(placeOrder.Id, EdgeKind.Calls),
                e => loaded.Node(e.TargetId)?.Name == "Charge");

            var summary = loaded.Summaries[$"{placeOrder.Id}::{SummaryLayer.Domain}"];
            Assert.False(string.IsNullOrWhiteSpace(summary.Text));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Diagnostics_survive_a_sqlite_round_trip()
    {
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        graph.Diagnostics.Add("Failure: project 'Broken' could not be loaded.");

        var path = Path.Combine(Path.GetTempPath(), $"meminerva-diag-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteGraphStore(path);
            await store.SaveAsync(graph);

            var loaded = await store.LoadAsync();

            Assert.NotNull(loaded);
            Assert.Contains("Broken", Assert.Single(loaded!.Diagnostics));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

}
