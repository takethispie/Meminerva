using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Query;
using Meminerva.Storage;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

public class RetrievalTests
{
    private const string ChargeId = "M:Shop.Orders.OrderService.Charge(System.Decimal)";
    private const string PlaceOrderId = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";

    private static CodeGraph Indexed() =>
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");

    private static async Task<CodeGraph> SummarizedAsync()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        return graph;
    }

    [Fact]
    public void Tokenizer_splits_camel_case_so_symbol_names_are_searchable()
    {
        var terms = TextTokenizer.Tokenize("MemoryQueryEngine.FindSymbol").ToList();

        Assert.Contains("memory", terms);
        Assert.Contains("query", terms);
        Assert.Contains("engine", terms);
        Assert.Contains("find", terms);
        Assert.Contains("symbol", terms);
    }

    [Fact]
    public void Bm25_ranks_documents_with_more_query_terms_higher_and_drops_non_matches()
    {
        var documents = new List<(string Key, string Text)>
        {
            ("a", "charges the customer through the gateway"),
            ("b", "notifies the customer by email"),
            ("c", "unrelated text about parsing"),
        };

        var ranked = Bm25.Rank("charges customer gateway", documents, 3);

        Assert.Equal("a", ranked[0].Key);
        Assert.DoesNotContain(ranked, r => r.Key == "c");
    }

    [Fact]
    public async Task Reranker_puts_the_name_matching_symbol_first()
    {
        var graph = await SummarizedAsync();
        var engine = new MemoryQueryEngine(graph);

        var hits = await engine.SearchSummariesAsync("PlaceOrder");

        Assert.NotEmpty(hits);
        Assert.Equal(PlaceOrderId, hits[0].Summary.OwnerId);
    }

    /// <summary>Returns a vector aligned to one fixed direction, so only one summary matches.</summary>
    private sealed class FixedEmbeddingProvider : IEmbeddingProvider
    {
        public string Name => "fixed";
        public int Dimensions => 4;
        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default) =>
            Task.FromResult(new[] { 1f, 0f, 0f, 0f });
    }

    [Fact]
    public async Task Hybrid_search_keeps_vector_only_candidates_alongside_lexical_ones()
    {
        var graph = await SummarizedAsync();

        // The vector store knows only about Charge; the query only matches the notifier lexically.
        var vectors = new VectorMemoryStore();
        vectors.Add(ChargeId, SummaryLayer.Domain, new[] { 1f, 0f, 0f, 0f });
        var engine = new MemoryQueryEngine(graph, vectors, new FixedEmbeddingProvider());

        const string query = "email delivery";
        var lexicalOnly = engine.SearchSummaries(query);
        var hybrid = await engine.SearchSummariesAsync(query, limit: 10);

        Assert.DoesNotContain(lexicalOnly, h => h.Summary.OwnerId == ChargeId);
        Assert.Contains(hybrid, h => h.Summary.OwnerId == ChargeId);        // contributed by the vector ranker
        Assert.Contains(hybrid, h => h.Summary.Text.Contains("EmailNotifier", StringComparison.OrdinalIgnoreCase));
    }
}
