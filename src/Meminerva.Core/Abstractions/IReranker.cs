using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>
/// Reorders retrieved candidates. Fusion produces a decent ordering but is blind to symbol
/// identity; a reranker can prefer an exact name match. Swap in a cross-encoder or LLM reranker
/// without touching retrieval.
/// </summary>
public interface IReranker
{
    string Name { get; }

    IReadOnlyList<SummaryHit> Rerank(string query, IReadOnlyList<SummaryHit> candidates, int limit);
}
