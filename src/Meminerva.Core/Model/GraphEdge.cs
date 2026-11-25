using System.Text.Json.Serialization;

namespace Meminerva.Core.Model;

/// <summary>A directed relationship between two graph nodes.</summary>
public sealed class GraphEdge
{
    public string SourceId { get; set; } = "";
    public string TargetId { get; set; } = "";
    public EdgeKind Kind { get; set; }

    /// <summary>Compiler, Heuristic, Llm or Human. Never lose this.</summary>
    public Provenance Provenance { get; set; } = Provenance.Compiler;

    public double Confidence { get; set; } = 1.0;

    /// <summary>Optional location/proof for the edge (e.g. "line 42").</summary>
    public string? Evidence { get; set; }

    [JsonIgnore]
    public string Key => $"{SourceId}~{Kind}~{TargetId}";

    public override string ToString() => $"{SourceId} -[{Kind}]-> {TargetId}";
}
