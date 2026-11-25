namespace Meminerva.Core.Model;

/// <summary>A symbol (or concept) in the code knowledge graph.</summary>
public sealed class GraphNode
{
    /// <summary>Stable identity, normally the Roslyn documentation-comment id.</summary>
    public string Id { get; set; } = "";

    public NodeKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string FullName { get; set; } = "";

    /// <summary>Human-readable signature (methods/properties/fields).</summary>
    public string? Signature { get; set; }

    public string? Namespace { get; set; }
    public string? AssemblyName { get; set; }

    /// <summary>Owning type id when this node is a member/parameter.</summary>
    public string? DeclaringTypeId { get; set; }

    /// <summary>Raw XML documentation comment, if any.</summary>
    public string? Documentation { get; set; }

    /// <summary>Content hash used to invalidate derived summaries.</summary>
    public string? SourceHash { get; set; }

    public string? SourceFile { get; set; }
    public int Line { get; set; }

    /// <summary>Free-form extracted facts (typeKind, isAsync, excerpt, ...).</summary>
    public Dictionary<string, string> Metadata { get; set; } = new();

    public string GetExcerpt() => Metadata.TryGetValue("excerpt", out var e) ? e : "";

    public string? GetMeta(string key) => Metadata.TryGetValue(key, out var v) ? v : null;

    public override string ToString() => $"{Kind} {FullName}";
}
