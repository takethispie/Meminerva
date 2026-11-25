using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Memory;
using Meminerva.Providers;
using Meminerva.Query;
using Meminerva.Storage;

namespace Meminerva.Mcp;

/// <summary>
/// Holds the loaded code graph and query engine for the lifetime of the MCP server.
/// Loading is lazy so the server starts instantly and reports index problems per call
/// rather than refusing to boot.
/// </summary>
public sealed class MeminervaIndex
{
    private readonly Lazy<State> _state;

    public MeminervaIndex(string directory)
    {
        Directory = directory;
        _state = new Lazy<State>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Directory { get; }

    public CodeGraph? Graph => _state.Value.Graph;
    public MemoryQueryEngine? Engine => _state.Value.Engine;
    public string Status => _state.Value.Status;
    public bool Ready => _state.Value.Engine is not null;

    private sealed record State(CodeGraph? Graph, MemoryQueryEngine? Engine, string Status);

    private State Load()
    {
        var graphPath = Path.Combine(Directory, "graph.json");
        var vectorPath = Path.Combine(Directory, "embeddings.json");
        var metaPath = Path.Combine(Directory, "embeddings.meta.json");

        if (!File.Exists(graphPath))
            return new State(null, null,
                $"No index found at {Path.GetFullPath(graphPath)}.\n" +
                $"Build one with:  meminerva index <path-to.sln> --out {Directory}");

        var graph = new JsonGraphStore(graphPath).LoadAsync().GetAwaiter().GetResult();
        if (graph is null)
            return new State(null, null, $"Could not read the index at {Path.GetFullPath(graphPath)}.");

        var vectors = new VectorMemoryStore();
        var meta = EmbeddingMeta.LoadAsync(metaPath).GetAwaiter().GetResult();
        var provider = ResolveProvider(meta, vectorPath, vectors);

        var engine = new MemoryQueryEngine(graph, provider is null ? null : vectors, provider);
        var detail = meta is null
            ? "no embedding metadata (semantic search disabled, lexical only)"
            : provider is null
                ? $"embeddings built by '{meta.Provider}' are unavailable here (lexical only)"
                : $"embeddings: {provider.Name}";

        return new State(graph, engine,
            $"Loaded {graph.Nodes.Count} nodes, {graph.Edges.Count} edges, {graph.Summaries.Count} summaries, " +
            $"{graph.Concepts.Count} concepts from {Path.GetFullPath(graphPath)}; {detail}");
    }

    /// <summary>
    /// Returns a provider whose vectors are dimensionally compatible with what was persisted,
    /// or null (meaning: fall back to lexical search rather than compare mismatched vectors).
    /// </summary>
    private static IEmbeddingProvider? ResolveProvider(EmbeddingMeta? meta, string vectorPath, VectorMemoryStore vectors)
    {
        if (meta is null || !File.Exists(vectorPath)) return null;

        vectors.LoadAsync(vectorPath).GetAwaiter().GetResult();

        if (meta.Provider.StartsWith("hashing", StringComparison.OrdinalIgnoreCase))
            return new HashingEmbeddingProvider();

        if (ProviderFactory.TryFromEnvironment(out _, out var remote) && remote is not null
            && remote.Name == meta.Provider)
            return remote;

        return null;
    }
}
