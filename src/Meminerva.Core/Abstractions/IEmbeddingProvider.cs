namespace Meminerva.Core.Abstractions;

/// <summary>Turns text into a vector for semantic recall over summaries.</summary>
public interface IEmbeddingProvider
{
    string Name { get; }
    int Dimensions { get; }
    Task<float[]> EmbedAsync(string text, CancellationToken ct = default);
}
