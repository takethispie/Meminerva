namespace Meminerva.Core.Abstractions;

/// <summary>Turns text into a vector for semantic recall over summaries.</summary>
public interface IEmbeddingProvider
{
    string Name { get; }
    int Dimensions { get; }
    Task<float[]> EmbedAsync(string text, CancellationToken ct = default);

    /// <summary>
    /// Embeds several texts in as few requests as the provider allows. The result is positional:
    /// element i is the vector for texts[i]. Providers that cannot batch inherit this loop, so
    /// batching stays an optimisation rather than something every implementation must support.
    /// </summary>
    async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var vectors = new List<float[]>(texts.Count);
        foreach (var text in texts)
            vectors.Add(await EmbedAsync(text, ct).ConfigureAwait(false));
        return vectors;
    }
}
