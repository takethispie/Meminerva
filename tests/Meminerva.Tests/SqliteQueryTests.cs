using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Query;
using Meminerva.Storage;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

/// <summary>
/// The SQLite side-car is a second implementation of the same questions, so the only test that matters is
/// parity: for every traversal the index answers, it must agree with the in-memory engine - same nodes, same
/// depth semantics. A faster answer that differs is worse than the slow one, because nothing about it looks
/// wrong.
/// </summary>
public class SqliteQueryTests
{
    private static async Task<(CodeGraph Graph, string Db)> IndexedAsync()
    {
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        var db = Path.Combine(Path.GetTempPath(), $"meminerva-query-{Guid.NewGuid():N}.sqlite");
        await new SqliteGraphStore(db).SaveAsync(graph);
        return (graph, db);
    }

    private static string[] Ids(IEnumerable<GraphNode> nodes) =>
        nodes.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Walk_agrees_with_the_in_memory_engine_at_every_depth(int depth)
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var engine = new MemoryQueryEngine(graph);
            var index = new SqliteGraphQuery(db);

            // Every member in the fixture, not just one: a traversal can agree on a hub and disagree on a leaf.
            foreach (var node in graph.NodesOfKind(NodeKind.Member).ToList())
            {
                Assert.Equal(Ids(engine.GetCallers(node.Id, depth)), Ids(index.Callers(node.Id, depth)));
                Assert.Equal(Ids(engine.GetCallees(node.Id, depth)), Ids(index.Callees(node.Id, depth)));
            }
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Fact]
    public async Task The_known_answer_is_still_the_known_answer()
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var index = new SqliteGraphQuery(db);
            var placeOrder = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";

            // PlaceOrder calls the implementation's Charge and the interface's Notify - resolved by the
            // compiler, not by name - and nothing in the fixture calls PlaceOrder itself.
            var callees = Ids(index.Callees(placeOrder));
            Assert.Equal(
                new[]
                {
                    "M:Shop.Orders.INotifier.Notify(System.String)",
                    "M:Shop.Orders.OrderService.Charge(System.Decimal)",
                },
                callees);
            Assert.Empty(index.Callers(placeOrder));
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Fact]
    public async Task A_name_that_matches_several_symbols_is_refused_not_picked()
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var index = new SqliteGraphQuery(db);

            // Charge is declared on the interface and on the implementation: the index must report both so the
            // caller can be told, exactly as the in-memory resolver does.
            var ambiguous = index.FindExact("Charge");
            Assert.Equal(2, ambiguous.Count);
            Assert.Contains(ambiguous, n => n.Id.StartsWith("M:Shop.Orders.IPaymentGateway"));
            Assert.Contains(ambiguous, n => n.Id.StartsWith("M:Shop.Orders.OrderService.Charge"));

            // A bare name resolves to one; a name nobody has resolves to none, which is what makes the CLI fall
            // back to fuzzy ranking instead of answering "not found".
            Assert.Single(index.FindExact("PlaceOrder"));
            Assert.Empty(index.FindExact("NoSuchSymbolAnywhere"));
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Fact]
    public async Task Names_with_a_parameter_list_resolve_as_well()
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var index = new SqliteGraphQuery(db);

            // The display name in every listing carries the signature, so people and models type it back.
            var byDisplay = index.FindExact("OrderService.PlaceOrder(decimal)");
            Assert.Single(byDisplay);
            Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", byDisplay[0].Id);
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Fact]
    public async Task Summaries_are_readable_for_one_owner_without_the_corpus()
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var pipeline = new SummaryPipeline(graph, new DeterministicSummarizer());
            await pipeline.RunAsync();
            await new SqliteGraphStore(db).SaveAsync(graph);

            var index = new SqliteGraphQuery(db);
            var summaries = index.SummariesOf("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)");

            Assert.NotEmpty(summaries);
            Assert.All(summaries, s => Assert.False(string.IsNullOrWhiteSpace(s.Text)));
        }
        finally
        {
            File.Delete(db);
        }
    }
}
