using System.Text.Json;

namespace Meminerva.Core.Utilities;

/// <summary>
/// A content-hash manifest of source files, used to decide what actually changed between
/// indexing runs so unchanged work (and its summaries) can be reused.
/// </summary>
public sealed class FileManifest
{
    public Dictionary<string, string> Hashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static FileManifest Scan(string rootDirectory)
    {
        var manifest = new FileManifest();
        var root = Path.GetFullPath(rootDirectory);
        foreach (var file in EnumerateSourceFiles(root))
        {
            try
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                manifest.Hashes[relative] = Hashing.Stable(File.ReadAllText(file), 32);
            }
            catch (IOException)
            {
                // File disappeared mid-scan; ignore.
            }
        }
        return manifest;
    }

    public static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/")
                || normalized.Contains("/.git/") || normalized.Contains("/.meminerva/"))
                continue;
            yield return file;
        }
    }

    /// <summary>Files added, removed, or modified relative to <paramref name="previous"/>.</summary>
    public IReadOnlyList<string> ChangedFiles(FileManifest previous)
    {
        var changed = Hashes
            .Where(kv => !previous.Hashes.TryGetValue(kv.Key, out var hash) || hash != kv.Value)
            .Select(kv => kv.Key)
            .Concat(previous.Hashes.Keys.Where(k => !Hashes.ContainsKey(k)))
            .Distinct()
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return changed;
    }

    public async Task SaveAsync(string path, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = File.Create(path);
        await JsonSerializer.SerializeAsync(fs, this, cancellationToken: ct).ConfigureAwait(false);
    }

    public static async Task<FileManifest> LoadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return new FileManifest();
        await using var fs = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<FileManifest>(fs, cancellationToken: ct).ConfigureAwait(false)
               ?? new FileManifest();
    }
}
