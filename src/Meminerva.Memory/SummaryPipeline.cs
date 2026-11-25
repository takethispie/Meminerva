using System.Diagnostics;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>Options for a summarization run.</summary>
public sealed class SummaryPipelineOptions
{
    // Bump whenever the prompt/grounding changes so existing summaries are seen as stale.
    public string PromptVersion { get; set; } = "v2";
    public IReadOnlyList<SummaryLayer> Layers { get; set; } = new[]
    {
        SummaryLayer.Technical, SummaryLayer.Implementation, SummaryLayer.Domain, SummaryLayer.Role,
    };
    public bool IncludeTypes { get; set; } = true;
    public bool IncludeRollups { get; set; } = true;

    /// <summary>Regenerate everything, ignoring content hashes.</summary>
    public bool Force { get; set; }
}

/// <summary>Outcome of a summarization run.</summary>
public sealed class SummaryReport
{
    public int Generated { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int RollupsGenerated { get; set; }
    public TimeSpan Elapsed { get; set; }
    public List<string> Errors { get; set; } = new();

    public override string ToString() =>
        $"generated={Generated} skipped={Skipped} rollups={RollupsGenerated} failed={Failed} in {Elapsed.TotalSeconds:F1}s";
}

/// <summary>
/// Drives summarization with content-hash invalidation: only symbols whose hash changed
/// (or whose prompt version changed) are re-summarized. Rollups synthesize from children.
/// </summary>
public sealed class SummaryPipeline
{
    private readonly CodeGraph _graph;
    private readonly ISummarizer _summarizer;
    private readonly NeighborhoodBuilder _neighborhood;

    public SummaryPipeline(CodeGraph graph, ISummarizer summarizer)
    {
        _graph = graph;
        _summarizer = summarizer;
        _neighborhood = new NeighborhoodBuilder(graph);
    }

    public async Task<SummaryReport> RunAsync(SummaryPipelineOptions? options = null, CancellationToken ct = default)
    {
        var opts = options ?? new SummaryPipelineOptions();
        var report = new SummaryReport();
        var sw = Stopwatch.StartNew();

        var targets = _graph.NodesOfKind(NodeKind.Member).ToList();
        if (opts.IncludeTypes) targets.AddRange(_graph.NodesOfKind(NodeKind.Type));

        foreach (var node in targets)
        {
            ct.ThrowIfCancellationRequested();
            var ctx = _neighborhood.Build(node.Id);
            foreach (var layer in opts.Layers)
            {
                var key = $"{node.Id}::{layer}";
                if (!opts.Force
                    && _graph.Summaries.TryGetValue(key, out var existing)
                    && existing.SourceHash == (node.SourceHash ?? "")
                    && existing.PromptVersion == opts.PromptVersion)
                {
                    report.Skipped++;
                    continue;
                }

                try
                {
                    var result = await _summarizer.SummarizeAsync(
                        new SummaryRequest { Target = node, Layer = layer, Context = ctx }, ct).ConfigureAwait(false);

                    _graph.Summaries[key] = new SummaryNode
                    {
                        OwnerId = node.Id,
                        Layer = layer,
                        Text = result.Text,
                        Model = _summarizer.Name,
                        PromptVersion = opts.PromptVersion,
                        SourceHash = node.SourceHash ?? "",
                        GeneratedAt = DateTimeOffset.UtcNow,
                        Confidence = result.Confidence,
                        CitedSymbols = result.CitedSymbols,
                    };
                    report.Generated++;
                }
                catch (Exception ex)
                {
                    report.Failed++;
                    report.Errors.Add($"{key}: {ex.Message}");
                    if (report.Errors.Count > 20) report.Errors.RemoveAt(0);
                }
            }
        }

        if (opts.IncludeRollups) GenerateRollups(opts, report);

        report.Elapsed = sw.Elapsed;
        return report;
    }

    private void GenerateRollups(SummaryPipelineOptions opts, SummaryReport report)
    {
        foreach (var type in _graph.NodesOfKind(NodeKind.Type).ToList())
        {
            var childSummaries = _graph.Outgoing(type.Id, EdgeKind.Contains)
                .Select(e => _graph.Node(e.TargetId))
                .Where(n => n is { Kind: NodeKind.Member })
                .Select(m => _graph.Summaries.TryGetValue($"{m!.Id}::{SummaryLayer.Domain}", out var s) ? s.Text : null)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t!)
                .ToList();

            var key = $"{type.Id}::{SummaryLayer.Rollup}";
            if (!opts.Force
                && _graph.Summaries.TryGetValue(key, out var existing)
                && existing.SourceHash == (type.SourceHash ?? ""))
            {
                continue;
            }

            var kind = type.GetMeta("typeKind") ?? "type";
            // De-duplicate: members of one type often share phrasing, and repeating it just
            // burns the agent's context window.
            var distinct = childSummaries.Distinct().Take(6).Select(s => Truncate(s, 200)).ToList();
            var text = distinct.Count == 0
                ? $"{type.Name} ({kind}). No member summaries available."
                : $"{type.Name} ({kind}) groups {childSummaries.Count} member(s): " + string.Join(" ", distinct);

            _graph.Summaries[key] = new SummaryNode
            {
                OwnerId = type.Id,
                Layer = SummaryLayer.Rollup,
                Text = text,
                Model = "rollup",
                PromptVersion = opts.PromptVersion,
                SourceHash = type.SourceHash ?? "",
                GeneratedAt = DateTimeOffset.UtcNow,
                Confidence = 0.5,
            };
            report.RollupsGenerated++;
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "...";
}
