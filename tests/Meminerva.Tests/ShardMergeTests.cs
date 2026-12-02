using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Storage;

namespace Meminerva.Tests;

/// <summary>
/// Merging shard runs is the step that decides whether parallel summarisation is safe. The only interesting
/// questions are: does a paid summary survive exactly when it is still true, and does anything about the merge
/// get decided silently.
/// </summary>
public class ShardMergeTests
{
    private static CodeGraph Base(params (string id, string hash)[] symbols)
    {
        var graph = new CodeGraph();
        foreach (var (id, hash) in symbols)
            graph.AddNode(new GraphNode
            {
                Id = id, Kind = NodeKind.Member, Name = id, FullName = id, SourceHash = hash,
            });
        graph.RebuildIndexes();
        return graph;
    }

    private static SummaryNode Summary(string ownerId, SummaryLayer layer, string sourceHash) => new()
    {
        OwnerId = ownerId, Layer = layer, SourceHash = sourceHash, Text = $"about {ownerId}",
    };

    [Fact]
    public void A_summary_survives_exactly_while_its_owner_still_matches()
    {
        var target = Base(("A", "h1"), ("B", "h2"));
        var shard = Base(("A", "h1"), ("B", "h2"));
        shard.Summaries["A::Technical"] = Summary("A", SummaryLayer.Technical, "h1");     // still true
        shard.Summaries["B::Domain"] = Summary("B", SummaryLayer.Domain, "OLD");          // owner moved
        shard.Summaries["Gone::Role"] = Summary("Gone", SummaryLayer.Role, "h9");         // owner deleted
        shard.Summaries["A::Rollup"] = Summary("A", SummaryLayer.Rollup, "h1");           // partial by shard

        var report = GraphMerge.MergeShards(target, new[] { shard });

        Assert.Equal(1, report.SummariesCarried);
        Assert.Equal(1, report.SummariesStale);
        Assert.Equal(1, report.SummariesOrphaned);
        Assert.Equal(1, report.RollupsSkipped);
        Assert.Contains("A::Technical", target.Summaries.Keys);
        Assert.DoesNotContain("B::Domain", target.Summaries.Keys);
        Assert.DoesNotContain("Gone::Role", target.Summaries.Keys);
        Assert.DoesNotContain("A::Rollup", target.Summaries.Keys);
    }

    [Fact]
    public void Two_shards_contribute_disjoint_halves_of_the_corpus()
    {
        var target = Base(("A", "h"), ("B", "h"), ("C", "h"), ("D", "h"));
        var left = Base(("A", "h"), ("B", "h"), ("C", "h"), ("D", "h"));
        var right = Base(("A", "h"), ("B", "h"), ("C", "h"), ("D", "h"));
        left.Summaries["A::Technical"] = Summary("A", SummaryLayer.Technical, "h");
        left.Summaries["B::Technical"] = Summary("B", SummaryLayer.Technical, "h");
        right.Summaries["C::Technical"] = Summary("C", SummaryLayer.Technical, "h");
        right.Summaries["D::Technical"] = Summary("D", SummaryLayer.Technical, "h");

        var report = GraphMerge.MergeShards(target, new[] { left, right });

        Assert.Equal(4, report.SummariesCarried);
        Assert.Equal(4, target.Summaries.Count);                       // the union, and nothing extra
    }

    [Fact]
    public void Concept_nodes_and_edges_merge_without_duplicates_or_dangling_targets()
    {
        var target = Base(("A", "h"));
        target.AddNode(new GraphNode { Id = "C:Wallet", Kind = NodeKind.DomainConcept, Name = "Wallet" });
        target.RebuildIndexes();

        var shard = Base(("A", "h"));
        shard.AddNode(new GraphNode { Id = "C:Wallet", Kind = NodeKind.DomainConcept, Name = "Wallet" });
        shard.AddNode(new GraphNode { Id = "C:Banking", Kind = NodeKind.DomainConcept, Name = "Banking" });
        shard.AddEdge(new GraphEdge { SourceId = "A", Kind = EdgeKind.ImplementsConcept, TargetId = "C:Banking" });
        shard.AddEdge(new GraphEdge { SourceId = "A", Kind = EdgeKind.ImplementsConcept, TargetId = "C:Ghost" });
        shard.RebuildIndexes();

        var report = GraphMerge.MergeShards(target, new[] { shard });

        Assert.Equal(1, report.ConceptNodesCarried);                   // Banking only; Wallet was already there
        Assert.Equal(1, report.ConceptEdgesCarried);
        Assert.Equal(1, report.ConceptEdgesDropped);                   // C:Ghost has no node
        Assert.Contains(target.Edges, e => e.TargetId == "C:Banking");

        // A second merge of the same shard must not double anything up.
        GraphMerge.MergeShards(target, new[] { shard });
        Assert.Single(target.Edges, e => e.TargetId == "C:Banking");
    }

    [Fact]
    public void Disagreeing_structure_is_reported_rather_than_resolved_silently()
    {
        // Two shards started from the same graph; one of them saw a file change under it. Adopting either copy
        // without a word is how a merged index quietly stops describing the code.
        var target = Base(("A", "h1"));
        var shard = Base(("A", "h2"));

        var report = GraphMerge.MergeShards(target, new[] { shard });

        Assert.Equal(1, report.DivergentNodes);
        Assert.Equal("h1", target.Node("A")!.SourceHash);              // the base graph wins
        Assert.Contains(target.Diagnostics, d => d.StartsWith("SHARD MERGE: 1 symbols"));
    }

    [Fact]
    public async Task Vectors_merge_by_key_not_by_position()
    {
        var target = new VectorMemoryStore();
        target.Add("A", SummaryLayer.Technical, new float[] { 1, 0, 0 }, "t1");
        target.Add("B", SummaryLayer.Technical, new float[] { 0, 1, 0 }, "t2");

        var shard = new VectorMemoryStore();
        shard.Add("A", SummaryLayer.Technical, new float[] { 9, 9, 9 }, "other"); // already present: keep ours
        shard.Add("C", SummaryLayer.Technical, new float[] { 0, 0, 1 }, "t3");
        shard.Add("D", SummaryLayer.Technical, new float[] { 0, 0, 1 }, "t4");    // filtered out by the caller

        var taken = target.Absorb(shard, (owner, _) => owner != "D");

        Assert.Equal(1, taken);
        Assert.Equal(3, target.Count);
        Assert.Equal(1f, target.Get("A", SummaryLayer.Technical)!.Value.Vector[0]);  // untouched
        Assert.True(target.Get("C", SummaryLayer.Technical) is not null);

        // Round-trips through the same format the shards are written in.
        var path = Path.Combine(Path.GetTempPath(), $"meminerva-vectors-{Guid.NewGuid():N}.json");
        try
        {
            await target.SaveAsync(path);
            var reloaded = new VectorMemoryStore();
            await reloaded.LoadAsync(path);
            Assert.Equal(3, reloaded.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
