using Meminerva.Core.Model;

namespace Meminerva.Benchmark;

public enum QuestionFamily
{
    /// <summary>Who depends on this symbol - what breaks if I change it.</summary>
    Impact,

    /// <summary>What this symbol depends on.</summary>
    Dependencies,

    /// <summary>What this symbol does, in words.</summary>
    Explain,

    /// <summary>Find the code behind a described capability - the case grep is weakest at.</summary>
    Locate,
}

/// <summary>
/// A benchmark question and the answer key it is graded against.
/// <para>
/// <see cref="Gold"/> is derived from the compiler-built graph, never from a model, so the answer
/// key cannot be wrong in the same way the thing being measured can. <see cref="SubjectId"/> is the
/// symbol the question is about, which lets the Meminerva strategy traverse from it - exactly what
/// an agent does after calling find_symbol.
/// </para>
/// </summary>
public sealed record Question(
    string Id,
    QuestionFamily Family,
    string Text,
    IReadOnlyList<string> Gold,
    string? SubjectId = null);

public static class QuestionBuilder
{
    private static readonly (string Text, string Symbol)[] Curated =
    {
        ("Where is the code that decides which summaries must be regenerated?", "SummaryPipeline.RunAsync"),
        ("What builds the graph structure out of a C# solution?", "RoslynCodeIndexer"),
        ("Which component merges keyword and vector rankings for recall?", "MemoryQueryEngine"),
        ("What tracks which files changed since the last index?", "FileManifest"),
        ("Which code turns a model-returned concept name into a graph node?", "DomainConceptExtractor"),
    };

    public static List<Question> Build(CodeGraph graph, int perFamily = 12, int seed = 17)
    {
        var members = graph.NodesOfKind(NodeKind.Member)
            .Where(n => !string.IsNullOrWhiteSpace(n.Name) && n.Name.Length > 2)
            .OrderBy(n => n.Id, StringComparer.Ordinal)
            .ToList();

        var incoming = EdgesByDirection(graph, incoming: true);
        var outgoing = EdgesByDirection(graph, incoming: false);

        // Eligible symbols first, sample second. Sampling before filtering was how the first
        // version of this produced two usable questions per family: the stride landed mostly on
        // symbols with no neighbours at all.
        var candidates = new Dictionary<QuestionFamily, List<Question>>();
        foreach (var node in members)
        {
            var callers = Names(graph, incoming.GetValueOrDefault(node.Id) ?? new List<string>());
            if (callers.Count > 0)
            {
                Add(candidates, QuestionFamily.Impact, new Question($"impact:{node.Id}",
                    QuestionFamily.Impact, $"Which symbols call or use {node.Name}?", callers, node.Id));
            }

            var uses = Names(graph, outgoing.GetValueOrDefault(node.Id) ?? new List<string>());
            if (uses.Count > 0)
            {
                Add(candidates, QuestionFamily.Dependencies, new Question($"deps:{node.Id}",
                    QuestionFamily.Dependencies, $"What does {node.Name} call or use?", uses, node.Id));

                Add(candidates, QuestionFamily.Explain, new Question($"explain:{node.Id}",
                    QuestionFamily.Explain, $"What does {node.Name} do?", uses, node.Id));
            }
        }

        var questions = new List<Question>();
        foreach (var (_, list) in candidates.OrderBy(kv => kv.Key.ToString(), StringComparer.Ordinal))
            questions.AddRange(Spread(list, perFamily));

        // Concepts give a capability-shaped question whose answer key is objective.
        var byConcept = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind is not (EdgeKind.ImplementsConcept or EdgeKind.InvokesConcept)) continue;
            if (!graph.Concepts.ContainsKey(edge.TargetId)) continue;
            if (!graph.Nodes.ContainsKey(edge.SourceId)) continue;
            if (!byConcept.TryGetValue(edge.TargetId, out var list)) byConcept[edge.TargetId] = list = new();
            list.Add(edge.SourceId);
        }

        foreach (var (conceptId, conceptMembers) in byConcept
                     .Where(kv => kv.Value.Count is >= 2 and <= 8)
                     .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                     .Take(perFamily))
        {
            var concept = graph.Concepts[conceptId];
            questions.Add(new Question($"concept:{conceptId}", QuestionFamily.Locate,
                $"Which symbols implement the domain concept '{concept.Name}'?",
                Names(graph, conceptMembers)));
        }

        foreach (var (text, symbol) in Curated)
        {
            var node = graph.Nodes.Values
                .Where(n => n.FullName.EndsWith(symbol, StringComparison.Ordinal))
                .OrderBy(n => n.FullName.Length)
                .FirstOrDefault();
            if (node is null) continue;   // this corpus does not have it; skip rather than guess
            questions.Add(new Question($"locate:{node.Id}", QuestionFamily.Locate, text,
                new[] { node.Name }, node.Id));
        }

        // Interleave the families. Appending them in groups meant a --limit exhausted the
        // structural families and silently dropped every locate question.
        var groups = questions.GroupBy(q => q.Family).Select(g => g.ToList()).ToList();
        var ordered = new List<Question>();
        for (int i = 0; ordered.Count < questions.Count; i++)
            foreach (var group in groups)
                if (i < group.Count) ordered.Add(group[i]);

        return ordered;
    }

    private static void Add(Dictionary<QuestionFamily, List<Question>> map, QuestionFamily family, Question question)
    {
        if (!map.TryGetValue(family, out var list)) map[family] = list = new List<Question>();
        list.Add(question);
    }

    /// <summary>
    /// Evenly spread picks over the sorted candidates, so the sample covers the codebase rather than
    /// clustering in whatever happens to sort first. Deterministic, so runs stay comparable.
    /// </summary>
    private static List<Question> Spread(List<Question> questions, int take)
    {
        if (take <= 0 || questions.Count <= take) return questions;

        int stride = questions.Count / take;
        var picked = new List<Question>();
        for (int i = 0; i < questions.Count && picked.Count < take; i += stride) picked.Add(questions[i]);
        return picked;
    }

    private static Dictionary<string, List<string>> EdgesByDirection(CodeGraph graph, bool incoming)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind is not (EdgeKind.Calls or EdgeKind.References)) continue;
            var key = incoming ? edge.TargetId : edge.SourceId;
            var value = incoming ? edge.SourceId : edge.TargetId;
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
            list.Add(value);
        }
        return map;
    }

    private static List<string> Names(CodeGraph graph, IReadOnlyList<string> ids) =>
        ids.Select(id => graph.Nodes.TryGetValue(id, out var n) ? n.Name : null)
           .Where(name => !string.IsNullOrWhiteSpace(name))
           .Select(name => name!)
           .Distinct(StringComparer.Ordinal)
           .OrderBy(name => name, StringComparer.Ordinal)
           .ToList();
}
