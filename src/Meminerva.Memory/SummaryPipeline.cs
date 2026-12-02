using System.Collections.Concurrent;
using System.Diagnostics;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Core.Utilities;

namespace Meminerva.Memory;

/// <summary>Options for a summarization run.</summary>
public sealed class SummaryPipelineOptions
{
    // Bump whenever the prompt/grounding changes so existing summaries are seen as stale.
    // v4: the Domain instruction no longer presents its format template as bare lines (a weak model
    //     continued that block instead of answering, in 2.4% of summaries), and answers are normalized
    //     before being stored, so every existing summary is potentially polluted and worth redoing.
    public string PromptVersion { get; set; } = "v4";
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

    /// <summary>
    /// Which slice of the graph this run owns. Lets several processes summarise disjoint parts of one graph in
    /// parallel - the expensive artefact is the calls, so this is the lever that turns a 7-hour run into an
    /// hour of four.
    /// </summary>
    public WorkPartition Partition { get; set; } = WorkPartition.All;

    /// <summary>
    /// How many summariser calls to keep in flight. A model call costs latency, not CPU, so
    /// overlapping them is the main speed-up available. 1 restores strictly sequential behaviour;
    /// lower it if the provider rate-limits (HTTP 429 shows up as failed summaries).
    /// </summary>
    public int MaxConcurrency { get; set; } = 8;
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
/// Calls run with bounded concurrency, since a model call costs latency rather than CPU.
/// </summary>
public sealed class SummaryPipeline
{
    /// <summary>
    /// Producers whose output costs nothing to recompute, so overwriting theirs needs no
    /// confirmation. Anything else - an LLM call, a human edit - represents work that cost
    /// something and is protected behind <see cref="SummaryPipelineOptions.Force"/>.
    /// </summary>
    private const string RollupModel = "rollup";

    private static readonly HashSet<string> FreeProducers =
        new(StringComparer.OrdinalIgnoreCase) { "deterministic", RollupModel };

    private readonly CodeGraph _graph;
    private readonly ISummarizer _summarizer;
    private readonly NeighborhoodBuilder _neighborhood;
    private readonly Func<IReadOnlyList<SummaryNode>, Task>? _flush;
    private readonly ConcurrentQueue<SummaryNode> _produced = new();
    private readonly Action<SummaryProgress>? _progress;

    /// <param name="flush">
    /// Optional hook invoked every <see cref="SummaryPipelineOptions.FlushEvery"/> symbols, carrying only the
    /// summaries produced since the previous call. A checkpoint must cost what it writes, not what the graph
    /// weighs, or the persistence spends more time than the model calls it protects.
    /// </param>
    /// <param name="progress">Optional progress sink, invoked once per symbol.</param>
    public SummaryPipeline(CodeGraph graph, ISummarizer summarizer,
        Func<IReadOnlyList<SummaryNode>, Task>? flush = null, Action<SummaryProgress>? progress = null)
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
        if (!opts.Partition.TakesEverything)
            targets = opts.Partition.Select(targets);

        if (opts.MaxSymbols > 0 && targets.Count > opts.MaxSymbols)
            targets = targets.Take(opts.MaxSymbols).ToList();

        // Refuse BEFORE making any calls: overwriting an LLM's (or a human's) summaries by running
        // a cheaper summariser over them destroys work that cannot be regenerated for free.
        GuardAgainstOverwritingCostlyWork(targets, opts);

        // Phase 1 (serial): decide the work. Every graph read happens here, which keeps the
        // parallel phase free of concurrent dictionary access.
        var work = new List<WorkItem>();
        foreach (var node in targets)
        {
            var ctx = _neighborhood.Build(node.Id);
            var sourceHash = node.SourceHash ?? "";

            foreach (var layer in opts.Layers)
            {
                var key = $"{node.Id}::{layer}";

                if (_graph.Summaries.TryGetValue(key, out var existing))
                {
                    // Model is part of the identity: an LLM-written summary is not reusable as
                    // template output, and vice versa.
                    if (!opts.Force
                        && existing.SourceHash == sourceHash
                        && existing.PromptVersion == opts.PromptVersion
                        && existing.Model == _summarizer.Name)
                    {
                        report.Skipped++;
                        continue;
                    }

                    if (!string.IsNullOrEmpty(existing.Model)
                        && existing.Model != _summarizer.Name
                        && existing.SourceHash == sourceHash)
                    {
                        report.ReplacedFromDifferentProducer++;
                    }
                }

                work.Add(new WorkItem(node, layer, ctx, key, sourceHash));
            }
        }

        // Phase 2 (parallel, bounded): the calls. Graph writes are serialised on the gate; the
        // calls are not, because latency - not CPU - is what this costs.
        var completed = 0;
        var gate = new SemaphoreSlim(1, 1);

        try
        {
            await Parallel.ForEachAsync(
                work,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, opts.MaxConcurrency),
                    CancellationToken = ct,
                },
                async (item, token) =>
                {
                    try
                    {
                        var result = await _summarizer.SummarizeAsync(
                            new SummaryRequest { Target = item.Node, Layer = item.Layer, Context = item.Context },
                            token).ConfigureAwait(false);

                        await gate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var produced = new SummaryNode
                            {
                                OwnerId = item.Node.Id,
                                Layer = item.Layer,
                                Text = result.Text,
                                Model = _summarizer.Name,
                                PromptVersion = opts.PromptVersion,
                                SourceHash = item.SourceHash,
                                GeneratedAt = DateTimeOffset.UtcNow,
                                Confidence = result.Confidence,
                                CitedSymbols = result.CitedSymbols,
                            };

                            _graph.Summaries[item.Key] = produced;
                            _produced.Enqueue(produced);

                            // A summarizer's own domain modelling belongs in the graph. The
                            // deterministic summarizer is excluded so DomainConceptExtractor stays
                            // the single heuristic authority.
                            if (item.Layer == SummaryLayer.Domain
                                && result.Provenance != Provenance.Heuristic
                                && !string.IsNullOrWhiteSpace(result.ConceptName))
                            {
                                DomainConceptExtractor.Record(
                                    _graph, item.Node, result.ConceptName!, result.Provenance, result.Confidence);
                            }

                            report.Generated++;
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }
                    catch (Exception ex)
                    {
                        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            report.Failed++;
                            report.Errors.Add($"{item.Key}: {ex.Message}");
                            if (report.Errors.Count > 20) report.Errors.RemoveAt(0);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }

                    var done = Interlocked.Increment(ref completed);

                    if (opts.FlushEvery > 0 && _flush is not null && done % opts.FlushEvery == 0)
                    {
                        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            var batch = new List<SummaryNode>();
                            while (_produced.TryDequeue(out var summary)) batch.Add(summary);
                            if (batch.Count > 0) await _flush(batch).ConfigureAwait(false);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }

                    // int reads are atomic, so a slightly stale count is fine for a progress line.
                    _progress?.Invoke(new SummaryProgress(
                        done, work.Count, sw.Elapsed, report.Generated, report.Failed, report.Skipped));
                }).ConfigureAwait(false);
        }
        finally
        {
            gate.Dispose();
        }

        if (opts.IncludeRollups) GenerateRollups(opts, report);

        report.Elapsed = sw.Elapsed;
        return report;
    }

    /// <summary>One planned summariser call, resolved serially before the parallel phase.</summary>
    private sealed record WorkItem(
        GraphNode Node,
        SummaryLayer Layer,
        NeighborhoodContext Context,
        string Key,
        string SourceHash);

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

            var kind = type.GetMeta("typeKind") ?? "type";
            // De-duplicate: members of one type often share phrasing, and repeating it just
            // burns the agent's context window.
            var distinct = childSummaries.Distinct().Take(6).Select(s => Truncate(s, 200)).ToList();

            // The invalidation key must cover the rollup's *inputs* - the child summaries it is
            // composed from. Hashing the type's own SourceHash does not work: that tracks its
            // members' *source* hashes, which do not move when a member is summarized. Keying on it
            // froze every rollup at whatever it said during the first run, which on an unfinished
            // first pass is the stub "No member summaries available" - and it stayed a stub even
            // once every member of the type had a real summary.
            var inputHash = Hashing.Stable(
                $"rollup|{type.Id}|{childSummaries.Count}|{string.Join('\u0001', distinct)}");

            var key = $"{type.Id}::{SummaryLayer.Rollup}";
            // The prompt version matters too: a prompt change rewrites every member's text while
            // this type's own source is untouched.
            if (!opts.Force
                && _graph.Summaries.TryGetValue(key, out var existing)
                && existing.SourceHash == inputHash
                && existing.PromptVersion == opts.PromptVersion
                && existing.Model == RollupModel)
            {
                continue;
            }

            var text = distinct.Count == 0
                ? $"{type.Name} ({kind}). No member summaries available."
                : $"{type.Name} ({kind}) groups {childSummaries.Count} member(s): " + string.Join(" ", distinct);

            _graph.Summaries[key] = new SummaryNode
            {
                OwnerId = type.Id,
                Layer = SummaryLayer.Rollup,
                Text = text,
                Model = RollupModel,
                PromptVersion = opts.PromptVersion,
                SourceHash = inputHash,
                GeneratedAt = DateTimeOffset.UtcNow,
                Confidence = 0.5,
            };
            report.RollupsGenerated++;
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "...";
}
