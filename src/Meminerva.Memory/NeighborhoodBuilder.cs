using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>
/// Builds the structural context around a symbol. Domain meaning is derived from this
/// neighborhood, never from the isolated body alone.
/// </summary>
public sealed class NeighborhoodBuilder
{
    private readonly CodeGraph _graph;

    public NeighborhoodBuilder(CodeGraph graph) => _graph = graph;

    public NeighborhoodContext Build(string symbolId, int hops = 1, int maxPerBucket = 25)
    {
        var target = _graph.Node(symbolId) ?? new GraphNode { Id = symbolId };
        var ctx = new NeighborhoodContext
        {
            Target = target,
            SourceExcerpt = target.GetExcerpt(),
            Documentation = target.Documentation,
        };

        if (target.DeclaringTypeId is not null)
            ctx.DeclaringType = _graph.Node(target.DeclaringTypeId);

        // Each bucket is capped, and an arbitrary cap is not reproducible: two implementations (this one and the
        // SQLite index) then hand back different members of a large bucket, which reads as a disagreement about
        // the code rather than about ordering. Ordering by id before the cap makes the cut deterministic.
        // Walk with no cap and cut afterwards: capping first keeps whichever nodes the walk happened to reach
        // first, which is not reproducible across implementations - the SQLite index would keep a different 25 of
        // 37 callers and the two would look like they disagreed about the code.
        ctx.Callers = Walk(target.Id, incoming: true, hops, cap: int.MaxValue)
            .OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();
        ctx.Callees = Walk(target.Id, incoming: false, hops, cap: int.MaxValue)
            .OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();

        ctx.BaseTypes = _graph.Outgoing(target.Id)
            .Where(e => e.Kind is EdgeKind.Inherits or EdgeKind.Implements)
            .Select(e => _graph.Node(e.TargetId))
            .Where(n => n is not null).Select(n => n!)
            .OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();

        if (target.DeclaringTypeId is not null)
            ctx.Siblings = _graph.Outgoing(target.DeclaringTypeId, EdgeKind.Contains)
                .Select(e => _graph.Node(e.TargetId))
                .Where(n => n is not null && n.Id != target.Id).Select(n => n!)
                .OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();

        if (target.Namespace is not null)
            ctx.NamespacePeers = _graph.Nodes.Values
                .Where(n => n.Namespace == target.Namespace && n.Kind == NodeKind.Type && n.Id != target.Id)
                .OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();

        ctx.References = _graph.Outgoing(target.Id, EdgeKind.References)
            .Select(e => _graph.Node(e.TargetId))
            .Where(n => n is not null).Select(n => n!)
            .DistinctBy(n => n.Id).OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();

        ctx.ReferencedBy = _graph.Incoming(target.Id, EdgeKind.References)
            .Select(e => _graph.Node(e.SourceId))
            .Where(n => n is not null).Select(n => n!)
            .DistinctBy(n => n.Id).OrderBy(n => n.Id, StringComparer.Ordinal).Take(maxPerBucket).ToList();

        return ctx;
    }

    private List<GraphNode> Walk(string startId, bool incoming, int hops, int cap)
    {
        var seen = new HashSet<string> { startId };
        var frontier = new List<string> { startId };
        var result = new List<GraphNode>();

        for (int h = 0; h < Math.Max(1, hops); h++)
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
                    var n = _graph.Node(other);
                    if (n is not null) result.Add(n);
                    if (result.Count >= cap) return result;
                }
            }
            frontier = next;
            if (frontier.Count == 0) break;
        }
        return result;
    }
}
