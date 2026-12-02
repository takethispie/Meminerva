using System.Text.Json;
using System.Text.Json.Serialization;
using Meminerva.Core.Model;

namespace Meminerva.Storage;

/// <summary>In-memory embedding store with cosine search and JSON persistence.</summary>
public sealed class VectorMemoryStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly List<VectorRecord> _items = new();

    public int Count => _items.Count;

    public void Clear() => _items.Clear();

    /// <summary>
    /// Take the records this store is missing from another one. The format is keyed by (owner, layer) with the
    /// hash of the text it was embedded from, so vectors from parallel runs union cleanly - there is no
    /// positional alignment to preserve, and no reason to throw a paid bitmap away when merging shards.
    /// </summary>
    public int Absorb(VectorMemoryStore other, Func<string, SummaryLayer, bool>? keep = null)
    {
        var present = _items.Select(i => (i.OwnerId, i.Layer)).ToHashSet();
        var taken = 0;
        foreach (var record in other._items)
        {
            if (present.Contains((record.OwnerId, record.Layer))) continue;
            if (keep is not null && !keep(record.OwnerId, record.Layer)) continue;
            Add(record.OwnerId, record.Layer, record.Vector, record.TextHash);
            present.Add((record.OwnerId, record.Layer));
            taken++;
        }

        return taken;
    }

    public void Add(string ownerId, SummaryLayer layer, float[] vector, string textHash = "")
    {
        if (vector.Length == 0) return;
        _items.RemoveAll(i => i.OwnerId == ownerId && i.Layer == layer);
        _items.Add(new VectorRecord { OwnerId = ownerId, Layer = layer, Vector = vector, TextHash = textHash });
    }

    /// <summary>
    /// The stored vector for a summary plus the hash of the text it was built from, so a caller can
    /// tell a still-valid vector from a stale one. Null when nothing is stored.
    /// </summary>
    public (float[] Vector, string TextHash)? Get(string ownerId, SummaryLayer layer)
    {
        foreach (var record in _items)
            if (record.OwnerId == ownerId && record.Layer == layer)
                return (record.Vector, record.TextHash);
        return null;
    }

    /// <summary>
    /// Drops every vector whose summary no longer exists or is no longer wanted, reporting how many
    /// went. Replaces clear-then-rebuild, which discarded vectors that were still perfectly valid
    /// and forced a full re-embed on every run.
    /// </summary>
    public int RemoveExcept(IReadOnlySet<(string OwnerId, SummaryLayer Layer)> keep) =>
        _items.RemoveAll(i => !keep.Contains((i.OwnerId, i.Layer)));

    public IReadOnlyList<(string OwnerId, SummaryLayer Layer, double Score)> Search(float[] query, int limit = 5, SummaryLayer? layer = null)
    {
        if (query.Length == 0) return Array.Empty<(string, SummaryLayer, double)>();
        return _items
            .Where(i => layer is null || i.Layer == layer)
            .Select(i => (i.OwnerId, i.Layer, Score: Cosine(query, i.Vector)))
            .Where(r => r.Score > 0)
            .OrderByDescending(r => r.Score)
            .Take(limit)
            .ToList();
    }

    public async Task SaveAsync(string path, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = File.Create(path);
        await JsonSerializer.SerializeAsync(fs, _items, Options, ct).ConfigureAwait(false);
    }

    public async Task LoadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return;
        await using var fs = File.OpenRead(path);
        var records = await JsonSerializer.DeserializeAsync<List<VectorRecord>>(fs, Options, ct).ConfigureAwait(false);
        _items.Clear();
        if (records is not null) _items.AddRange(records);
    }

    private static double Cosine(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        if (na == 0 || nb == 0) return 0;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private sealed class VectorRecord
    {
        public string OwnerId { get; set; } = "";
        public SummaryLayer Layer { get; set; }
        public float[] Vector { get; set; } = Array.Empty<float>();

        /// <summary>Hash of the summary text this vector was built from. Empty for vectors written
        /// before this was recorded: those are rebuilt once and then reused.</summary>
        public string TextHash { get; set; } = "";
    }
}
