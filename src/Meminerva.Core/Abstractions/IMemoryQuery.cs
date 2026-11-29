using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>
/// The query surface a coding agent (or a human) uses over the memory layer.
/// Structured traversal answers "what breaks if I change X"; semantic search
/// answers "where is the auth stuff".
/// </summary>
public interface IMemoryQuery
{
    IReadOnlyList<SymbolSearchResult> FindSymbol(string query, int limit = 10);

    /// <summary>
    /// Resolve a caller's symbol reference - an exact id, a bare name, or a qualified name - into one symbol,
    /// or into the tied candidates when the name is ambiguous. Tools should take references, not ids: an
    /// interface that demands C# identifier syntax gets it wrong the first time an argument is an overload.
    /// </summary>
    SymbolResolution ResolveSymbol(string reference);

    IReadOnlyList<GraphNode> GetCallers(string symbolId, int depth = 1);
    IReadOnlyList<GraphNode> GetCallees(string symbolId, int depth = 1);
    IReadOnlyList<GraphNode> GetImplementations(string symbolId);
    IReadOnlyList<GraphNode> GetSubtypes(string symbolId);
    IReadOnlyList<GraphNode> GetMembers(string typeId);
    IReadOnlyList<GraphNode> GetUsage(string symbolId);
    IReadOnlyList<GraphNode> GetConcepts(string symbolId);

    /// <summary>
    /// The whole subgraph between two symbols: every node on some path from one to the other, plus the
    /// edges among them. Answers "how does A get to B, and through what?".
    /// </summary>
    PathSubgraph GetSubgraphBetween(string fromId, string toId, IReadOnlyList<EdgeKind>? kinds = null, int maxHops = 0);

    /// <summary>Lexical summary search (no embeddings required).</summary>
    IReadOnlyList<SummaryHit> SearchSummaries(string query, int limit = 5, SummaryLayer? layer = null);

    /// <summary>Semantic summary search; falls back to lexical when no embeddings are wired.</summary>
    Task<IReadOnlyList<SummaryHit>> SearchSummariesAsync(string query, int limit = 5, SummaryLayer? layer = null, CancellationToken ct = default);

    /// <summary>Composite retrieval: semantic seeds + graph expansion.</summary>
    Task<RetrievalResult> QueryAsync(string question, int hops = 1, int limit = 5, CancellationToken ct = default);
}
