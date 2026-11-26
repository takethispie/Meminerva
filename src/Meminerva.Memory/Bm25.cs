namespace Meminerva.Memory;

/// <summary>
/// Okapi BM25 over the summary corpus. Lexical matching is what actually finds exact
/// identifiers ("PlaceOrder", "EdgeKind.References") that embeddings blur away.
/// </summary>
public static class Bm25
{
    private const double K1 = 1.2;
    private const double B = 0.75;

    public static IReadOnlyList<(string Key, double Score)> Rank(
        string query,
        IReadOnlyList<(string Key, string Text)> documents,
        int limit)
    {
        var queryTerms = TextTokenizer.Tokenize(query).Distinct().ToArray();
        if (queryTerms.Length == 0 || documents.Count == 0) return Array.Empty<(string, double)>();

        var tokenized = documents.Select(d => TextTokenizer.Tokenize(d.Text).ToArray()).ToArray();
        var lengths = tokenized.Select(t => (double)t.Length).ToArray();
        var averageLength = lengths.Average();
        if (averageLength <= 0) averageLength = 1;

        var documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var terms in tokenized)
            foreach (var term in terms.Distinct())
                documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;

        var ranked = new List<(string Key, double Score)>();
        for (int i = 0; i < documents.Count; i++)
        {
            var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var term in tokenized[i])
                frequencies[term] = frequencies.GetValueOrDefault(term) + 1;

            double score = 0;
            foreach (var term in queryTerms)
            {
                if (!frequencies.TryGetValue(term, out var termFrequency) || termFrequency == 0) continue;

                var frequency = documentFrequency.GetValueOrDefault(term);
                var idf = Math.Log(1 + (documents.Count - frequency + 0.5) / (frequency + 0.5));
                var denominator = termFrequency + K1 * (1 - B + B * lengths[i] / averageLength);
                score += idf * termFrequency * (K1 + 1) / denominator;
            }

            if (score > 0) ranked.Add((documents[i].Key, score));
        }

        return ranked.OrderByDescending(r => r.Score).Take(limit).ToList();
    }
}
