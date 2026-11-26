namespace Meminerva.Core.Model;

/// <summary>Input to a summarizer for one symbol at one layer.</summary>
public sealed class SummaryRequest
{
    public GraphNode Target { get; set; } = new();
    public SummaryLayer Layer { get; set; }
    public NeighborhoodContext Context { get; set; } = new();
}

/// <summary>Output of a summarizer.</summary>
public sealed class SummaryResult
{
    public string Text { get; set; } = "";
    public double Confidence { get; set; } = 0.5;

    /// <summary>How this summary was produced; drives the provenance of inferred concepts.</summary>
    public Provenance Provenance { get; set; } = Provenance.Heuristic;
    public List<string> CitedSymbols { get; set; } = new();

    /// <summary>Optional domain concept name inferred while summarizing (Domain layer).</summary>
    public string? ConceptName { get; set; }
}
