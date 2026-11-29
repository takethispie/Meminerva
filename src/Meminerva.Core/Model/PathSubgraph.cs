namespace Meminerva.Core.Model;

/// <summary>What a node is doing in a between-two-symbols subgraph.</summary>
public enum PathNodeRole
{
    /// <summary>The symbol the walk started from.</summary>
    Start,

    /// <summary>The symbol the walk was heading towards.</summary>
    End,

    /// <summary>Lies on at least one path from <see cref="PathSubgraph.FromId"/> to <see cref="PathSubgraph.ToId"/>.</summary>
    Intermediary,
}

/// <summary>
/// The subgraph that lies between two symbols: every node reachable from the start that can also reach
/// the end, together with the edges induced by those nodes. See
/// <c>MemoryQueryEngine.GetSubgraphBetween</c> for why that intersection is exactly the set of nodes on
/// some path.
/// </summary>
/// <remarks>
/// <see cref="Nodes"/> is empty when no path exists, which is how "there is no way from A to B" is
/// reported: a caller must not have to distinguish an empty subgraph from a subgraph holding only the
/// two endpoints, which would look like a path of length zero.
/// </remarks>
public sealed class PathSubgraph
{
    public string FromId { get; init; } = "";

    public string ToId { get; init; } = "";

    /// <summary>The edge kinds that were walked. Empty means nothing was traversed at all.</summary>
    public IReadOnlyList<EdgeKind> Kinds { get; init; } = Array.Empty<EdgeKind>();

    /// <summary>Nodes on some path from <see cref="FromId"/> to <see cref="ToId"/>, ordered by name.</summary>
    public IReadOnlyList<GraphNode> Nodes { get; init; } = Array.Empty<GraphNode>();

    /// <summary>
    /// Edges whose source and target are both on some path. Edges that only touch the path are left out:
    /// this is the subgraph induced by <see cref="Nodes"/>, which is the picture worth drawing.
    /// </summary>
    public IReadOnlyList<GraphEdge> Edges { get; init; } = Array.Empty<GraphEdge>();

    /// <summary>True when the two symbols are connected by at least one path.</summary>
    public bool HasPath => Nodes.Count > 0;

    public PathNodeRole RoleOf(string nodeId) =>
        nodeId == FromId ? PathNodeRole.Start
        : nodeId == ToId ? PathNodeRole.End
        : PathNodeRole.Intermediary;
}
