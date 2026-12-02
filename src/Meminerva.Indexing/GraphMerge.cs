using Meminerva.Core.Model;

namespace Meminerva.Indexing;

/// <summary>Result of carrying prior work onto a freshly indexed graph.</summary>
public sealed record GraphMergeReport(int SummariesReused, int SummariesDropped);

/// <summary>
/// Merges a freshly indexed graph with a previous one. Summaries are the expensive artefact,
/// so they are carried over when their owner still exists with an identical content hash
/// (which already folds in the call neighborhood); everything else is dropped and will be
/// regenerated.
/// </summary>
public static class GraphMerge
{
    public static GraphMergeReport CarryOver(CodeGraph fresh, CodeGraph? previous)
    {
        if (previous is null) return new GraphMergeReport(0, 0);

        int reused = 0, dropped = 0;
        foreach (var summary in previous.Summaries.Values)
        {
            if (!DescribesOwner(fresh, summary))
            {
                dropped++;
                continue;
            }

            fresh.Summaries[summary.Key] = summary;
            reused++;
        }

        return new GraphMergeReport(reused, dropped);
    }

    private static readonly HashSet<EdgeKind> ConceptEdgeKinds = new()
    {
        EdgeKind.ImplementsConcept, EdgeKind.InvokesConcept, EdgeKind.Describes, EdgeKind.PartOf,
    };

    /// <summary>What a shard merge did, split into the answers a caller needs rather than one opaque count.</summary>
    public sealed record ShardMergeReport(
        int SummariesCarried,
        int SummariesStale,
        int SummariesOrphaned,
        int ConceptNodesCarried,
        int ConceptEdgesCarried,
        int ConceptEdgesDropped,
        int DivergentNodes,
        int RollupsSkipped)
    {
        public override string ToString() =>
            $"summaries carried={SummariesCarried} stale={SummariesStale} orphaned={SummariesOrphaned}; " +
            $"conceptNodes={ConceptNodesCarried} conceptEdges={ConceptEdgesCarried} (dropped={ConceptEdgesDropped}); " +
            $"divergentNodes={DivergentNodes}; rollupsSkipped={RollupsSkipped} (rebuilt by one more summarize pass)";
    }

    /// <summary>
    /// Merge several shard runs (same base graph, different <see cref="WorkPartition"/>) back into
    /// <paramref name="target"/>. Only derived artefacts are merged: the structure came from one base graph, so
    /// every shard's copy of it ought to be identical, and where it is not that is reported rather than quietly
    /// resolved in favour of whichever shard happened to be listed last.
    ///
    /// A summary is carried iff its owner still exists with the same content hash - the rule the incremental
    /// path already uses, which is what makes parallel summarisation safe: a worker's paid text survives exactly
    /// when the code it describes has not moved since that worker ran.
    /// </summary>
    public static ShardMergeReport MergeShards(CodeGraph target, IEnumerable<CodeGraph> shards)
    {
        int carried = 0, stale = 0, orphaned = 0, conceptNodes = 0, conceptEdges = 0, droppedEdges = 0, divergent = 0;
        int rollupsSkipped = 0;
        var existingEdges = target.Edges.Select(e => (e.SourceId, e.Kind, e.TargetId)).ToHashSet();

        foreach (var shard in shards)
        {
            foreach (var summary in shard.Summaries.Values)
            {
                // A rollup composes its children's summaries, and a shard only ever saw its own children, so
                // every shard's rollup is a partial answer. Refuse them all and let one pass rebuild them.
                if (summary.Layer == SummaryLayer.Rollup)
                {
                    rollupsSkipped++;
                    continue;
                }

                if (target.Node(summary.OwnerId) is null)
                {
                    orphaned++;
                    continue;
                }

                if (!DescribesOwner(target, summary))
                {
                    stale++;
                    continue;
                }

                target.Summaries[summary.Key] = summary;
                carried++;
            }

            foreach (var node in shard.Nodes.Values.Where(n => n.Kind == NodeKind.DomainConcept))
            {
                if (target.AddNode(node)) conceptNodes++;
            }

            foreach (var edge in shard.Edges.Where(e => ConceptEdgeKinds.Contains(e.Kind)))
            {
                if (target.Node(edge.SourceId) is null || target.Node(edge.TargetId) is null)
                {
                    droppedEdges++;
                    continue;
                }

                if (!existingEdges.Add((edge.SourceId, edge.Kind, edge.TargetId))) continue;
                target.AddEdge(edge);
                conceptEdges++;
            }

            foreach (var node in shard.Nodes.Values)
            {
                var mine = target.Node(node.Id);
                if (mine is not null && node.Kind != NodeKind.DomainConcept && mine.SourceHash != node.SourceHash)
                    divergent++;
            }
        }

        if (divergent > 0)
        {
            target.Diagnostics.Add(
                $"SHARD MERGE: {divergent} symbols had a different content hash in a shard than in the base graph. " +
                "The base graph was kept - re-index and re-summarise those symbols, their shard summaries were stale.");
        }

        return new ShardMergeReport(
            carried, stale, orphaned, conceptNodes, conceptEdges, droppedEdges, divergent, rollupsSkipped);
    }

    /// <summary>
    /// Counts how prior summaries stand against a graph, without copying anything. The incremental
    /// indexer already drops what it invalidates, but it still has to say so: leaving these at zero
    /// reported "summariesDropped=0" for a run that had dropped hundreds, which is exactly the number
    /// a caller needs to know what the next summarisation will cost.
    /// </summary>
    /// <param name="previous">
    /// A snapshot of the prior summaries, taken <em>before</em> the re-index. The indexer mutates the
    /// graph it is given as a seed, so passing its live collection counts the survivors and silently
    /// misses everything that was removed.
    /// </param>
    public static GraphMergeReport Account(CodeGraph result, IEnumerable<SummaryNode>? previous)
    {
        if (previous is null) return new GraphMergeReport(0, 0);

        int reused = 0, dropped = 0;
        foreach (var summary in previous)
        {
            // Two separate questions, and both matter: did the summary survive the re-index, and does
            // it still describe its owner? Asking only the second counted summaries as fine when their
            // file had been re-extracted and their record removed - reported reused=3565 for a graph
            // that held 3097.
            var survived = result.Summaries.ContainsKey(summary.Key);
            if (survived && DescribesOwner(result, summary)) reused++;
            else dropped++;
        }
        return new GraphMergeReport(reused, dropped);
    }

    /// <summary>Whether a summary still describes the code it was written for.</summary>
    /// <remarks>
    /// A rollup is always considered valid, and deliberately: its hash covers its *inputs*, the
    /// summaries of the members it synthesizes, so comparing it to its owner's source hash never
    /// matches and every rollup would be dropped on every re-index. SummaryPipeline recomputes the
    /// input hash and skips the ones that are genuinely unchanged, so it is the right place to decide.
    /// </remarks>
    private static bool DescribesOwner(CodeGraph graph, SummaryNode summary)
    {
        var owner = graph.Node(summary.OwnerId);
        if (owner is null) return false;
        if (summary.Layer == SummaryLayer.Rollup) return true;
        return owner.SourceHash == summary.SourceHash;
    }
}
