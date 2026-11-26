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

    /// <summary>
    /// Regenerate everything, ignoring content hashes. Also the explicit override for overwriting
    /// summaries produced by a summariser whose output is not free to recompute.
    /// </summary>
    public bool Force { get; set; }

    /// <summary>
    /// Persist partial progress every N symbols. A long LLM run that fails near the end must not
    /// throw away the calls already paid for. Keep this well below the symbol count: a checkpoint
    /// that only lands after the whole run is no checkpoint at all. 0 disables.
    /// </summary>
    public int FlushEvery { get; set; } = 25;

    /// <summary>
    /// Summarize at most this many symbols (0 = all). Lets a first live run validate the provider
    /// on a handful of symbols instead of paying for the whole graph.
    /// </summary>
    public int MaxSymbols { get; set; }
}

/// <summary>Live progress, reported after every symbol so a long run is visibly alive.</summary>
public sealed record SummaryProgress(
    int Completed,
    int Total,
    TimeSpan Elapsed,
    int Generated,
    int Failed,
    int Skipped);

/// <summary>Outcome of a summarization run.</summary>
public sealed class SummaryReport
{
    public int Generated { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int RollupsGenerated { get; set; }

    /// <summary>
    /// Summaries regenerated even though a *different* summariser had written them. Worth
    /// surfacing: it is the difference between upgrading deterministic text to LLM text, and
    /// overwriting paid-for LLM text by running without --llm.
    /// </summary>
    public int ReplacedFromDifferentProducer { get; set; }
    public TimeSpan Elapsed { get; set; }
    public List<string> Errors { get; set; } = new();

    public override string ToString() =>
        $"generated={Generated} skipped={Skipped} rollups={RollupsGenerated} failed={Failed} in {Elapsed.TotalSeconds:F1}s"
        + (ReplacedFromDifferentProducer > 0 ? $"  (replaced {ReplacedFromDifferentProducer} from another summariser)" : "");
}

/// <summary>
/// Drives summarization with content-hash invalidation: only symbols whose hash changed
/// (or whose prompt version changed) are re-summarized. Rollups synthesize from children.
/// </summary>
public sealed class SummaryPipeline
{
    /// <summary>
    /// Producers whose output costs nothing to recompute, so overwriting theirs needs no
    /// confirmation. Anything else - an LLM call, a human edit - represents work that cost
    /// something and is protected behind <see cref="SummaryPipelineOptions.Force"/>.
    /// </summary>
    private static readonly HashSet<string> FreeProducers =
        new(StringComparer.OrdinalIgnoreCase) { "deterministic", "rollup" };

    private readonly CodeGraph _graph;
    private readonly ISummarizer _summarizer;
    private readonly NeighborhoodBuilder _neighborhood;
    private readonly Func<CodeGraph, Task>? _flush;
    private readonly Action<SummaryProgress>? _progress;

    /// <param name="flush">
    /// Optional hook invoked every <see cref="SummaryPipelineOptions.FlushEvery"/> symbols so a
    /// long run can persist partial progress instead of losing it to a late failure.
    /// </param>
    /// <param name="progress">Optional progress sink, invoked once per symbol.</param>
    public SummaryPipeline(CodeGraph graph, ISummarizer summarizer,
        Func<CodeGraph, Task>? flush = null, Action<SummaryProgress>? progress = null)
    {
        _graph = graph;
        _summarizer = summarizer;
        _neighborhood = new NeighborhoodBuilder(graph);
        _flush = flush;
        _progress = progress;
    }

    public async Task<SummaryReport> RunAsync(SummaryPipelineOptions? options = null, CancellationToken ct = default)
    {
        var opts = options ?? new SummaryPipelineOptions();
        var report = new SummaryReport();
        var sw = Stopwatch.StartNew();

        var targets = _graph.NodesOfKind(NodeKind.Member).ToList();
        if (opts.IncludeTypes) targets.AddRange(_graph.NodesOfKind(NodeKind.Type));
        if (opts.MaxSymbols > 0 && targets.Count > opts.MaxSymbols)
            targets = targets.Take(opts.MaxSymbols).ToList();

        // Refuse BEFORE making any calls: overwriting an LLM's (or a human's) summaries by running
        // a cheaper summariser over them destroys work that cannot be regenerated for free.
        GuardAgainstOverwritingCostlyWork(targets, opts);

        var processed = 0;

        foreach (var node in targets)
        {
            ct.ThrowIfCancellationRequested();
            var ctx = _neighborhood.Build(node.Id);
            foreach (var layer in opts.Layers)
            {
                var key = $"{node.Id}::{layer}";
                // Model is part of the identity: without it, running the deterministic path over
                // an LLM-summarized graph would skip nothing and silently overwrite every
                // paid-for LLM summary with template text.
                if (!opts.Force
                    && _graph.Summaries.TryGetValue(key, out var existing)
                    && existing.SourceHash == (node.SourceHash ?? "")
                    && existing.PromptVersion == opts.PromptVersion
                    && existing.Model == _summarizer.Name)
                {
                    report.Skipped++;
                    continue;
                }

                if (_graph.Summaries.TryGetValue(key, out var previous)
                    && !string.IsNullOrEmpty(previous.Model)
                    && previous.Model != _summarizer.Name
                    && previous.SourceHash == (node.SourceHash ?? ""))
                {
                    report.ReplacedFromDifferentProducer++;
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
                    // A summarizer's own domain modelling belongs in the graph. The deterministic
                    // summarizer is excluded so DomainConceptExtractor stays the one heuristic authority.
                    if (layer == SummaryLayer.Domain
                        && result.Provenance != Provenance.Heuristic
                        && !string.IsNullOrWhiteSpace(result.ConceptName))
                    {
                        DomainConceptExtractor.Record(_graph, node, result.ConceptName!, result.Provenance, result.Confidence);
                    }

                    report.Generated++;
                }
                catch (Exception ex)
                {
                    report.Failed++;
                    report.Errors.Add($"{key}: {ex.Message}");
                    if (report.Errors.Count > 20) report.Errors.RemoveAt(0);
                }
            }

            processed++;
            if (opts.FlushEvery > 0 && _flush is not null && processed % opts.FlushEvery == 0)
                await _flush(_graph).ConfigureAwait(false);

            _progress?.Invoke(new SummaryProgress(
                processed, targets.Count, sw.Elapsed, report.Generated, report.Failed, report.Skipped));
        }

        if (opts.IncludeRollups) GenerateRollups(opts, report);

        report.Elapsed = sw.Elapsed;
        return report;
    }

    private void GuardAgainstOverwritingCostlyWork(IReadOnlyList<GraphNode> targets, SummaryPipelineOptions opts)
    {
        if (opts.Force) return;

        var blocked = 0;
        string? producer = null;

        foreach (var node in targets)
        {
            foreach (var layer in opts.Layers)
            {
                if (!_graph.Summaries.TryGetValue($"{node.Id}::{layer}", out var existing)) continue;
                if (existing.Model == _summarizer.Name) continue;        // same producer: fine
                if (FreeProducers.Contains(existing.Model)) continue;    // free to recompute

                blocked++;
                producer ??= existing.Model;
            }
        }

        if (blocked == 0) return;

        var produces = _summarizer.Name;
        throw new InvalidOperationException(
            $"Refusing to overwrite {blocked} summar{(blocked == 1 ? "y" : "ies")} produced by '{producer}' " +
            $"with output from '{produces}'.\n" +
            $"  That work is not free to recompute. Pass --force if you really intend to replace it.\n" +
            $"  To keep it, use the summariser that produced it (for example --llm).");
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
