using System.Text.Json;

namespace Meminerva.Storage;

/// <summary>
/// Records which embedding provider produced the persisted vectors. Without this, querying
/// with a differently-dimensioned provider silently corrupts cosine similarity (the vectors
/// are compared up to the shorter length).
/// </summary>
public sealed record EmbeddingMeta(string Provider, int Dimensions)
{
    public static async Task SaveAsync(string path, EmbeddingMeta meta, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = File.Create(path);
        await JsonSerializer.SerializeAsync(fs, meta, cancellationToken: ct).ConfigureAwait(false);
    }

    public static async Task<EmbeddingMeta?> LoadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var fs = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<EmbeddingMeta>(fs, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
