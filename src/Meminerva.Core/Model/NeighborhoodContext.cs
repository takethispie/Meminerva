namespace Meminerva.Core.Model;

/// <summary>
/// The structural context around a symbol that is fed into summarization.
/// Domain meaning lives here, not in the isolated body.
/// </summary>
public sealed class NeighborhoodContext
{
    public GraphNode Target { get; set; } = new();
    public GraphNode? DeclaringType { get; set; }
    public List<GraphNode> BaseTypes { get; set; } = new();
    public List<GraphNode> Callers { get; set; } = new();
    public List<GraphNode> Callees { get; set; } = new();
    public List<GraphNode> Siblings { get; set; } = new();
    public List<GraphNode> NamespacePeers { get; set; } = new();
    public string? SourceExcerpt { get; set; }
    public string? Documentation { get; set; }
}
