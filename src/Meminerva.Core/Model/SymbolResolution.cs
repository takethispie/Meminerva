namespace Meminerva.Core.Model;

/// <summary>
/// What a caller's symbol reference resolved to: one symbol, several that tie, or nothing.
/// </summary>
/// <remarks>
/// A reference may be an exact node id or anything a human or a model would plausibly type - a bare name, a
/// name qualified by its declaring type. Ambiguity is a first-class outcome, not an error to paper over: two
/// genuinely different symbols can share a name, and picking one of them silently is the
/// plausible-wrong-answer failure this layer exists to prevent.
/// </remarks>
public sealed class SymbolResolution
{
    /// <summary>What the caller typed, echoed back so a message can quote it.</summary>
    public string Reference { get; init; } = "";

    /// <summary>The one symbol, when the reference was unambiguous.</summary>
    public GraphNode? Node { get; init; }

    /// <summary>
    /// The tied candidates when the reference was ambiguous, or the single symbol when it was not. Empty
    /// means nothing matched at all.
    /// </summary>
    public IReadOnlyList<GraphNode> Candidates { get; init; } = Array.Empty<GraphNode>();

    public bool IsResolved => Node is not null;

    public bool IsAmbiguous => Node is null && Candidates.Count > 1;

    public bool IsNotFound => Node is null && Candidates.Count == 0;

    /// <summary>Highest score first, so the first candidate is the one most likely meant.</summary>
    public string CandidateList() => string.Join("\n", Candidates.Select(c => $"  {c.Kind}  {c.FullName}  [{c.Id}]"));
}
