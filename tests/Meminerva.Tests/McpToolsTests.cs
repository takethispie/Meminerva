using Meminerva.Indexing;
using Meminerva.Mcp;
using Meminerva.Memory;
using Meminerva.Storage;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

/// <summary>Exercises the MCP tool surface directly (the server is a thin wrapper over it).</summary>
public class McpToolsTests
{
    private static async Task<(string Dir, MeminervaTools Tools)> SetupAsync()
    {
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        DomainConceptExtractor.Extract(graph);

        var dir = Path.Combine(Path.GetTempPath(), $"meminerva-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        await new JsonGraphStore(Path.Combine(dir, "graph.json")).SaveAsync(graph);
        return (dir, new MeminervaTools(new MeminervaIndex(dir)));
    }

    [Fact]
    public async Task Find_symbol_returns_symbols_with_usable_ids()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            var byType = tools.FindSymbol("OrderService");
            Assert.Contains("T:Shop.Orders.OrderService", byType);

            var byMember = tools.FindSymbol("PlaceOrder");
            Assert.Contains("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", byMember);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Get_subgraph_between_renders_roles_edges_and_rejects_a_typo()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            // Plain names, no M: syntax - the caller states what it means, not how the graph spells it.
            var text = tools.GetSubgraphBetween("PlaceOrder", "OrderService.Charge");

            Assert.Contains("2 nodes", text);
            Assert.Contains("Start", text);
            Assert.Contains("End", text);
            Assert.Contains("->", text);
            Assert.Contains("(Calls)", text);

            // A misspelled edge kind must fail loudly: answering the default question instead would return a
            // perfectly plausible subgraph to a different question than the one asked.
            var typo = tools.GetSubgraphBetween("T:Shop.Orders.OrderService", "T:Shop.Orders.EmailNotifier", edgeKinds: "calss");
            Assert.Contains("Unknown edge kind", typo);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Every_tool_that_takes_a_symbol_accepts_a_name()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            // The contract is "say which symbol you mean", not "spell its documentation id": none of these
            // should need a prior find_symbol round trip, and each must echo back the symbol it resolved to
            // so the caller can see what it got.
            // Render echoes the resolved symbol's display name, not its documentation id - which is the
            // friendlier thing to read, and the id is still listed per node below the header.
            Assert.Contains("Shop.Orders.OrderService.PlaceOrder", tools.GetCallees("PlaceOrder"));
            Assert.Contains("Shop.Orders.OrderService.PlaceOrder", tools.GetNeighborhood("PlaceOrder"));
            Assert.Contains("PlaceOrder", tools.GetMembers("OrderService"));

            // Charge exists on both the interface and the implementation, so a bare name must NOT resolve:
            // it comes back with the candidates, which is the whole point of not guessing.
            var ambiguous = tools.GetCallers("Charge");
            Assert.Contains("matches 2 symbols", ambiguous);
            // Charge is declared on IPaymentGateway and again on OrderService, so those are the two.
            Assert.Contains("M:Shop.Orders.IPaymentGateway.Charge", ambiguous);
            Assert.Contains("M:Shop.Orders.OrderService.Charge", ambiguous);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Get_callers_reports_dependents_for_impact_analysis()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            var text = tools.GetCallers("M:Shop.Orders.OrderService.Charge(System.Decimal)");
            Assert.Contains("PlaceOrder", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Get_members_lists_type_members()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            var text = tools.GetMembers("T:Shop.Orders.OrderService");
            Assert.Contains("PlaceOrder", text);
            Assert.Contains("Charge", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Get_neighborhood_includes_generated_summaries()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            var text = tools.GetNeighborhood("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)");
            Assert.Contains("Summaries:", text);
            Assert.Contains("[Domain]", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Recall_answers_with_summaries_even_without_embedding_metadata()
    {
        var (dir, tools) = await SetupAsync();
        try
        {
            var text = await tools.Recall("placing an order");
            Assert.Contains("Question: placing an order", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Missing_index_returns_an_actionable_message_instead_of_throwing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"meminerva-none-{Guid.NewGuid():N}");
        var tools = new MeminervaTools(new MeminervaIndex(dir));

        var text = tools.GraphStats();

        Assert.Contains("No index found", text);
        Assert.Contains("meminerva index", text);
    }
}
