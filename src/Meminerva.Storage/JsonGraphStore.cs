using System.Text.Json;
using System.Text.Json.Serialization;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;

namespace Meminerva.Storage;

/// <summary>Persists the code graph as a single JSON document.</summary>
public sealed class JsonGraphStore : IGraphStore
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string FilePath { get; }

    public JsonGraphStore(string filePath) => FilePath = filePath;

    public async Task SaveAsync(CodeGraph graph, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = File.Create(FilePath);
        await JsonSerializer.SerializeAsync(fs, graph, SerializerOptions, ct).ConfigureAwait(false);
    }

    public async Task<CodeGraph?> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(FilePath)) return null;
        await using var fs = File.OpenRead(FilePath);
        var graph = await JsonSerializer.DeserializeAsync<CodeGraph>(fs, SerializerOptions, ct).ConfigureAwait(false);
        graph?.RebuildIndexes();
        return graph;
    }

    public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(File.Exists(FilePath));
}
