using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Storage;

namespace Meminerva.Memory;

/// <summary>Projects generated summaries into the vector store for semantic recall.</summary>
public static class EmbeddingIndexer
{
    public static async Task<int> BuildAsync(
        CodeGraph graph,
        IEmbeddingProvider provider,
        VectorMemoryStore store,
        IReadOnlyList<SummaryLayer>? layers = null,
        CancellationToken ct = default)
    {
        store.Clear();
        int count = 0;
        foreach (var summary in graph.Summaries.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (layers is not null && !layers.Contains(summary.Layer)) continue;
            if (string.IsNullOrWhiteSpace(summary.Text)) continue;
            var vector = await provider.EmbedAsync(summary.Text, ct).ConfigureAwait(false);
            store.Add(summary.OwnerId, summary.Layer, vector);
            count++;
        }
        return count;
    }
}
