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
        var embeddedReport = await EmbeddingIndexer.BuildAsync(graph, provider, vectors);
        Assert.True(embeddedReport.Generated > 0);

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
        var batches = new List<int>();
        var persisted = new List<string>();

        var pipeline = new SummaryPipeline(graph, new DeterministicSummarizer(),
            flush: batch =>
            {
                batches.Add(batch.Count);
                persisted.AddRange(batch.Select(s => s.Key));
                return Task.CompletedTask;
            });

        await pipeline.RunAsync(new SummaryPipelineOptions { FlushEvery = 1 });

        // A long run must be able to persist what it has already paid for...
        Assert.NotEmpty(batches);

        // ...and each checkpoint must cost what it writes, not what the graph weighs: the batches together are
        // exactly the corpus produced, so nothing is written twice and nothing is left out. Rollups are the
        // exception by design - they are composed after the parallel phase from the member summaries, so they
        // ride the final full save instead of being checkpointed one at a time.
        var generated = graph.Summaries.Values.Where(s => s.Layer != SummaryLayer.Rollup).ToList();
        Assert.Equal(generated.Count, persisted.Count);
        Assert.Equal(generated.Count, persisted.Distinct().Count());
        Assert.All(batches, n => Assert.True(n <= generated.Count));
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

    [Theory]
    [InlineData(SummaryLayer.Technical)]
    [InlineData(SummaryLayer.Implementation)]
    [InlineData(SummaryLayer.Domain)]
    [InlineData(SummaryLayer.Role)]
    public async Task Every_layer_prompt_asks_for_a_closing_evidence_line(SummaryLayer layer)
    {
        var graph = Indexed();
        var client = new StubChatClient();

        await new SummaryPipeline(graph, new LlmSummarizer(client, "stub"))
            .RunAsync(new SummaryPipelineOptions { Layers = new[] { layer } });

        Assert.NotEmpty(client.Requests);

        // The directive must reach the model for every layer, not just Domain.
        foreach (var request in client.Requests)
        {
            var sent = string.Concat(request.Select(m => m.Text ?? ""));
            Assert.Contains("Evidence:", sent);
            Assert.Contains("square brackets", sent);
        }
    }

    [Fact]
    public async Task The_evidence_line_becomes_the_stored_citations()
    {
        var graph = Indexed();
        var client = new StubChatClient(
            "Charges the customer, then notifies them.\n" +
            "Evidence: [M:Shop.Orders.OrderService.Charge(System.Decimal)], [M:Shop.Orders.INotifier]");

        await new SummaryPipeline(graph, new LlmSummarizer(client, "stub")).RunAsync();

        var summary = graph.Summaries[$"{PlaceOrder}::{SummaryLayer.Technical}"];
        Assert.Equal(
            new[] { "M:Shop.Orders.OrderService.Charge(System.Decimal)", "M:Shop.Orders.INotifier" },
            summary.CitedSymbols);
    }

    [Fact]
    public void Citations_fall_back_to_inline_brackets_when_there_is_no_evidence_line()
    {
        Assert.Equal(
            new[] { "M:A.B.C()", "P:A.B.D" },
            PromptBuilder.ExtractCitations("Uses [M:A.B.C()] and [P:A.B.D] throughout."));
    }

    [Fact]
    public void An_evidence_line_without_brackets_still_yields_citations()
    {
        // Observed in a real corpus: the model writes the line but drops the brackets it was asked
        // for, and the evidence was being discarded entirely.
        Assert.Equal(
            new[] { "M:A.B.C()", "P:A.B.D" },
            PromptBuilder.ExtractCitations("Prose about the symbol.\nEvidence: M:A.B.C(), P:A.B.D"));
    }

    [Fact]
    public void An_id_carrying_its_own_parameter_list_is_not_split()
    {
        Assert.Equal(
            new[] { "M:A.B.C(System.String, System.Int32)" },
            PromptBuilder.ExtractCitations("Prose.\nEvidence: M:A.B.C(System.String, System.Int32)"));
    }

    [Fact]
    public void An_evidence_line_naming_no_symbol_yields_nothing()
    {
        Assert.Empty(PromptBuilder.ExtractCitations("Prose.\nEvidence: none available"));
    }

    [Fact]
    public void Recovery_fills_citations_from_text_that_is_already_stored()
    {
        var graph = Indexed();
        graph.Summaries["k"] = new SummaryNode
        {
            OwnerId = "x",
            Layer = SummaryLayer.Domain,
            Text = "Prose.\nEvidence: M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)",
        };

        var report = CitationRecovery.Recover(graph);

        Assert.Equal(1, report.Reparsed);
        Assert.Contains("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)",
            graph.Summaries["k"].CitedSymbols);

        // Running it again must not keep "recovering" the same thing.
        Assert.Equal(0, CitationRecovery.Recover(graph).Reparsed);
    }

    [Fact]
    public void Recovery_corrects_a_wrong_id_prefix_when_one_node_answers_to_the_name()
    {
        var graph = Indexed();
        var node = graph.Nodes.Values
            .GroupBy(n => n.Id[(n.Id.IndexOf(':') + 1)..])
            .First(g => g.Count() == 1)
            .Single();

        var namePart = node.Id[(node.Id.IndexOf(':') + 1)..];
        var wrong = $"M:{namePart}";
        Assert.False(graph.Nodes.ContainsKey(wrong));

        graph.Summaries["k"] = new SummaryNode
        {
            OwnerId = node.Id,
            Layer = SummaryLayer.Technical,
            Text = "prose",
            CitedSymbols = { wrong },
        };

        var report = CitationRecovery.Recover(graph);

        Assert.Equal(1, report.Canonicalised);
        Assert.Contains(node.Id, graph.Summaries["k"].CitedSymbols);
    }

    [Fact]
    public void Recovery_never_guesses_when_a_name_is_shared_by_several_nodes()
    {
        var graph = Indexed();
        graph.Nodes["T:Amb.Pair"] = new GraphNode { Id = "T:Amb.Pair", Kind = NodeKind.Type, Name = "Pair", FullName = "Amb.Pair" };
        graph.Nodes["P:Amb.Pair"] = new GraphNode { Id = "P:Amb.Pair", Kind = NodeKind.Member, Name = "Pair", FullName = "Amb.Pair" };

        graph.Summaries["k"] = new SummaryNode
        {
            OwnerId = "T:Amb.Pair",
            Layer = SummaryLayer.Technical,
            Text = "prose",
            CitedSymbols = { "M:Amb.Pair" },
        };

        var report = CitationRecovery.Recover(graph);

        Assert.Equal(0, report.Canonicalised);
        Assert.Contains("M:Amb.Pair", graph.Summaries["k"].CitedSymbols);   // left exactly as written
    }

    [Fact]
    public void The_evidence_line_wins_over_stray_brackets_in_the_prose()
    {
        // Without this, prose like [see below] would be recorded as a cited symbol.
        var text = "The value [see below] is used for indexing.\nEvidence: [M:A.B.C()]";
        Assert.Equal(new[] { "M:A.B.C()" }, PromptBuilder.ExtractCitations(text));
    }

    [Fact]
    public async Task Rollups_are_rebuilt_when_the_prompt_version_changes()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        Assert.Contains(graph.Summaries.Keys, k => k.EndsWith("::Rollup", StringComparison.Ordinal));

        // Unchanged: nothing to do.
        var unchanged = await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        Assert.Equal(0, unchanged.RollupsGenerated);

        // A prompt change rewrites the members the rollups are built from, so they must be rebuilt
        // too - otherwise they describe text that no longer exists.
        var bumped = await new SummaryPipeline(graph, new DeterministicSummarizer())
            .RunAsync(new SummaryPipelineOptions { PromptVersion = "v-next" });

        Assert.True(bumped.RollupsGenerated > 0, "rollups were left stale after a prompt version change");
    }

    [Fact]
    public async Task Rollup_is_rebuilt_when_the_member_summaries_appear()
    {
        var graph = Indexed();
        var orderService = Find(graph, "OrderService");
        var key = $"{orderService.Id}::{SummaryLayer.Rollup}";

        // The exact state the bug left behind: a rollup written by an early run, before its members
        // had summaries. It carries the type's own source hash, which does not move when a member is
        // summarized, so the old guard treated it as current forever and the stub became permanent.
        // The pipeline's own version, so the test isolates the hash condition it is meant to pin: a
        // hardcoded version would make it pass on a version mismatch instead of on the bug.
        var options = new SummaryPipelineOptions();
        graph.Summaries[key] = new SummaryNode
        {
            OwnerId = orderService.Id,
            Layer = SummaryLayer.Rollup,
            Text = "OrderService (Class). No member summaries available.",
            Model = "rollup",
            PromptVersion = options.PromptVersion,
            SourceHash = orderService.SourceHash ?? "",
            GeneratedAt = DateTimeOffset.UtcNow,
            Confidence = 0.5,
        };

        var report = await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync(options);

        Assert.True(report.RollupsGenerated > 0, "the stale rollup was not rebuilt");
        Assert.DoesNotContain("No member summaries available", graph.Summaries[key].Text);
    }

    [Fact]
    public async Task Rollup_is_not_rebuilt_when_its_members_are_unchanged()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        // The other half of the contract: hashing the inputs must not make every rollup rebuild on
        // every run, which would rewrite the whole layer each time for no reason.
        var second = await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        Assert.Equal(0, second.RollupsGenerated);
    }

    /// <summary>
    /// The shape observed in production: the model opens by reproducing the task and the format
    /// template, filling the placeholders in, and only then gives the description.
    /// </summary>
    private const string EchoedAnswer =
        "**Task:** Describe WHAT business capability or domain concept this represents, using the " +
        "neighborhood. Finish with these two lines, in this order:\n" +
        "Evidence: [T], [M]\n" +
        "Concept: Indexing Options Management\n" +
        "\n" +
        "**Explanation:**\n" +
        "- The `IndexingOptions` class holds the settings that drive indexing.\n" +
        "\n" +
        "Evidence: [T:SampleShop.IndexingOptions]\n" +
        "Concept: Indexing";

    [Fact]
    public void NormalizeAnswer_strips_an_echoed_prompt_and_keeps_the_payload()
    {
        var normalized = PromptBuilder.NormalizeAnswer(EchoedAnswer);

        Assert.DoesNotContain("Describe WHAT business capability", normalized);
        Assert.DoesNotContain("Finish with these two lines", normalized);
        Assert.DoesNotContain("**Task:**", normalized);
        // The template's filled-in copy must not survive: it is what a reader - and a 200-character
        // rollup - would otherwise meet first.
        Assert.DoesNotContain("Indexing Options Management", normalized);

        Assert.Contains("holds the settings that drive indexing", normalized);
        Assert.EndsWith("Concept: Indexing", normalized);
    }

    [Fact]
    public void NormalizeAnswer_leaves_a_clean_answer_untouched()
    {
        var clean = "Charges the customer, then notifies them.\n" +
                    "Evidence: [M:Shop.Orders.OrderService.Charge(System.Decimal)]";

        Assert.Equal(clean, PromptBuilder.NormalizeAnswer(clean));
    }

    [Fact]
    public async Task An_echoed_answer_cites_what_the_model_meant_not_the_template()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(EchoedAnswer), "stub")).RunAsync();

        var written = graph.Summaries.Values.Where(s => s.Model.StartsWith("llm")).ToList();
        Assert.All(written, s => Assert.DoesNotContain("Describe WHAT business capability", s.Text));

        var cited = written.SelectMany(s => s.CitedSymbols).Distinct().ToList();
        Assert.Contains("T:SampleShop.IndexingOptions", cited);
        Assert.DoesNotContain("T", cited);
        Assert.DoesNotContain("M", cited);
    }

    [Fact]
    public async Task The_domain_prompt_no_longer_offers_its_template_as_bare_lines()
    {
        var graph = Indexed();
        var stub = new StubChatClient(EchoedAnswer);
        await new SummaryPipeline(graph, new LlmSummarizer(stub, "stub")).RunAsync();

        var user = stub.Requests.Select(m => m[1].Text ?? "").First(t => t.Contains("Domain summary"));

        Assert.Contains("```text", user);                  // the required lines are fenced, not bare prose
        Assert.Contains("Do not repeat", user);
        Assert.EndsWith("## Your answer", user.TrimEnd()); // and the model is told where the answer starts
    }

    [Fact]
    public void Re_parsing_a_polluted_summary_prefers_the_models_own_closing_line()
    {
        // Stored v3 summaries were never normalized, so re-deriving citations from them (the
        // `reparse-citations` path) still meets the template's line first. The later line is the one
        // the model wrote after answering.
        var text = "Evidence: [id], [id]\nConcept: Template Name\n\nreal content\n\n" +
                   "Evidence: [M:Shop.Orders.OrderService.Charge(System.Decimal)]\nConcept: Ordering";

        Assert.Equal(new[] { "M:Shop.Orders.OrderService.Charge(System.Decimal)" },
            PromptBuilder.ExtractCitations(text));
        Assert.Equal("Ordering", PromptBuilder.LabelledValue(text, "Concept"));
    }

    [Fact]
    public async Task Grounding_report_ignores_producers_that_are_not_supposed_to_cite()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        // The deterministic summarizer fills CitedSymbols structurally and rollups carry none, so
        // scoring either would make coverage mean nothing.
        Assert.Equal(0, GroundingReport.Build(graph).Summaries);
    }

    [Fact]
    public async Task Grounding_report_splits_uncited_into_recoverable_and_hopeless()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub")).RunAsync();

        var report = GroundingReport.Build(graph);
        var written = graph.Summaries.Values.Where(s => s.Model.StartsWith("llm")).ToList();

        Assert.Equal(written.Count, report.Summaries);
        Assert.Equal(written.Count(s => s.CitedSymbols.Count > 0), report.Cited);
        Assert.Equal(report.Summaries, report.Cited + report.Fixable + report.Unfixable);
    }

    [Fact]
    public async Task Grounding_report_can_score_a_single_prompt_version()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub"))
            .RunAsync(new SummaryPipelineOptions { PromptVersion = "v-old" });

        Assert.True(GroundingReport.Build(graph).Summaries > 0);
        // A version nothing was written at scores nothing, rather than reporting the corpus average.
        Assert.Equal(0, GroundingReport.Build(graph, "v-new").Summaries);
        Assert.Equal(GroundingReport.Build(graph).Summaries, GroundingReport.Build(graph, "v-old").Summaries);
    }

    [Fact]
    public async Task Grounding_report_classifies_an_uncited_reply_as_recoverable()
    {
        var graph = Indexed();
        // A reply carrying no citations at all: the report must say whether those gaps were
        // recoverable, not merely how many there were.
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient("Describes the symbol."), "stub"))
            .RunAsync();

        var report = GroundingReport.Build(graph);

        Assert.True(report.Summaries > 0);
        Assert.Equal(0, report.Cited);
        Assert.True(report.Fixable > 0, "most summaries had ids in their prompt, so the gap is recoverable");
        Assert.Equal(report.Summaries, report.Cited + report.Fixable + report.Unfixable);
    }

    [Fact]
    public async Task Grounding_report_counts_a_citing_reply_as_covered()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub")).RunAsync();

        var report = GroundingReport.Build(graph);

        Assert.True(report.Summaries > 0);
        Assert.Equal(report.Summaries, report.Cited);   // the default stub cites on every reply
        Assert.Equal(0, report.Fixable);
    }

    /// <summary>Counts requests and the texts each carried, so batching is observable.</summary>
    private sealed class CountingEmbeddingProvider : IEmbeddingProvider
    {
        private readonly int _failAbove;

        public CountingEmbeddingProvider(int failAbove = int.MaxValue) => _failAbove = failAbove;

        public string Name => "counting";
        public int Dimensions => 4;

        /// <summary>How many texts each request carried, failures included.</summary>
        public List<int> Calls { get; } = new();

        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            Calls.Add(1);
            return Task.FromResult(Vector(text));
        }

        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
        {
            Calls.Add(texts.Count);
            if (texts.Count > _failAbove)
                throw new InvalidOperationException($"provider rejects {texts.Count} inputs");
            return Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Vector).ToList());
        }

        /// <summary>Text-dependent, so a reused vector is distinguishable from a stale one.</summary>
        private static float[] Vector(string text) =>
            new[] { (float)text.Length, text.Length > 0 ? text[0] : 0f, 1f, 0f };
    }

    private static async Task<(CodeGraph Graph, CountingEmbeddingProvider Provider, VectorMemoryStore Vectors)>
        EmbeddedAsync(int batchSize = 8, int failAbove = int.MaxValue)
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();

        var provider = new CountingEmbeddingProvider(failAbove);
        var vectors = new VectorMemoryStore();
        await EmbeddingIndexer.BuildAsync(graph, provider, vectors, new EmbeddingIndexOptions { BatchSize = batchSize });

        return (graph, provider, vectors);
    }

    [Fact]
    public async Task Embedding_sends_many_texts_per_call_instead_of_one()
    {
        var (graph, provider, vectors) = await EmbeddedAsync(batchSize: 8);

        Assert.Equal(graph.Summaries.Count, vectors.Count);
        Assert.True(provider.Calls.Count < graph.Summaries.Count / 2,
            $"{provider.Calls.Count} requests for {graph.Summaries.Count} summaries");
        Assert.All(provider.Calls, n => Assert.True(n > 1, $"a request carried only {n} text(s)"));
    }

    [Fact]
    public async Task Re_embedding_an_unchanged_graph_reuses_everything_and_makes_no_request()
    {
        var (graph, provider, vectors) = await EmbeddedAsync();
        provider.Calls.Clear();

        var again = await EmbeddingIndexer.BuildAsync(graph, provider, vectors,
            new EmbeddingIndexOptions { BatchSize = 8 });

        Assert.Equal(0, again.Generated);
        Assert.Equal(graph.Summaries.Count, again.Reused);
        Assert.Equal(0, again.Removed);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Changing_one_summary_re_embeds_only_that_summary()
    {
        var (graph, provider, vectors) = await EmbeddedAsync();
        provider.Calls.Clear();

        graph.Summaries.Values.First().Text += " (revised)";

        var again = await EmbeddingIndexer.BuildAsync(graph, provider, vectors,
            new EmbeddingIndexOptions { BatchSize = 8 });

        Assert.Equal(1, again.Generated);
        Assert.Equal(graph.Summaries.Count - 1, again.Reused);
    }

    [Fact]
    public async Task Vectors_for_summaries_that_no_longer_exist_are_pruned()
    {
        var (graph, provider, vectors) = await EmbeddedAsync();
        var before = vectors.Count;

        graph.Summaries.Remove(graph.Summaries.Keys.First());

        var again = await EmbeddingIndexer.BuildAsync(graph, provider, vectors);

        Assert.Equal(1, again.Removed);
        Assert.Equal(before - 1, vectors.Count);
    }

    [Fact]
    public async Task A_rejected_batch_is_split_rather_than_lost()
    {
        // The provider refuses anything above 2 inputs, so the indexer must halve until it fits.
        var (graph, provider, vectors) = await EmbeddedAsync(batchSize: 64, failAbove: 2);

        Assert.Equal(graph.Summaries.Count, vectors.Count);
        Assert.Contains(provider.Calls, n => n > 2);    // requests the provider rejected were made...
        Assert.Contains(provider.Calls, n => n <= 2);   // ...and the halves that fitted succeeded
    }

}
