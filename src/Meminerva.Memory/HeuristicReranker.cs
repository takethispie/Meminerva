using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>
/// Scores candidates on query-term coverage plus symbol-name agreement. Cheap, deterministic and
/// explainable; a cross-encoder or LLM reranker can replace it via <see cref="IReranker"/>.
/// </summary>
public sealed class HeuristicReranker : IReranker
{
    // Retrieval weight is deliberately the largest: scoring on lexical signals alone would zero
    // out a vector-only match (a paraphrase sharing no words), cancelling the embeddings retriever
    // for exactly the queries it exists to serve.
    private const double RetrievalWeight = 1.0;
    private const double CoverageWeight = 0.6;
    private const double NameWeight = 0.4;

    private readonly CodeGraph _graph;

    public HeuristicReranker(CodeGraph graph) => _graph = graph;

    public string Name => "heuristic";

    public IReadOnlyList<SummaryHit> Rerank(string query, IReadOnlyList<SummaryHit> candidates, int limit)
    {
        var terms = TextTokenizer.Tokenize(query).Distinct().ToArray();
        if (terms.Length == 0) return candidates.Take(limit).ToList();

        var topRetrievalScore = candidates.Max(c => c.Score);
        if (topRetrievalScore <= 0) topRetrievalScore = 1;

        // OrderByDescending is stable, so equal scores keep the fused ordering.
        return candidates
            .Select(hit => (Hit: hit, Score: Score(hit, terms, topRetrievalScore)))
            .OrderByDescending(x => x.Score)
            .Take(limit)
            .Select(x => new SummaryHit { Summary = x.Hit.Summary, Score = x.Score })
            .ToList();
    }

    private double Score(SummaryHit hit, string[] terms, double topRetrievalScore)
    {
        // Rank information from both retrievers is preserved, normalised to 0..1.
        var retrieval = (hit.Score / topRetrievalScore) * RetrievalWeight;

        var text = TextTokenizer.Tokenize(hit.Summary.Text).ToHashSet(StringComparer.Ordinal);
        var coverage = terms.Count(text.Contains) / (double)terms.Length;

        var owner = _graph.Node(hit.Summary.OwnerId);
        double nameAgreement = 0;
        if (owner is not null)
        {
            var name = TextTokenizer.Tokenize(owner.Name).ToHashSet(StringComparer.Ordinal);
            if (name.Count > 0) nameAgreement = terms.Count(name.Contains) / (double)terms.Length;
        }

        return retrieval + (coverage * CoverageWeight) + (nameAgreement * NameWeight);
    }
}
