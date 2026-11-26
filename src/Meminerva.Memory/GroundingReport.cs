using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>One layer's grounding coverage.</summary>
public sealed record GroundingRow(
    string Layer,
    int Summaries,
    int Cited,
    int UncitedWithEvidence,
    int UncitedWithoutEvidence)
{
    public double Coverage => Summaries == 0 ? 0 : (double)Cited / Summaries;
}

/// <summary>
/// How many summaries actually cite the evidence they were built from.
/// <para>
/// The headline coverage is the less interesting number. <see cref="Fixable"/> is the useful one:
/// the uncited summaries whose prompt did contain a citable id. Those are what a better prompt can
/// recover, as opposed to symbols whose neighborhood is genuinely empty. Reporting one number
/// without the other makes a prompt problem and a data problem look identical.
/// </para>
/// </summary>
public sealed class GroundingReport
{
    /// <summary>
    /// Edge kinds the prompt renders with an id in brackets, which is what makes them citable.
    /// Contains is hierarchy, not neighborhood, and is never shown as evidence.
    /// </summary>
    private static readonly HashSet<EdgeKind> Citable = new()
    {
        EdgeKind.Calls,
        EdgeKind.References,
        EdgeKind.UsesType,
        EdgeKind.Inherits,
        EdgeKind.Implements,
        EdgeKind.Overrides,
        EdgeKind.ReturnsType,
        EdgeKind.HasParameter,
        EdgeKind.DecoratedWith,
    };

    /// <summary>
    /// Producers that are not scored. The deterministic summarizer fills CitedSymbols structurally
    /// (declaring type, callers, callees) without writing them into the prose, and rollups carry
    /// none at all. Counting them would inflate the one number that answers the real question:
    /// does the prompt make the model cite what it relied on?
    /// </summary>
    private static readonly HashSet<string> NotScored =
        new(StringComparer.OrdinalIgnoreCase) { "deterministic", "rollup" };

    public IReadOnlyList<GroundingRow> Rows { get; private init; } = Array.Empty<GroundingRow>();

    public int Summaries => Rows.Sum(r => r.Summaries);
    public int Cited => Rows.Sum(r => r.Cited);

    /// <summary>Uncited summaries whose prompt still supplied at least one citable id.</summary>
    public int Fixable => Rows.Sum(r => r.UncitedWithEvidence);

    public int Unfixable => Rows.Sum(r => r.UncitedWithoutEvidence);

    public double Coverage => Summaries == 0 ? 0 : (double)Cited / Summaries;

    /// <param name="promptVersion">
    /// Score only summaries written by this prompt version. This is what makes a cheap trial run
    /// readable: probe a handful of symbols at the new version and measure exactly those, instead
    /// of reading a corpus average that the old summaries dominate.
    /// </param>
    public static GroundingReport Build(CodeGraph graph, string? promptVersion = null)
    {
        // How many citable ids the prompt would have shown for each owner.
        var evidence = new Dictionary<string, int>();
        foreach (var edge in graph.Edges)
        {
            if (!Citable.Contains(edge.Kind)) continue;
            evidence[edge.SourceId] = evidence.GetValueOrDefault(edge.SourceId) + 1;
            evidence[edge.TargetId] = evidence.GetValueOrDefault(edge.TargetId) + 1;
        }

        var scored = graph.Summaries.Values
            .Where(s => !NotScored.Contains(s.Model))
            .Where(s => promptVersion is null || s.PromptVersion == promptVersion);

        var rows = new List<GroundingRow>();
        foreach (var layer in scored.GroupBy(s => s.Layer).OrderBy(g => g.Key.ToString()))
        {
            int cited = 0, withEvidence = 0, without = 0;
            foreach (var summary in layer)
            {
                if (summary.CitedSymbols.Count > 0)
                {
                    cited++;
                }
                else if (evidence.GetValueOrDefault(summary.OwnerId) > 0)
                {
                    withEvidence++;
                }
                else
                {
                    without++;
                }
            }

            rows.Add(new GroundingRow(layer.Key.ToString(), layer.Count(), cited, withEvidence, without));
        }

        return new GroundingReport { Rows = rows };
    }
}
