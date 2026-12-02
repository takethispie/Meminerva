using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>Options controlling indexing.</summary>
public sealed class IndexingOptions
{
    public bool IncludePrivateMembers { get; set; } = true;

    /// <summary>Max characters of member source stored as an excerpt.</summary>
    public int ExcerptLength { get; set; } = 1200;

    public int MaxRollupPeers { get; set; } = 40;

    /// <summary>
    /// Glob over project names; null indexes every project in the solution. The workspace still loads the
    /// whole solution, so a filtered index stays compiler-exact for what it does emit - skipping a project
    /// only stops it being <em>written</em>, it does not blind the semantic model of the ones kept.
    /// </summary>
    public string? Projects { get; set; }
}

/// <summary>Turns source into a <see cref="CodeGraph"/>.</summary>
public interface ICodeIndexer
{
    Task<CodeGraph> IndexAsync(string solutionOrProjectPath, IndexingOptions? options = null, CancellationToken ct = default);
}
