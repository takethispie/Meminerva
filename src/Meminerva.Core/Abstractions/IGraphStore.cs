using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>Persistence for the code graph.</summary>
public interface IGraphStore
{
    Task SaveAsync(CodeGraph graph, CancellationToken ct = default);
    Task<CodeGraph?> LoadAsync(CancellationToken ct = default);
    Task<bool> ExistsAsync(CancellationToken ct = default);

    /// <summary>
    /// Persist summaries <em>without rewriting the graph</em>. The expensive artefact of a long run is the
    /// generated text, and a checkpoint that rewrites the whole document every 25 symbols spends more time on
    /// I/O than the calls it is protecting: on a 1 GB graph that is roughly 26 hours of rewriting across a
    /// 420k-call run. Stores append; the next full <see cref="SaveAsync"/> folds the append in and compacts.
    /// </summary>
    Task AppendSummariesAsync(IReadOnlyCollection<SummaryNode> summaries, CancellationToken ct = default);
}
