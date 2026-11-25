namespace Meminerva.Core.Model;

/// <summary>
/// The whole indexed artifact: nodes, edges, generated summaries and domain concepts.
/// </summary>
public sealed class CodeGraph
{
    public string Root { get; set; } = "";
    public DateTimeOffset IndexedAt { get; set; } = DateTimeOffset.UtcNow;

    public Dictionary<string, GraphNode> Nodes { get; set; } = new();
    public List<GraphEdge> Edges { get; set; } = new();
    public Dictionary<string, SummaryNode> Summaries { get; set; } = new();
    public Dictionary<string, DomainConcept> Concepts { get; set; } = new();

    /// <summary>
    /// Non-fatal problems seen while building the graph (e.g. a project MSBuild could not
    /// load). Recorded rather than thrown: a partially indexed graph is still useful, but it
    /// must never look complete when it is not.
    /// </summary>
    public List<string> Diagnostics { get; set; } = new();

    private readonly HashSet<string> _edgeKeys = new();

    public bool AddNode(GraphNode node)
    {
        if (string.IsNullOrEmpty(node.Id)) return false;
        if (Nodes.ContainsKey(node.Id)) return false;
        Nodes[node.Id] = node;
        return true;
    }

    public void AddOrUpdate(GraphNode node)
    {
        if (!string.IsNullOrEmpty(node.Id)) Nodes[node.Id] = node;
    }

    public void AddEdge(GraphEdge edge)
    {
        if (string.IsNullOrEmpty(edge.SourceId) || string.IsNullOrEmpty(edge.TargetId)) return;
        if (!_edgeKeys.Add(edge.Key)) return;
        Edges.Add(edge);
    }

    /// <summary>Must be called after deserialization to restore the dedupe index.</summary>
    public void RebuildIndexes()
    {
        _edgeKeys.Clear();
        foreach (var e in Edges) _edgeKeys.Add(e.Key);
    }

    public GraphNode? Node(string id) => Nodes.TryGetValue(id, out var n) ? n : null;

    public IEnumerable<GraphNode> NodesOfKind(NodeKind kind) => Nodes.Values.Where(n => n.Kind == kind);

    public IEnumerable<GraphEdge> Outgoing(string id, EdgeKind? kind = null) =>
        Edges.Where(e => e.SourceId == id && (kind is null || e.Kind == kind));

    public IEnumerable<GraphEdge> Incoming(string id, EdgeKind? kind = null) =>
        Edges.Where(e => e.TargetId == id && (kind is null || e.Kind == kind));

    public IEnumerable<SummaryNode> SummariesOf(string ownerId) =>
        Summaries.Values.Where(s => s.OwnerId == ownerId);
}
