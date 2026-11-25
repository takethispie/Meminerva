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
            var owner = fresh.Node(summary.OwnerId);
            if (owner is null || owner.SourceHash != summary.SourceHash)
            {
                dropped++;
                continue;
            }

            fresh.Summaries[summary.Key] = summary;
            reused++;
        }

        return new GraphMergeReport(reused, dropped);
    }
}
