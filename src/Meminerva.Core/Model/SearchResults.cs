namespace Meminerva.Core.Model;

/// <summary>A ranked symbol match.</summary>
public sealed class SymbolSearchResult
{
    public GraphNode Node { get; set; } = new();
    public double Score { get; set; }
    public string? MatchedText { get; set; }
}

/// <summary>A ranked summary match.</summary>
public sealed class SummaryHit
{
    public SummaryNode Summary { get; set; } = new();
    public double Score { get; set; }
}

/// <summary>Composite retrieval: seeds -> expanded subgraph.</summary>
public sealed class RetrievalResult
{
    public string Question { get; set; } = "";
    public List<SymbolSearchResult> Seeds { get; set; } = new();
    public List<SummaryHit> Summaries { get; set; } = new();
    public List<GraphNode> Neighborhood { get; set; } = new();
    public List<GraphEdge> Edges { get; set; } = new();
}
