using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>Options controlling indexing.</summary>
public sealed class IndexingOptions
{
    public bool IncludePrivateMembers { get; set; } = true;

    /// <summary>Max characters of member source stored as an excerpt.</summary>
    public int ExcerptLength { get; set; } = 1200;

    public int MaxRollupPeers { get; set; } = 40;
}

/// <summary>Turns source into a <see cref="CodeGraph"/>.</summary>
public interface ICodeIndexer
{
    Task<CodeGraph> IndexAsync(string solutionOrProjectPath, IndexingOptions? options = null, CancellationToken ct = default);
}
