using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Core.Utilities;
using Meminerva.Storage;

namespace Meminerva.Memory;

/// <summary>What an embedding pass did, so a near-no-op re-run is visible rather than assumed.</summary>
public sealed class EmbeddingIndexReport
{
    public int Generated { get; set; }
    public int Reused { get; set; }
    public int Removed { get; set; }
    public int Failed { get; set; }

    /// <summary>Provider requests actually made. Far below the summary count is the point.</summary>
    public int Calls { get; set; }
    public List<string> Errors { get; } = new();

    public override string ToString() =>
        $"embedded={Generated} reused={Reused} pruned={Removed} failed={Failed} calls={Calls}";
}

/// <summary>Tuning for the embedding pass.</summary>
public sealed record EmbeddingIndexOptions
{
    /// <summary>Restrict to these layers (null = every layer).</summary>
    public IReadOnlyList<SummaryLayer>? Layers { get; init; }

    /// <summary>How many summary texts to send per request.</summary>
    public int BatchSize { get; init; } = 64;

    /// <summary>How many batch requests to keep in flight.</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>
    /// Reuse a stored vector when the text it was built from is unchanged. Keyed on the text, not
    /// the symbol's source hash, because the text is the actual input: a prompt or summariser
    /// change rewrites it without the symbol's source changing at all.
    /// </summary>
    public bool Reuse { get; init; } = true;
}

/// <summary>Projects generated summaries into the vector store for semantic recall.</summary>
public static class EmbeddingIndexer
{
    public static async Task<EmbeddingIndexReport> BuildAsync(
        CodeGraph graph,
        IEmbeddingProvider provider,
        VectorMemoryStore store,
        EmbeddingIndexOptions? options = null,
        CancellationToken ct = default)
    {
        var opts = options ?? new EmbeddingIndexOptions();
        var report = new EmbeddingIndexReport();

        var wanted = graph.Summaries.Values
            .Where(s => (opts.Layers is null || opts.Layers.Contains(s.Layer))
                        && !string.IsNullOrWhiteSpace(s.Text))
            .ToList();

        // Hash of the embedded text - the only thing (besides the provider) a vector depends on.
        var textHashes = new Dictionary<(string OwnerId, SummaryLayer Layer), string>(wanted.Count);
        foreach (var summary in wanted)
            textHashes[(summary.OwnerId, summary.Layer)] = Hashing.Stable(summary.Text, 16);

        var pending = new List<SummaryNode>(wanted.Count);
        foreach (var summary in wanted)
        {
            var key = (summary.OwnerId, summary.Layer);
            if (opts.Reuse && store.Get(summary.OwnerId, summary.Layer) is { } prior
                && prior.TextHash.Length > 0
                && prior.TextHash == textHashes[key])
            {
                report.Reused++;
                continue;
            }

            pending.Add(summary);
        }

        // Drop vectors whose summary is gone or no longer wanted. The previous clear-then-rebuild
        // threw away every still-valid vector on every run.
        report.Removed = store.RemoveExcept(textHashes.Keys.ToHashSet());

        var size = Math.Max(1, opts.BatchSize);
        var batches = new List<List<SummaryNode>>();
        for (int i = 0; i < pending.Count; i += size)
            batches.Add(pending.GetRange(i, Math.Min(size, pending.Count - i)));

        // Writes are serialised; the requests are not - they are latency-bound like the model calls.
        var gate = new SemaphoreSlim(1, 1);
        try
        {
            await Parallel.ForEachAsync(
                batches,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, opts.MaxConcurrency), CancellationToken = ct },
                async (batch, token) =>
                    await EmbedBatchAsync(provider, store, batch, textHashes, gate, report, token).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Dispose();
        }

        return report;
    }

    /// <summary>
    /// Embeds one batch, halving it on failure. Batching concentrates risk: one input over the
    /// provider's per-request limit, or a batch size it refuses, would otherwise lose the whole
    /// batch. Splitting degrades to one call per text - the behaviour before batching existed.
    /// </summary>
    private static async Task EmbedBatchAsync(
        IEmbeddingProvider provider,
        VectorMemoryStore store,
        List<SummaryNode> batch,
        IReadOnlyDictionary<(string OwnerId, SummaryLayer Layer), string> textHashes,
        SemaphoreSlim gate,
        EmbeddingIndexReport report,
        CancellationToken ct)
    {
        if (batch.Count == 0) return;

        try
        {
            var vectors = await provider
                .EmbedBatchAsync(batch.Select(s => s.Text).ToArray(), ct)
                .ConfigureAwait(false);

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                report.Calls++;
                for (int i = 0; i < batch.Count; i++)
                {
                    var vector = i < vectors.Count ? vectors[i] : Array.Empty<float>();
                    if (vector.Length == 0)
                    {
                        report.Failed++;
                        continue;
                    }

                    var summary = batch[i];
                    store.Add(summary.OwnerId, summary.Layer, vector,
                        textHashes[(summary.OwnerId, summary.Layer)]);
                    report.Generated++;
                }
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception) when (batch.Count > 1)
        {
            var mid = batch.Count / 2;
            await EmbedBatchAsync(provider, store, batch.Take(mid).ToList(), textHashes, gate, report, ct).ConfigureAwait(false);
            await EmbedBatchAsync(provider, store, batch.Skip(mid).ToList(), textHashes, gate, report, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                report.Calls++;
                report.Failed++;
                report.Errors.Add($"{batch[0].OwnerId}::{batch[0].Layer}: {ex.Message}");
                if (report.Errors.Count > 20) report.Errors.RemoveAt(0);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
