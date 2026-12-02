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
            // Ordinal, not culture: this order is a contract the SQLite path has to reproduce, and a culture-
            // sensitive tie-break makes equal scores come out differently depending on the process locale.
            .ThenBy(r => r.Node.FullName, StringComparer.Ordinal)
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

    /// <summary>
    /// Resolve what a caller can reasonably type - a bare name, a name qualified by its declaring type, or an
    /// exact id - into one symbol, or into the candidates when several tie.
    /// </summary>
    /// <remarks>
    /// Tools that demand an exact documentation id push C# identifier syntax onto whoever calls them, and a
    /// model will get it wrong the first time an argument is generic, is an overload, or arrives by name from
    /// a question. So resolve here, once, for every surface. But resolve conservatively: an exact id wins
    /// outright, and a name resolves only when a single symbol carries the best score. Several symbols really
    /// can share a name - three endpoints called `Me` in one API - and quietly choosing one of them is the
    /// plausible-wrong-answer failure this whole layer exists to avoid, so ambiguity comes back as candidates.
    /// </remarks>
    public SymbolResolution ResolveSymbol(string reference)
    {
        var wanted = reference.Trim();
        if (wanted.Length == 0) return new SymbolResolution { Reference = reference };

        // An exact id is what a previous call hands back, and is unambiguous by construction.
        if (_graph.Node(wanted) is { } exact)
            return new SymbolResolution { Reference = reference, Node = exact, Candidates = new[] { exact } };

        var hits = FindSymbol(wanted, limit: 25);
        if (hits.Count == 0) return new SymbolResolution { Reference = reference };

        var best = hits[0].Score;
        var tied = hits.Where(h => h.Score == best).Select(h => h.Node).ToList();

        return tied.Count == 1
            ? new SymbolResolution { Reference = reference, Node = tied[0], Candidates = tied }
            : new SymbolResolution { Reference = reference, Candidates = tied };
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

    /// <summary>
    /// The whole subgraph between two symbols: every node on some path from <paramref name="fromId"/> to
    /// <paramref name="toId"/>, plus the edges induced by those nodes.
    /// </summary>
    /// <param name="kinds">
    /// Edge kinds to walk. Defaults to <see cref="EdgeKind.Calls"/> alone - "A calls C calls B" - because
    /// widening it silently changes the answer: with <see cref="EdgeKind.Contains"/> in play a type reaches
    /// its own members, and with dispatch edges an interface call reaches an implementation.
    /// </param>
    /// <param name="maxHops">Hop cap; 0 means unbounded, which is what "the entire subgraph" means.</param>
    /// <remarks>
    /// A node lies on some path from A to B exactly when it is reachable from A <em>and</em> can reach B, so
    /// the nodes are that intersection: one forward walk, one backward walk, then an intersect. Enumerating
    /// paths instead would be exponential and buy nothing, since every path runs through exactly these nodes
    /// and the subgraph induced by them contains every such path. Both walks are breadth-first with a visited
    /// set, so a cycle in the call graph terminates rather than looping, and each node is expanded once.
    /// <para>
    /// The no-path case returns an empty <see cref="PathSubgraph.Nodes"/> rather than the two endpoints, so a
    /// caller cannot mistake "unrelated" for "directly connected".
    /// </para>
    /// <para>
    /// Asking for a symbol's path to itself is the degenerate case of the same rule and returns every node on
    /// a cycle through it, that symbol included - not just the symbol. A caller who wants the symbol alone
    /// should not come here.
    /// </para>
    /// </remarks>
    public PathSubgraph GetSubgraphBetween(string fromId, string toId, IReadOnlyList<EdgeKind>? kinds = null, int maxHops = 0)
    {
        var walked = kinds is { Count: > 0 } ? kinds : new[] { EdgeKind.Calls };

        var reachableFromStart = Reach(fromId, walked, forward: true, maxHops);
        if (!reachableFromStart.Contains(toId))
            return new PathSubgraph { FromId = fromId, ToId = toId, Kinds = walked };

        var reachingEnd = Reach(toId, walked, forward: false, maxHops);
        reachableFromStart.IntersectWith(reachingEnd);

        var onPath = reachableFromStart;
        var nodes = onPath
            .Select(id => _graph.Node(id))
            .OfType<GraphNode>()
            .OrderBy(n => n.FullName, StringComparer.Ordinal)
            .ToList();

        var edges = _graph.Edges
            .Where(e => onPath.Contains(e.SourceId) && onPath.Contains(e.TargetId) && walked.Contains(e.Kind))
            .OrderBy(e => e.SourceId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetId, StringComparer.Ordinal)
            .ToList();

        return new PathSubgraph { FromId = fromId, ToId = toId, Kinds = walked, Nodes = nodes, Edges = edges };
    }

    /// <summary>
    /// Breadth-first reachable set along <paramref name="kinds"/>, in either direction. Cycle-safe: a node
    /// is expanded once, so the walk terminates on cyclic call graphs and costs one pass per reachable node.
    /// </summary>
    private HashSet<string> Reach(string startId, IReadOnlyList<EdgeKind> kinds, bool forward, int maxHops)
    {
        var seen = new HashSet<string> { startId };
        var frontier = new List<string> { startId };

        for (var hop = 0; maxHops <= 0 || hop < maxHops; hop++)
        {
            var next = new List<string>();
            foreach (var id in frontier)
            {
                foreach (var edge in forward ? _graph.Outgoing(id) : _graph.Incoming(id))
                {
                    if (!kinds.Contains(edge.Kind)) continue;
                    // A call edge records call-site -> called symbol in the direction of the call, so
                    // walking forward follows TargetId and walking backward follows SourceId.
                    var other = forward ? edge.TargetId : edge.SourceId;
                    if (seen.Add(other)) next.Add(other);
                }
            }

            if (next.Count == 0) break;
            frontier = next;
        }

        return seen;
    }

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
        var found = new List<(int Depth, GraphNode Node)>();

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
                    if (_graph.Node(other) is { } node) found.Add((d, node));
                }
            }
            frontier = next;
            if (frontier.Count == 0) break;
        }

        // Nearest first, then by id: a caller two hops away is a weaker claim than a direct one, and the order
        // has to be reproducible - the SQLite path produces exactly this order, so the two cannot drift.
        return found
            .OrderBy(f => f.Depth)
            .ThenBy(f => f.Node.Id, StringComparer.Ordinal)
            .Select(f => f.Node)
            .ToList();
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
