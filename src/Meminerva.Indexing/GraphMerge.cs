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
