using System.Text;
using Meminerva.Core.Model;
using Meminerva.Memory;
using Meminerva.Query;

namespace Meminerva.Benchmark;

/// <summary>The context handed to the model, and what it cost to assemble.</summary>
public sealed record ContextBundle(string Text, int Tokens, int Sources, int Dropped);

public interface IContextStrategy
{
    string Name { get; }
    Task<ContextBundle> BuildAsync(Question question, CancellationToken ct = default);
}

/// <summary>
/// Budgeted text assembly. Both strategies pack into the same token budget, otherwise the
/// comparison degenerates into a comparison of how much context each side was willing to spend.
/// </summary>
public sealed class Budget
{
    private readonly StringBuilder _text = new();
    private readonly int _max;

    public Budget(int maxTokens) => _max = maxTokens;

    public int BudgetTokens => _max;
    public int Added { get; private set; }
    public int Dropped { get; private set; }
    public int TokensUsed => Tokens.Estimate(_text.ToString());

    public bool TryAdd(string block)
    {
        if (string.IsNullOrWhiteSpace(block)) return false;
        if (TokensUsed + Tokens.Estimate(block) > _max)
        {
            Dropped++;
            return false;
        }

        _text.AppendLine(block);
        _text.AppendLine();
        Added++;
        return true;
    }

    public string Render() => _text.ToString().TrimEnd();
}

/// <summary>
/// The Meminerva strategy: compiler-derived structure plus the layered summaries.
/// <para>
/// For the structural families the subject is traversed, so the context contains the answer by
/// construction - that <em>is</em> the product, and the point of the benchmark is what it costs in
/// tokens versus what the baseline achieves by reading source. For <c>Locate</c> questions the
/// subject <em>is</em> the answer, so traversal is deliberately disabled and only retrieval runs;
/// otherwise the benchmark would be leaking its own answer key.
/// </para>
/// </summary>
public sealed class MeminervaContextStrategy : IContextStrategy
{
    private static readonly SummaryLayer[] Layers =
    {
        SummaryLayer.Technical, SummaryLayer.Implementation, SummaryLayer.Domain, SummaryLayer.Role,
    };

    private readonly CodeGraph _graph;
    private readonly MemoryQueryEngine _engine;
    private readonly NeighborhoodBuilder _neighborhood;
    private readonly int _maxTokens;

    public MeminervaContextStrategy(CodeGraph graph, MemoryQueryEngine engine, int maxTokens)
    {
        _graph = graph;
        _engine = engine;
        _neighborhood = new NeighborhoodBuilder(graph);
        _maxTokens = maxTokens;
    }

    public string Name => "meminerva";

    public async Task<ContextBundle> BuildAsync(Question question, CancellationToken ct = default)
    {
        var budget = new Budget(_maxTokens);

        bool traversable = question.Family is QuestionFamily.Impact
            or QuestionFamily.Dependencies or QuestionFamily.Explain;

        if (traversable && question.SubjectId is not null
            && _graph.Nodes.TryGetValue(question.SubjectId, out var subject))
        {
            var ctx = _neighborhood.Build(subject.Id);

            budget.TryAdd($"SYMBOL {subject.Kind} {subject.FullName} [{subject.Id}]");
            if (subject.Signature is not null) budget.TryAdd($"signature: {subject.Signature}");

            foreach (var layer in Layers) AddSummary(budget, subject.Id, layer);

            // An Explain question is graded on the callees it names, and the structural lists are
            // exactly that set. Handing them over would make the answer key part of the prompt, so
            // this family gets the summaries and the source instead - which is the claim a summary
            // layer actually makes: that the prose carries the behaviour.
            if (question.Family is not QuestionFamily.Explain)
            {
                AddNodes(budget, "CALLED BY (depends on this)", ctx.Callers);
                AddNodes(budget, "CALLS", ctx.Callees);
                AddNodes(budget, "USES (fields/properties/methods)", ctx.References);
                AddNodes(budget, "USED BY", ctx.ReferencedBy);
                AddNodes(budget, "BASE / RELATED TYPES", ctx.BaseTypes);
            }

            if (!string.IsNullOrWhiteSpace(ctx.SourceExcerpt))
                budget.TryAdd($"SOURCE\n{ctx.SourceExcerpt}");
        }
        else
        {
            // No traversal (a locate question): use the composite retrieval path, then expand each
            // hit one hop so the answer can still name concrete symbols.
            var result = await _engine.QueryAsync(question.Text, hops: 1, limit: 8, ct);

            foreach (var hit in result.Summaries)
                budget.TryAdd($"[{hit.Summary.Layer}] {hit.Summary.OwnerId}\n{hit.Summary.Text}");

            foreach (var seed in result.Seeds)
            {
                var ctx = _neighborhood.Build(seed.Node.Id);
                AddNodes(budget, $"RELATED TO {seed.Node.Name}", ctx.Callers.Concat(ctx.Callees));
                AddSummary(budget, seed.Node.Id, SummaryLayer.Domain);
            }
        }

        return new ContextBundle(budget.Render(), budget.TokensUsed, budget.Added, budget.Dropped);
    }

    private void AddSummary(Budget budget, string ownerId, SummaryLayer layer)
    {
        var key = $"{ownerId}::{layer}";
        if (_graph.Summaries.TryGetValue(key, out var summary) && !string.IsNullOrWhiteSpace(summary.Text))
            budget.TryAdd($"[{layer}] {summary.Text}");
    }

    private static void AddNodes(Budget budget, string title, IEnumerable<GraphNode> nodes)
    {
        var list = nodes.Select(n => $"{n.Name} [{n.Id}]").Distinct(StringComparer.Ordinal).Take(40).ToList();
        if (list.Count > 0) budget.TryAdd($"{title}: {string.Join(", ", list)}");
    }
}

/// <summary>
/// The baseline: keyword search then read the matching regions, which is what a coding agent does
/// today. Term extraction is deliberately crude because that is the real constraint on this
/// approach - the model only sees what a term search surfaced.
/// </summary>
public sealed class GrepContextStrategy : IContextStrategy
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "which", "symbols", "calls", "call", "what", "does", "code", "where", "that", "must",
        "the", "and", "for", "with", "from", "into", "this", "these", "those", "are", "was",
        "be", "how", "it", "by", "do", "is", "in", "on", "to", "a", "an", "of", "or", "part",
        "capability", "domain", "concept", "implements", "implement", "since", "last", "changed",
        "which", "uses", "used", "need", "represented",
    };

    private readonly List<(string Path, string[] Lines)> _files;
    private readonly string _root;
    private readonly int _maxTokens;

    public GrepContextStrategy(string repositoryRoot, int maxTokens)
    {
        _root = Path.GetFullPath(repositoryRoot);
        _maxTokens = maxTokens;
        _files = Load(_root);
    }

    public string Name => "grep";

    public int FilesScanned => _files.Count;

    public Task<ContextBundle> BuildAsync(Question question, CancellationToken ct = default)
    {
        var terms = Terms(question.Text);
        var budget = new Budget(_maxTokens);

        // Rank files by how many query terms they mention, then read around the hits.
        var scored = new List<(string Path, string[] Lines, List<int> Hits, int Score)>();
        foreach (var (path, lines) in _files)
        {
            var hits = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                foreach (var term in terms)
                {
                    if (lines[i].Contains(term, StringComparison.Ordinal))
                    {
                        hits.Add(i);
                        break;
                    }
                }
            }

            if (hits.Count > 0) scored.Add((path, lines, hits, hits.Count));
        }

        foreach (var file in scored.OrderByDescending(f => f.Score).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            var windows = Windows(file.Hits, file.Lines.Length);

            foreach (var (start, end) in windows)
            {
                var block = new StringBuilder();
                block.AppendLine($"// {Relative(file.Path)}:{start + 1}-{end}");

                // Code only: a real read of the matching region, not a summary of it.
                for (int i = start; i < end && i < file.Lines.Length; i++)
                    block.AppendLine(file.Lines[i]);

                if (!budget.TryAdd(block.ToString())) return Task.FromResult(Done(budget));
            }
        }

        return Task.FromResult(Done(budget));
    }

    private ContextBundle Done(Budget budget) =>
        new(budget.Render(), budget.TokensUsed, budget.Added, budget.Dropped);

    private string Relative(string path) => Path.GetRelativePath(_root, path);

    /// <summary>Merged ±12-line windows around hit lines, so adjacent hits are read once.</summary>
    private static List<(int Start, int End)> Windows(List<int> hits, int lineCount)
    {
        var windows = new List<(int, int)>();
        foreach (var hit in hits.OrderBy(h => h))
        {
            int start = Math.Max(0, hit - 12);
            int end = Math.Min(lineCount, hit + 13);

            if (windows.Count > 0 && start <= windows[^1].Item2)
                windows[^1] = (windows[^1].Item1, Math.Max(windows[^1].Item2, end));
            else
                windows.Add((start, end));
        }
        return windows;
    }

    /// <summary>Identifier-ish terms from the question, minus question scaffolding.</summary>
    public static List<string> Terms(string question) =>
        question.Split(new[] { ' ', '?', ',', '.', '\'', '"', '(', ')', ':' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('\'', '"'))
            .Where(t => t.Length >= 4 && !StopWords.Contains(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static List<(string, string[])> Load(string root)
    {
        var files = new List<(string, string[])>();
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = path.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/")
                || normalized.Contains("/.git/") || normalized.Contains("/.meminerva")) continue;

            try { files.Add((path, File.ReadAllLines(path))); }
            catch (IOException) { /* a file being written is not worth failing a benchmark over */ }
        }
        return files;
    }
}
