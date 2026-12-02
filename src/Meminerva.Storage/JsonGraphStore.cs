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

    /// <summary>
    /// Appended checkpoints live beside the graph, one JSON object per line. Loading replays them over the
    /// document, so an interrupted run resumes with everything it paid for; a full save compacts them away.
    /// </summary>
    public string JournalPath => FilePath + ".journal";

    public JsonGraphStore(string filePath) => FilePath = filePath;

    public async Task AppendSummariesAsync(IReadOnlyCollection<SummaryNode> summaries, CancellationToken ct = default)
    {
        if (summaries.Count == 0) return;

        var dir = Path.GetDirectoryName(Path.GetFullPath(JournalPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await using var stream = new FileStream(JournalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        await using var writer = new StreamWriter(stream);
        foreach (var summary in summaries)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(summary, SerializerOptions).AsMemory(), ct)
                .ConfigureAwait(false);
        }

        // Flush here, not at disposal: the point of a checkpoint is to survive the process dying right after it.
        await writer.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Replay the journal over a freshly loaded graph. A crash mid-append can leave one partial line; dropping
    /// that entry is correct (it was never fully written) but saying nothing would hide a real interruption.
    /// </summary>
    private void ApplyJournal(CodeGraph graph)
    {
        if (!File.Exists(JournalPath)) return;

        var applied = 0;
        var skipped = 0;
        foreach (var line in File.ReadLines(JournalPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var summary = JsonSerializer.Deserialize<SummaryNode>(line, SerializerOptions);
                if (summary is null || string.IsNullOrEmpty(summary.OwnerId)) continue;
                graph.Summaries[summary.Key] = summary;   // last write wins, as it did during the run
                applied++;
            }
            catch (JsonException)
            {
                skipped++;
            }
        }

        if (skipped > 0)
        {
            graph.Diagnostics.Add(
                $"Summary journal: {applied} checkpointed summaries applied, {skipped} partial entry skipped " +
                "(the run was interrupted mid-write; re-run summarize to fill the gap).");
        }
    }

    public async Task SaveAsync(CodeGraph graph, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = File.Create(FilePath);
        await JsonSerializer.SerializeAsync(fs, graph, SerializerOptions, ct).ConfigureAwait(false);

        // Compaction: the document now contains everything the journal held.
        if (File.Exists(JournalPath)) File.Delete(JournalPath);
    }

    public async Task<CodeGraph?> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(FilePath)) return null;
        await using var fs = File.OpenRead(FilePath);
        var graph = await JsonSerializer.DeserializeAsync<CodeGraph>(fs, SerializerOptions, ct).ConfigureAwait(false);
        if (graph is null) return null;
        ApplyJournal(graph);
        graph.RebuildIndexes();
        return graph;
    }

    public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(File.Exists(FilePath));
}
