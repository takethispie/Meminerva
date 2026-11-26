using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Query;
using Meminerva.Storage;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

public class SummaryTests
{
    private static CodeGraph Indexed() =>
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");

    private static GraphNode Find(CodeGraph g, string name) => g.Nodes.Values.First(n => n.Name == name);

    [Fact]
    public async Task Generates_summaries_for_all_layers()
    {
        var graph = Indexed();
        var pipeline = new SummaryPipeline(graph, new DeterministicSummarizer());

        var report = await pipeline.RunAsync();

        var placeOrder = Find(graph, "PlaceOrder");
        foreach (var layer in new[] { SummaryLayer.Technical, SummaryLayer.Implementation, SummaryLayer.Domain, SummaryLayer.Role })
        {
            Assert.True(graph.Summaries.ContainsKey($"{placeOrder.Id}::{layer}"), $"missing {layer}");
            Assert.False(string.IsNullOrWhiteSpace(graph.Summaries[$"{placeOrder.Id}::{layer}"].Text));
        }
        Assert.True(report.Generated > 0);
    }

    [Fact]
    public async Task Second_run_skips_unchanged_symbols()
    {
        var graph = Indexed();
        var pipeline = new SummaryPipeline(graph, new DeterministicSummarizer());

        var first = await pipeline.RunAsync();
        var second = await pipeline.RunAsync();

        Assert.True(first.Generated > 0);
        Assert.Equal(0, second.Generated);
        Assert.True(second.Skipped > 0);
    }

    [Fact]
    public async Task Rollups_are_generated_for_types()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        var orderService = Find(graph, "OrderService");
        Assert.True(graph.Summaries.ContainsKey($"{orderService.Id}::{SummaryLayer.Rollup}"));
    }

    [Fact]
    public async Task Member_domain_summaries_are_distinct_and_rollups_stay_bounded()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        var orderService = Find(graph, "OrderService");

        // Root cause of repetitive rollups: identical per-member domain text.
        var memberDomain = graph.Outgoing(orderService.Id, EdgeKind.Contains)
            .Select(e => graph.Node(e.TargetId))
            .Where(n => n is { Kind: NodeKind.Member })
            .Select(m => graph.Summaries[$"{m!.Id}::{SummaryLayer.Domain}"].Text)
            .ToList();
        Assert.Equal(memberDomain.Count, memberDomain.Distinct().Count());

        var rollup = graph.Summaries[$"{orderService.Id}::{SummaryLayer.Rollup}"].Text;
        Assert.Contains("OrderService.PlaceOrder", rollup);
        Assert.True(rollup.Length < 2000, $"rollup should stay bounded, was {rollup.Length} chars");
    }

    [Fact]
    public void Extracts_domain_concepts_from_type_names()
    {
        var graph = Indexed();
        DomainConceptExtractor.Extract(graph);

        Assert.Contains("C:order", graph.Concepts.Keys);
        Assert.Contains("C:emailnotifier", graph.Concepts.Keys);
    }

    [Fact]
    public async Task Semantic_search_finds_relevant_summary()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        DomainConceptExtractor.Extract(graph);

        var provider = new HashingEmbeddingProvider();
        var vectors = new VectorMemoryStore();
        var count = await EmbeddingIndexer.BuildAsync(graph, provider, vectors);
        Assert.True(count > 0);

        var engine = new MemoryQueryEngine(graph, vectors, provider);
        var hits = await engine.SearchSummariesAsync("charge payment order");

        Assert.NotEmpty(hits);
    }

    [Fact]
    public async Task Composite_query_returns_seeds_and_neighborhood()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        var provider = new HashingEmbeddingProvider();
        var vectors = new VectorMemoryStore();
        await EmbeddingIndexer.BuildAsync(graph, provider, vectors);

        var engine = new MemoryQueryEngine(graph, vectors, provider);
        var result = await engine.QueryAsync("what does placing an order do?");

        Assert.NotEmpty(result.Summaries);
        Assert.NotEmpty(result.Seeds);
    }

    [Fact]
    public async Task Implementation_summary_names_the_state_a_member_touches()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        var impl = graph.Summaries[$"{Find(graph, "PlaceOrder").Id}::{SummaryLayer.Implementation}"].Text;

        Assert.Contains("Touches state: _notifier", impl);
        // PlaceOrder only reads its own field, so nothing should land in the other buckets.
        Assert.DoesNotContain("Also reads:", impl);
        Assert.DoesNotContain("References methods:", impl);
    }

    [Fact]
    public async Task Field_summary_reports_who_uses_it()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        var domain = graph.Summaries[$"F:Shop.Orders.OrderService._notifier::{SummaryLayer.Domain}"].Text;

        Assert.Contains("Used by:", domain);
        Assert.Contains("PlaceOrder", domain);
    }


    [Fact]
    public async Task Pipeline_checkpoints_partial_progress()
    {
        var graph = Indexed();
        var flushes = 0;

        var pipeline = new SummaryPipeline(graph, new DeterministicSummarizer(),
            flush: _ => { flushes++; return Task.CompletedTask; });

        await pipeline.RunAsync(new SummaryPipelineOptions { FlushEvery = 1 });

        // A long run must be able to persist what it has already paid for.
        Assert.True(flushes > 0, "expected the flush hook to be called");
    }


    private const string PlaceOrder = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";

    [Fact]
    public async Task Same_summariser_resumes_without_regenerating()
    {
        var graph = Indexed();
        var llm = new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub"));

        var first = await llm.RunAsync();
        var resumed = await llm.RunAsync();

        Assert.True(first.Generated > 0);
        Assert.Equal(0, resumed.Generated);
    }

    [Fact]
    public async Task Overwriting_llm_summaries_with_a_free_summariser_is_blocked_until_forced()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub")).RunAsync();
        Assert.Equal("llm:stub", graph.Summaries[$"{PlaceOrder}::{SummaryLayer.Technical}"].Model);

        var deterministic = new SummaryPipeline(graph, new DeterministicSummarizer());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => deterministic.RunAsync());

        // The message must name the producer and the way out.
        Assert.Contains("--force", error.Message);
        Assert.Contains("llm:stub", error.Message);
        // And nothing may have been overwritten.
        Assert.Equal("llm:stub", graph.Summaries[$"{PlaceOrder}::{SummaryLayer.Technical}"].Model);

        var forced = await deterministic.RunAsync(new SummaryPipelineOptions { Force = true });
        Assert.True(forced.Generated > 0);
        Assert.Equal("deterministic", graph.Summaries[$"{PlaceOrder}::{SummaryLayer.Technical}"].Model);
    }

    [Fact]
    public async Task Upgrading_free_summaries_to_llm_needs_no_force()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        // Deterministic output is free to recompute, so upgrading it is not destructive.
        var upgraded = await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub")).RunAsync();

        Assert.True(upgraded.Generated > 0);
        Assert.Equal("llm:stub", graph.Summaries[$"{PlaceOrder}::{SummaryLayer.Technical}"].Model);
    }


    /// <summary>Measures how many calls were in flight at once, to prove they overlap.</summary>
    private sealed class ConcurrencyProbeSummarizer : ISummarizer
    {
        private readonly int _delayMs;
        private int _inFlight;
        private int _maxObserved;

        public ConcurrencyProbeSummarizer(int delayMs = 25) => _delayMs = delayMs;

        public string Name => "probe";
        public int MaxObserved => Volatile.Read(ref _maxObserved);

        public async Task<SummaryResult> SummarizeAsync(SummaryRequest request, CancellationToken ct = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var snapshot = Volatile.Read(ref _maxObserved);
                if (now <= snapshot) break;
                if (Interlocked.CompareExchange(ref _maxObserved, now, snapshot) == snapshot) break;
            }

            try { await Task.Delay(_delayMs, ct); }
            finally { Interlocked.Decrement(ref _inFlight); }

            return new SummaryResult { Text = "probe", Confidence = 0.5 };
        }
    }

    [Fact]
    public async Task Calls_overlap_up_to_the_configured_concurrency()
    {
        var probe = new ConcurrencyProbeSummarizer();

        await new SummaryPipeline(Indexed(), probe)
            .RunAsync(new SummaryPipelineOptions { MaxConcurrency = 4 });

        Assert.True(probe.MaxObserved > 1, $"expected overlapping calls, saw {probe.MaxObserved} in flight");
        Assert.True(probe.MaxObserved <= 4, $"exceeded the limit, saw {probe.MaxObserved} in flight");
    }

    [Fact]
    public async Task Concurrency_of_one_stays_strictly_sequential()
    {
        var probe = new ConcurrencyProbeSummarizer();

        await new SummaryPipeline(Indexed(), probe)
            .RunAsync(new SummaryPipelineOptions { MaxConcurrency = 1 });

        Assert.Equal(1, probe.MaxObserved);
    }

}
