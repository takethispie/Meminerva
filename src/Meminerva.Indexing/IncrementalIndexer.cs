using Meminerva.Core.Model;
using Meminerva.Core.Utilities;

namespace Meminerva.Indexing;

/// <summary>Outcome of an incremental indexing run.</summary>
public sealed record IncrementalResult(
    CodeGraph Graph,
    FileManifest Manifest,
    int ChangedFiles,
    bool ReusedAll,
    int SummariesReused = 0,
    int SummariesDropped = 0);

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

        var changed = previousManifest is null
            ? current.Hashes.Keys.Count
            : previousManifest.ChangedFiles(current).Count;

        if (previous is not null && previousManifest is not null && changed == 0)
            return new IncrementalResult(previous, current, 0, ReusedAll: true);

        var fresh = await _indexer.IndexAsync(solutionOrProjectPath, null, ct).ConfigureAwait(false);
        var merge = GraphMerge.CarryOver(fresh, previous);

        return new IncrementalResult(fresh, current, changed, ReusedAll: false, merge.SummariesReused, merge.SummariesDropped);
    }
}
