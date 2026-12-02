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
    public async Task Only_an_unambiguous_reference_is_resolved_by_the_index()
    {
        // The index answers only when it can name exactly one symbol; everything else must fall through to the
        // resolver, which ranks and reports. Two paths disagreeing about what "Charge" means would be worse than
        // either one being slow.
        var (graph, db) = await IndexedAsync();
        try
        {
            var index = new SqliteGraphQuery(db);

            Assert.Single(index.FindExact("PlaceOrder"));   // diagnostic: what does the exact tier see?
            Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", index.FindUnique("PlaceOrder")?.Id);
            // A reference written the way a documentation id is, and one written the way a listing shows it.
            var idForm = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";
            Assert.Equal(idForm, index.FindExact(idForm).SingleOrDefault()?.Id);
            Assert.Equal(idForm, index.FindUnique(idForm)?.Id);
            Assert.Equal(idForm, index.FindUnique("Shop.Orders.OrderService.PlaceOrder(decimal)")?.Id);

            // Type-qualified, which is what a listing shows and what callers actually type.
            Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", index.FindUnique("OrderService.PlaceOrder")?.Id);
            Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)",
                index.FindUnique("OrderService.PlaceOrder(decimal)")?.Id);

            Assert.Null(index.FindUnique("Charge"));                 // declared twice: ambiguous
            Assert.Null(index.FindUnique("NoSuchSymbolAnywhere"));    // nothing matches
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


    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Between_agrees_with_the_engine_including_the_no_path_case(int maxHops)
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var engine = new MemoryQueryEngine(graph);
            var index = new SqliteGraphQuery(db);
            var members = graph.NodesOfKind(NodeKind.Member).Select(n => n.Id).ToList();

            // Every ordered pair, not one interesting pair: the intersection rule is wrong in exactly the places
            // a hand-picked example never visits.
            foreach (var from in members)
            {
                foreach (var to in members)
                {
                    var expected = engine.GetSubgraphBetween(from, to, maxHops: maxHops);
                    var actual = index.Between(from, to, maxHops: maxHops);

                    Assert.Equal(expected.HasPath, actual.HasPath);
                    Assert.Equal(Ids(expected.Nodes), Ids(actual.Nodes));
                    Assert.Equal(
                        expected.Edges.Select(e => $"{e.SourceId}->{e.TargetId}:{e.Kind}").OrderBy(x => x),
                        actual.Edges.Select(e => $"{e.SourceId}->{e.TargetId}:{e.Kind}").OrderBy(x => x));
                }
            }
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Fact]
    public async Task Between_walks_every_edge_kind_when_asked_to()
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var engine = new MemoryQueryEngine(graph);
            var index = new SqliteGraphQuery(db);
            var all = Enum.GetValues<EdgeKind>();

            var from = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";
            var to = "M:Shop.Orders.INotifier.Notify(System.String)";

            var expected = engine.GetSubgraphBetween(from, to, all);
            var actual = index.Between(from, to, all);

            Assert.Equal(Ids(expected.Nodes), Ids(actual.Nodes));
            Assert.Equal(expected.Edges.Count, actual.Edges.Count);
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Fact]
    public async Task Neighborhood_agrees_bucket_for_bucket()
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var builder = new NeighborhoodBuilder(graph);
            var index = new SqliteGraphQuery(db);

            foreach (var node in graph.NodesOfKind(NodeKind.Member)
                         .Concat(graph.NodesOfKind(NodeKind.Type)).ToList())
            {
                var expected = builder.Build(node.Id);
                var actual = index.Neighborhood(node.Id);

                Assert.Equal(expected.Target.Id, actual.Target.Id);
                Assert.Equal(expected.DeclaringType?.Id, actual.DeclaringType?.Id);
                Assert.Equal(Ids(expected.Callers), Ids(actual.Callers));
                Assert.Equal(Ids(expected.Callees), Ids(actual.Callees));
                Assert.Equal(Ids(expected.Siblings), Ids(actual.Siblings));
                Assert.Equal(Ids(expected.BaseTypes), Ids(actual.BaseTypes));
                Assert.Equal(Ids(expected.References), Ids(actual.References));
                Assert.Equal(Ids(expected.ReferencedBy), Ids(actual.ReferencedBy));
                Assert.Equal(
                    expected.NamespacePeers.Select(n => n.Id).OrderBy(x => x),
                    actual.NamespacePeers.Select(n => n.Id).OrderBy(x => x));
            }
        }
        finally
        {
            File.Delete(db);
        }
    }

    [Theory]
    [InlineData("PlaceOrder")]
    [InlineData("Charge")]
    [InlineData("Order")]
    [InlineData("Notifier")]
    [InlineData("Shop.Orders")]
    [InlineData("ZzzNoSuchThing")]
    public async Task Find_ranks_the_same_symbols_the_same_way(string query)
    {
        var (graph, db) = await IndexedAsync();
        try
        {
            var engine = new MemoryQueryEngine(graph);
            var index = new SqliteGraphQuery(db);

            var expected = engine.FindSymbol(query, limit: 25);
            var actual = index.FindSymbol(query, limit: 25);

            // Same symbols, same scores, same top hit. The order *within* a tie is not part of the contract:
            // both paths compute the score as floating point, and accumulation order can differ in the last bit,
            // so comparing full sequences would test float noise rather than the ranking.
            Assert.Equal(
                expected.Select(h => $"{h.Score:F2} {h.Node.Id}").OrderBy(x => x, StringComparer.Ordinal),
                actual.Select(h => $"{h.Score:F2} {h.Node.Id}").OrderBy(x => x, StringComparer.Ordinal));

            if (expected.Count > 0 && expected[0].Score > expected[Math.Min(1, expected.Count - 1)].Score)
                Assert.Equal(expected[0].Node.Id, actual[0].Node.Id);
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
