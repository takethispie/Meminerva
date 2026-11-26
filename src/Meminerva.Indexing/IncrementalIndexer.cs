using Meminerva.Core.Model;
using Meminerva.Core.Utilities;

namespace Meminerva.Indexing;

/// <summary>Outcome of an incremental indexing run.</summary>
/// <param name="Strategy">Which path was taken: "reused", "incremental" (per-file) or "full".</param>
public sealed record IncrementalResult(
    CodeGraph Graph,
    FileManifest Manifest,
    int ChangedFiles,
    bool ReusedAll,
    int SummariesReused = 0,
    int SummariesDropped = 0,
    string Strategy = "full");

/// <summary>
/// Incremental indexing: hash the source tree, and if nothing changed reuse the previous
/// graph untouched; otherwise re-index and carry over the summaries that are still valid.
/// </summary>
public sealed class IncrementalIndexer
{
    private readonly RoslynCodeIndexer _indexer;

    public IncrementalIndexer(RoslynCodeIndexer? indexer = null) => _indexer = indexer ?? new RoslynCodeIndexer();

    public async Task<IncrementalResult> IndexAsync(
        string solutionOrProjectPath,
        CodeGraph? previous,
        FileManifest? previousManifest,
        CancellationToken ct = default)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(solutionOrProjectPath)) ?? Directory.GetCurrentDirectory();
        var current = FileManifest.Scan(root);

        if (previous is not null && previousManifest is not null)
        {
            var changed = previousManifest.ChangedFiles(current);
            if (changed.Count == 0)
                return new IncrementalResult(previous, current, 0, ReusedAll: true, Strategy: "reused");

            // Re-extracting a small change set beats a full pass. Rewriting most of the tree is
            // cheaper as a full pass than as a surgical merge.
            if (changed.Count * 2 <= Math.Max(1, current.Hashes.Count))
            {
                // Snapshot before re-indexing: the indexer mutates the graph it is handed as a seed, so
                // once it returns, `previous` and the result are the same object and the summaries it
                // removed are already gone from it.
                var before = previous?.Summaries.Values.ToList();

                var incremental = await _indexer
                    .IndexIncrementalAsync(solutionOrProjectPath, previous,
                        changed.Select(file => Path.Combine(root, file)).ToList(), null, ct)
                    .ConfigureAwait(false);

                // The surgical path has already dropped what it invalidated; this only reports it. It
                // mattered to report it: leaving these at their defaults printed "summariesDropped=0"
                // for a run that had dropped hundreds, which is the one number a caller needs to know
                // what the next summarisation will cost.
                var accounting = GraphMerge.Account(incremental, before);
                return new IncrementalResult(incremental, current, changed.Count, ReusedAll: false,
                    SummariesReused: accounting.SummariesReused,
                    SummariesDropped: accounting.SummariesDropped,
                    Strategy: "incremental");
            }
        }

        var fresh = await _indexer.IndexAsync(solutionOrProjectPath, null, ct).ConfigureAwait(false);
        var merge = GraphMerge.CarryOver(fresh, previous);
        var changedCount = previousManifest is null ? current.Hashes.Count : previousManifest.ChangedFiles(current).Count;

        return new IncrementalResult(fresh, current, changedCount, ReusedAll: false, merge.SummariesReused, merge.SummariesDropped);
    }
}
