using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Memory;
using Meminerva.Storage;

namespace Meminerva.Query;

/// <summary>
/// Query surface over the code graph. Structured traversal answers impact questions;
/// semantic search locates "the auth stuff"; <see cref="QueryAsync"/> combines both.
/// </summary>
public sealed class MemoryQueryEngine : IMemoryQuery
{
    /// <summary>Candidates pulled from each retriever before fusion and reranking.</summary>
    private const int CandidatePool = 50;

    private readonly CodeGraph _graph;
    private readonly VectorMemoryStore? _vectors;
    private readonly IEmbeddingProvider? _embeddings;
    private readonly IReranker _reranker;

    public MemoryQueryEngine(CodeGraph graph, VectorMemoryStore? vectors = null,
        IEmbeddingProvider? embeddings = null, IReranker? reranker = null)
    {
        _graph = graph;
        _vectors = vectors;
        _embeddings = embeddings;
        _reranker = reranker ?? new HeuristicReranker(graph);
    }

    public CodeGraph Graph => _graph;

    public IReadOnlyList<SymbolSearchResult> FindSymbol(string query, int limit = 10)
    {
        var q = query.Trim();
        if (q.Length == 0) return Array.Empty<SymbolSearchResult>();

        return _graph.Nodes.Values
            .Select(node => new SymbolSearchResult { Node = node, Score = Score(node, q) })
            .Where(r => r.Score > 0)
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Node.FullName)
            .Take(limit)
            .ToList();
    }

    private static double Score(GraphNode node, string q)
    {
        double score = 0;
        if (string.Equals(node.Name, q, StringComparison.OrdinalIgnoreCase)) score = 1.0;
        else if (string.Equals(node.FullName, q, StringComparison.OrdinalIgnoreCase)) score = 0.95;
        else if (node.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 0.8;
        else if (node.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 0.6;
        else if (node.Id.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 0.5;
        else if (node.Documentation?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) score = 0.3;

        if (score == 0) return 0;
        if (node.Kind == NodeKind.Parameter) score *= 0.4;
        if (node.Kind == NodeKind.Namespace) score *= 0.7;
        return score;
    }

    public IReadOnlyList<GraphNode> GetCallers(string symbolId, int depth = 1) => Traverse(symbolId, incoming: true, depth);
    public IReadOnlyList<GraphNode> GetCallees(string symbolId, int depth = 1) => Traverse(symbolId, incoming: false, depth);

    public IReadOnlyList<GraphNode> GetImplementations(string symbolId) =>
        Sources(_graph.Incoming(symbolId).Where(e => e.Kind is EdgeKind.Implements or EdgeKind.Overrides));

    public IReadOnlyList<GraphNode> GetSubtypes(string symbolId) =>
        Sources(_graph.Incoming(symbolId).Where(e => e.Kind is EdgeKind.Inherits or EdgeKind.Implements));

    public IReadOnlyList<GraphNode> GetMembers(string typeId) =>
        Targets(_graph.Outgoing(typeId, EdgeKind.Contains));

    public IReadOnlyList<GraphNode> GetUsage(string symbolId) =>
        Sources(_graph.Incoming(symbolId)
            .Where(e => e.Kind is EdgeKind.Calls or EdgeKind.UsesType or EdgeKind.ReturnsType or EdgeKind.References));

    public IReadOnlyList<GraphNode> GetConcepts(string symbolId) =>
        Targets(_graph.Outgoing(symbolId).Where(e => e.Kind is EdgeKind.ImplementsConcept or EdgeKind.InvokesConcept));

    /// <summary>Lexical (BM25) search over summaries; no embeddings required.</summary>
    public IReadOnlyList<SummaryHit> SearchSummaries(string query, int limit = 5, SummaryLayer? layer = null) =>
        _reranker.Rerank(query, Lexical(query, CandidatePool, layer), limit);

    /// <summary>
    /// Hybrid retrieval: BM25 and vector results are fused with reciprocal rank fusion and then
    /// reranked. Neither retriever suffices alone - BM25 pins exact identifiers, embeddings catch
    /// paraphrases - and RRF sidesteps normalising incomparable score scales.
    /// </summary>
    public async Task<IReadOnlyList<SummaryHit>> SearchSummariesAsync(string query, int limit = 5, SummaryLayer? layer = null, CancellationToken ct = default)
    {
        var lexical = Lexical(query, CandidatePool, layer);

        if (_vectors is null || _embeddings is null || _vectors.Count == 0)
            return _reranker.Rerank(query, lexical, limit);

        var vector = await _embeddings.EmbedAsync(query, ct).ConfigureAwait(false);
        var vectorHits = _vectors.Search(vector, CandidatePool, layer)
            .Select(hit => new SummaryHit
            {
                Summary = _graph.Summaries.TryGetValue($"{hit.OwnerId}::{hit.Layer}", out var s)
                    ? s
                    : new SummaryNode { OwnerId = hit.OwnerId, Layer = hit.Layer },
                Score = hit.Score,
            })
            .ToList();

        return _reranker.Rerank(query, Fuse(lexical, vectorHits), limit);
    }

    private IReadOnlyList<SummaryHit> Lexical(string query, int top, SummaryLayer? layer)
    {
        var documents = _graph.Summaries.Values
            .Where(s => layer is null || s.Layer == layer)
            .Where(s => !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => (s.Key, s.Text))
            .ToList();

        return Bm25.Rank(query, documents, top)
            .Select(r => new SummaryHit { Summary = _graph.Summaries[r.Key], Score = r.Score })
            .ToList();
    }

    /// <summary>Reciprocal rank fusion; k = 60 as in the original RRF paper.</summary>
    private static List<SummaryHit> Fuse(params IReadOnlyList<SummaryHit>[] lists)
    {
        const int k = 60;
        var fused = new Dictionary<string, (SummaryNode Node, double Score)>(StringComparer.Ordinal);

        foreach (var list in lists)
        {
            for (int rank = 0; rank < list.Count; rank++)
            {
                var hit = list[rank];
                var contribution = 1.0 / (k + rank + 1);
                fused[hit.Summary.Key] = fused.TryGetValue(hit.Summary.Key, out var existing)
                    ? (existing.Node, existing.Score + contribution)
                    : (hit.Summary, contribution);
            }
        }

        return fused.Values
            .OrderByDescending(x => x.Score)
            .Select(x => new SummaryHit { Summary = x.Node, Score = x.Score })
            .ToList();
    }

    public async Task<RetrievalResult> QueryAsync(string question, int hops = 1, int limit = 5, CancellationToken ct = default)
    {
        var result = new RetrievalResult { Question = question };
        result.Summaries = (await SearchSummariesAsync(question, limit, null, ct).ConfigureAwait(false)).ToList();

        var seeds = new Dictionary<string, SymbolSearchResult>();
        foreach (var hit in result.Summaries)
        {
            var owner = _graph.Node(hit.Summary.OwnerId);
            if (owner is not null)
                seeds[owner.Id] = new SymbolSearchResult { Node = owner, Score = hit.Score, MatchedText = hit.Summary.Text };
        }
        foreach (var lexical in FindSymbol(question, limit))
            seeds.TryAdd(lexical.Node.Id, lexical);

        result.Seeds = seeds.Values.OrderByDescending(s => s.Score).Take(limit).ToList();

        var nodeIds = new HashSet<string>();
        var edges = new List<GraphEdge>();
        foreach (var seed in result.Seeds)
            CollectSubgraph(seed.Node.Id, hops, nodeIds, edges);

        result.Neighborhood = nodeIds.Select(id => _graph.Node(id)).Where(n => n is not null).Select(n => n!).ToList();
        result.Edges = edges;
        return result;
    }

    private void CollectSubgraph(string startId, int hops, HashSet<string> nodeIds, List<GraphEdge> edges)
    {
        var seen = new HashSet<string> { startId };
        var frontier = new List<string> { startId };
        nodeIds.Add(startId);
        if (_graph.Node(startId) is null) nodeIds.Remove(startId);

        for (int h = 0; h < Math.Max(1, hops); h++)
        {
            var next = new List<string>();
            foreach (var id in frontier)
            {
                foreach (var e in _graph.Outgoing(id))
                {
                    if (e.Kind is EdgeKind.Contains or EdgeKind.HasParameter) continue;
                    edges.Add(e);
                    if (seen.Add(e.TargetId))
                    {
                        next.Add(e.TargetId);
                        if (_graph.Node(e.TargetId) is not null) nodeIds.Add(e.TargetId);
                    }
                }
            }
            frontier = next;
            if (frontier.Count == 0) break;
        }
    }

    private IReadOnlyList<GraphNode> Traverse(string symbolId, bool incoming, int depth)
    {
        var seen = new HashSet<string> { symbolId };
        var frontier = new List<string> { symbolId };
        var result = new List<GraphNode>();

        for (int d = 0; d < Math.Max(1, depth); d++)
        {
            var next = new List<string>();
            foreach (var id in frontier)
            {
                var edges = incoming ? _graph.Incoming(id, EdgeKind.Calls) : _graph.Outgoing(id, EdgeKind.Calls);
                foreach (var e in edges)
                {
                    var other = incoming ? e.SourceId : e.TargetId;
                    if (!seen.Add(other)) continue;
                    next.Add(other);
                    if (_graph.Node(other) is { } node) result.Add(node);
                }
            }
            frontier = next;
            if (frontier.Count == 0) break;
        }
        return result;
    }

    private IReadOnlyList<GraphNode> Sources(IEnumerable<GraphEdge> edges) =>
        edges.Select(e => _graph.Node(e.SourceId))
            .Where(n => n is not null).Select(n => n!)
            .DistinctBy(n => n.Id).ToList();

    private IReadOnlyList<GraphNode> Targets(IEnumerable<GraphEdge> edges) =>
        edges.Select(e => _graph.Node(e.TargetId))
            .Where(n => n is not null).Select(n => n!)
            .DistinctBy(n => n.Id).ToList();

}
