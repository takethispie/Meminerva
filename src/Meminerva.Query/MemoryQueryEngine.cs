using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Storage;

namespace Meminerva.Query;

/// <summary>
/// Query surface over the code graph. Structured traversal answers impact questions;
/// semantic search locates "the auth stuff"; <see cref="QueryAsync"/> combines both.
/// </summary>
public sealed class MemoryQueryEngine : IMemoryQuery
{
    private readonly CodeGraph _graph;
    private readonly VectorMemoryStore? _vectors;
    private readonly IEmbeddingProvider? _embeddings;

    public MemoryQueryEngine(CodeGraph graph, VectorMemoryStore? vectors = null, IEmbeddingProvider? embeddings = null)
    {
        _graph = graph;
        _vectors = vectors;
        _embeddings = embeddings;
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

    public IReadOnlyList<SummaryHit> SearchSummaries(string query, int limit = 5, SummaryLayer? layer = null)
    {
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return Array.Empty<SummaryHit>();
        return _graph.Summaries.Values
            .Where(s => layer is null || s.Layer == layer)
            .Select(s => new SummaryHit { Summary = s, Score = LexicalScore(s.Text, tokens) })
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<SummaryHit>> SearchSummariesAsync(string query, int limit = 5, SummaryLayer? layer = null, CancellationToken ct = default)
    {
        if (_vectors is not null && _embeddings is not null && _vectors.Count > 0)
        {
            var vector = await _embeddings.EmbedAsync(query, ct).ConfigureAwait(false);
            return _vectors.Search(vector, limit, layer)
                .Select(hit => new SummaryHit
                {
                    Summary = _graph.Summaries.TryGetValue($"{hit.OwnerId}::{hit.Layer}", out var s)
                        ? s
                        : new SummaryNode { OwnerId = hit.OwnerId, Layer = hit.Layer },
                    Score = hit.Score,
                })
                .ToList();
        }

        return SearchSummaries(query, limit, layer);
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

    private static double LexicalScore(string text, string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        double score = 0;
        foreach (var token in tokens)
        {
            var count = CountOccurrences(text, token);
            if (count > 0) score += 1 + Math.Log(count);
        }
        return score;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
