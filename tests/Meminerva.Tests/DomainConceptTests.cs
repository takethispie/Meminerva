
using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

public class DomainConceptTests
{
    private static CodeGraph Indexed() =>
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");

    private static IEnumerable<GraphEdge> LlmConceptEdges(CodeGraph graph) =>
        graph.Edges.Where(e => e.Kind is EdgeKind.ImplementsConcept or EdgeKind.InvokesConcept
                               && e.Provenance == Provenance.Llm);

    [Fact]
    public async Task Llm_concept_names_reach_the_graph()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub")).RunAsync();
        DomainConceptExtractor.Extract(graph);

        // StubChatClient answers every Domain summary with "Concept: Ordering".
        Assert.True(graph.Concepts.ContainsKey("C:ordering"), "the summarizer's concept name was discarded");
        Assert.NotEmpty(LlmConceptEdges(graph));
    }

    [Fact]
    public async Task Extract_is_idempotent_and_does_not_wipe_summarizer_concepts()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new LlmSummarizer(new StubChatClient(), "stub")).RunAsync();

        DomainConceptExtractor.Extract(graph);
        var afterFirst = graph.Concepts.Count;

        DomainConceptExtractor.Extract(graph);

        Assert.True(graph.Concepts.ContainsKey("C:ordering"));
        Assert.NotEmpty(LlmConceptEdges(graph));
        Assert.Equal(afterFirst, graph.Concepts.Count);
    }

    [Fact]
    public async Task Heuristic_still_extracts_when_no_summarizer_modelled_a_type()
    {
        var graph = Indexed();
        await new SummaryPipeline(graph, new DeterministicSummarizer()).RunAsync();
        DomainConceptExtractor.Extract(graph);

        // The deterministic summarizer is not recorded, so the name heuristic remains authoritative.
        Assert.Contains("C:order", graph.Concepts.Keys);
        Assert.Contains(graph.Edges, e => e.Kind == EdgeKind.ImplementsConcept && e.Provenance == Provenance.Heuristic);
    }

    [Fact]
    public void Concepts_are_recovered_from_summaries_generated_earlier()
    {
        var graph = Indexed();
        var owner = graph.NodesOfKind(NodeKind.Type).First(t => t.Name == "OrderService");

        // Simulate an index built before concept recording existed.
        graph.Summaries[$"{owner.Id}::{SummaryLayer.Domain}"] = new SummaryNode
        {
            OwnerId = owner.Id,
            Layer = SummaryLayer.Domain,
            Text = "OrderService handles charging and notifying.\nConcept: Payments",
            Model = "llm:stub",
            PromptVersion = "v2",
            SourceHash = owner.SourceHash ?? "",
        };

        DomainConceptExtractor.Extract(graph);

        Assert.True(graph.Concepts.ContainsKey("C:payments"),
            "a Concept line in an existing summary should still reach the graph");
    }

}
