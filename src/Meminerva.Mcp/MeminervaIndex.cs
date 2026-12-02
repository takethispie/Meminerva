using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Memory;
using Meminerva.Providers;
using Meminerva.Query;
using Meminerva.Storage;

namespace Meminerva.Mcp;

/// <summary>
/// Holds the loaded code graph and query engine for the lifetime of the MCP server, and reloads it when the
/// index on disk changes.
/// </summary>
/// <remarks>
/// Loading is lazy so the server starts instantly and reports index problems per call rather than refusing to
/// boot. Reloading matters more than it looks: a server that is long-lived (over HTTP, one process for many
/// clients) would otherwise answer from the graph it read at startup forever, so after a re-index every client
/// gets confident answers about code that has moved. Stale-but-plausible is worse than slow.
/// </remarks>
public sealed class MeminervaIndex
{
    private readonly object _gate = new();
    private State? _state;
    private string? _stamp;

    public MeminervaIndex(string directory) => Directory = directory;

    public string Directory { get; }

    public CodeGraph? Graph => Current().Graph;
    public MemoryQueryEngine? Engine => Current().Engine;
    public string Status => Current().Status;
    public bool Ready => Current().Engine is not null;

    private sealed record State(CodeGraph? Graph, MemoryQueryEngine? Engine, string Status);

    /// <summary>
    /// The current state, reloading if the artefacts on disk have changed since the last read. The stamp is a
    /// stat, not a hash: it costs microseconds per tool call, and a re-index always moves the size or the write
    /// time of the files it rewrites.
    /// </summary>
    private State Current()
    {
        var stamp = Stamp();

        lock (_gate)
        {
            if (_state is null || stamp != _stamp)
            {
                _state = Load();
                _stamp = stamp;
            }

            return _state;
        }
    }

    private string Stamp()
    {
        static string Describe(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "absent";
        }

        // The vectors are rewritten by every summarize run, so they are part of the stamp: a corpus that gained
        // summaries must not keep serving an engine holding the old ones.
        return $"{Describe(Path.Combine(Directory, "graph.json"))}|" +
               $"{Describe(Path.Combine(Directory, "embeddings.json"))}|" +
               $"{Describe(Path.Combine(Directory, "embeddings.meta.json"))}";
    }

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
