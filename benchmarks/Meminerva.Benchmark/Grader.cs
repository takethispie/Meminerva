using System.Text.RegularExpressions;

namespace Meminerva.Benchmark;

/// <summary>How an answer scored against the graph's ground truth for that question.</summary>
public sealed record Grade(
    int Gold,
    int Found,
    int Missing,
    IReadOnlyList<string> MissingNames,
    IReadOnlyList<string> Invented)
{
    public double Recall => Gold == 0 ? 0 : (double)Found / Gold;
    public bool Perfect => Gold > 0 && Missing == 0;
}

/// <summary>
/// Scores an answer against compiler-derived ground truth.
/// <para>
/// Both strategies are asked for the same machine-checkable closing line
/// (<c>Symbols: Name1, Name2</c>) so grading reads a declared list rather than guessing which
/// identifiers in the prose were meant as answers. Counting tokens without this check would be
/// meaningless: answering worse always costs fewer tokens.
/// </para>
/// </summary>
public static class Grader
{
    private static readonly Regex SymbolsLine =
        new(@"(?im)^\s*Symbols\s*:\s*(.+)$", RegexOptions.Compiled);

    private static readonly Regex Identifier =
        new(@"[A-Za-z_][A-Za-z0-9_]{2,}", RegexOptions.Compiled);

    public static Grade Judge(string answer, IReadOnlyList<string> gold, IReadOnlySet<string> knownNames)
    {
        var declared = Declared(answer);

        // Recall is measured on the gold set: did it find the right things. Names are matched by
        // simple name, which both strategies can express (grep sees names, not doc-comment ids).
        var found = gold.Where(g => declared.Contains(g) || MentionedAsWord(answer, g)).Distinct().ToList();
        var missing = gold.Where(g => !found.Contains(g)).ToList();

        // Anything declared that matches no symbol in the graph at all was invented; a declared name
        // that simply is not in the gold set is extra, not wrong, so it is not counted against it.
        var invented = declared
            .Where(d => !knownNames.Contains(d))
            .Distinct()
            .ToList();

        return new Grade(gold.Count, found.Count, missing.Count, missing, invented);
    }

    /// <summary>Names from the closing line, or every identifier-like token if the model omitted it.</summary>
    public static HashSet<string> Declared(string answer)
    {
        var line = SymbolsLine.Match(answer);
        var source = line.Success ? line.Groups[1].Value : answer;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Identifier.Matches(source))
            names.Add(match.Value);
        return names;
    }

    private static bool MentionedAsWord(string answer, string name) =>
        Regex.IsMatch(answer, $@"(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])");
}
