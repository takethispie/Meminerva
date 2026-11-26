using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>What a recovery pass changed.</summary>
public sealed record CitationRecoveryReport(int Reparsed, int Canonicalised);

/// <summary>
/// Improves the citations on an already-stored corpus with **no model calls**. The summary text is
/// the parser's input and it is already on disk, so a parser fix, or an id whose doc-comment prefix
/// is wrong, can be corrected retroactively instead of re-paying for the summaries.
/// </summary>
public static class CitationRecovery
{
    public static CitationRecoveryReport Recover(CodeGraph graph)
    {
        // Symbol name (the id with its one-letter prefix stripped) -> the single node carrying it.
        // A name carried by more than one node records null and is never guessed at.
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes.Values)
        {
            var name = NamePart(node.Id);
            if (!byName.TryAdd(name, node.Id)) ambiguous.Add(name);
        }

        int reparsed = 0, canonicalised = 0;
        foreach (var summary in graph.Summaries.Values)
        {
            if (summary.CitedSymbols.Count == 0)
            {
                var cited = PromptBuilder.ExtractCitations(summary.Text);
                if (cited.Count > 0)
                {
                    summary.CitedSymbols.AddRange(cited);
                    reparsed++;
                }
            }

            for (int i = 0; i < summary.CitedSymbols.Count; i++)
            {
                var id = summary.CitedSymbols[i];
                if (id.Length == 0 || graph.Nodes.ContainsKey(id)) continue;

                // The model frequently names the right symbol with the wrong prefix (M: for a type,
                // P: for a method). Correct it only when exactly one node answers to that name.
                if (!ambiguous.Contains(NamePart(id)) && byName.TryGetValue(NamePart(id), out var resolved))
                {
                    summary.CitedSymbols[i] = resolved;
                    canonicalised++;
                }
            }

            if (canonicalised > 0 && summary.CitedSymbols.Count != summary.CitedSymbols.Distinct().Count())
            {
                var unique = summary.CitedSymbols.Distinct().ToList();
                summary.CitedSymbols.Clear();
                summary.CitedSymbols.AddRange(unique);
            }
        }

        return new CitationRecoveryReport(reparsed, canonicalised);
    }

    private static string NamePart(string id)
    {
        var colon = id.IndexOf(':');
        return colon >= 0 ? id[(colon + 1)..] : id;
    }
}
