using System.Text;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Utilities;

namespace Meminerva.Memory;

/// <summary>
/// A dependency-free bag-of-tokens hashing embedding. Not as good as a learned model, but
/// it makes the semantic path real and runnable offline. Swap for a MEAI
/// IEmbeddingGenerator-backed provider in production.
/// </summary>
public sealed class HashingEmbeddingProvider : IEmbeddingProvider
{
    private const int Dim = 256;

    public string Name => "hashing-256";
    public int Dimensions => Dim;

    public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        var vector = new float[Dim];
        foreach (var token in Tokenize(text))
        {
            var hash = Hashing.Stable(token, 8);
            var index = (int)(Convert.ToUInt32(hash, 16) % Dim);
            vector[index] += 1f;
        }

        double norm = 0;
        for (int i = 0; i < Dim; i++) norm += vector[i] * vector[i];
        norm = Math.Sqrt(norm);
        if (norm > 0) for (int i = 0; i < Dim; i++) vector[i] = (float)(vector[i] / norm);

        return Task.FromResult(vector);
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
