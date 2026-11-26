using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Microsoft.Extensions.AI;

namespace Meminerva.Benchmark;

public sealed class BenchmarkOptions
{
    public string IndexDirectory { get; set; } = ".meminerva";
    public string RepositoryRoot { get; set; } = ".";
    public string OutputPath { get; set; } = "benchmark-results.json";
    public int PerFamily { get; set; } = 12;
    public int ContextBudget { get; set; } = 4000;
    public int Limit { get; set; }
    public bool ContextOnly { get; set; }
}

/// <summary>One question asked under one strategy.</summary>
public sealed record QuestionResult(
    string QuestionId,
    string Family,
    string Strategy,
    int Gold,
    int ContextTokens,
    int InputTokens,
    int OutputTokens,
    bool TokensFromApi,
    double Recall,
    bool Perfect,
    int Invented,
    double Seconds,
    string? Error);

/// <summary>Aggregate for one strategy on one question family.</summary>
public sealed record StrategySummary(
    string Strategy,
    string Family,
    int Questions,
    int ContextTokens,
    int InputTokens,
    int OutputTokens,
    double Recall,
    int Perfect,
    int Invented,
    double Seconds)
{
    public double PerfectRate => Questions == 0 ? 0 : (double)Perfect / Questions;
}

/// <summary>Counts embedding calls, which only the semantic strategy pays for.</summary>
public sealed class CountingEmbeddingProvider : IEmbeddingProvider
{
    private readonly IEmbeddingProvider _inner;
    private int _calls;

    public CountingEmbeddingProvider(IEmbeddingProvider inner) => _inner = inner;

    public int Calls => Volatile.Read(ref _calls);
    public string Name => _inner.Name;
    public int Dimensions => _inner.Dimensions;

    public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);
        return _inner.EmbedAsync(text, ct);
    }

    public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        Interlocked.Add(ref _calls, 1);
        return _inner.EmbedBatchAsync(texts, ct);
    }
}

public static class BenchmarkRunner
{
    /// <summary>
    /// Identical instructions for both strategies. The closing <c>Symbols:</c> line is what makes
    /// grading objective - without a declared list, "which identifiers in the prose were the
    /// answer?" is a judgement call, and a token comparison with a soft grader measures nothing.
    /// </summary>
    private const string SystemPrompt =
        "You answer questions about a C# codebase.\n" +
        "Use ONLY the provided context. If the context does not contain the answer, say so plainly " +
        "instead of guessing from general knowledge, and never name a symbol the context does not " +
        "mention.\n" +
        "End your answer with a final line listing every symbol you relied on:\n" +
        "Symbols: <comma-separated symbol names>";

    public static async Task<(List<QuestionResult> Results, List<StrategySummary> Summary)> RunAsync(
        BenchmarkOptions options,
        CodeGraph graph,
        IReadOnlyList<Question> questions,
        IReadOnlyList<IContextStrategy> strategies,
        IChatClient? client,
        CancellationToken ct = default)
    {
        var knownNames = graph.Nodes.Values
            .Select(n => n.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.Ordinal);

        var results = new List<QuestionResult>();

        foreach (var strategy in strategies)
        {
            foreach (var question in questions)
            {
                ContextBundle bundle;
                try
                {
                    bundle = await strategy.BuildAsync(question, ct);
                }
                catch (Exception ex)
                {
                    results.Add(new QuestionResult(question.Id, question.Family.ToString(), strategy.Name,
                        question.Gold.Count, 0, 0, 0, false, 0, false, 0, 0, $"context: {ex.Message}"));
                    continue;
                }

                if (options.ContextOnly || client is null)
                {
                    // Charge the same prompt overhead the full run would, so the two modes report
                    // comparable input-token numbers instead of one looking artificially cheap.
                    int overhead = Tokens.Estimate(SystemPrompt) + Tokens.Estimate(question.Text) + 20;
                    results.Add(new QuestionResult(question.Id, question.Family.ToString(), strategy.Name,
                        question.Gold.Count, bundle.Tokens, bundle.Tokens + overhead, 0, false, 0, false, 0, 0, null));
                    continue;
                }

                var user = new StringBuilder();
                user.AppendLine("## Context");
                user.AppendLine(bundle.Text);
                user.AppendLine();
                user.AppendLine("## Question");
                user.AppendLine(question.Text);

                var messages = new List<ChatMessage>
                {
                    new(ChatRole.System, SystemPrompt),
                    new(ChatRole.User, user.ToString()),
                };

                var watch = Stopwatch.StartNew();
                try
                {
                    var response = await client.GetResponseAsync(messages, cancellationToken: ct);
                    watch.Stop();

                    var answer = response.Text ?? "";
                    var grade = Grader.Judge(answer, question.Gold, knownNames);

                    // The provider's own usage is authoritative when present; the shared estimator
                    // stands in otherwise, identically for both strategies.
                    int input = (int)(response.Usage?.InputTokenCount ?? Tokens.Estimate(user.ToString()) + 120);
                    int output = (int)(response.Usage?.OutputTokenCount ?? Tokens.Estimate(answer));
                    bool fromApi = response.Usage?.InputTokenCount is not null;

                    results.Add(new QuestionResult(question.Id, question.Family.ToString(), strategy.Name,
                        question.Gold.Count, bundle.Tokens, input, output, fromApi,
                        grade.Recall, grade.Perfect, grade.Invented.Count, watch.Elapsed.TotalSeconds, null));
                }
                catch (Exception ex)
                {
                    watch.Stop();
                    results.Add(new QuestionResult(question.Id, question.Family.ToString(), strategy.Name,
                        question.Gold.Count, bundle.Tokens, bundle.Tokens, 0, false, 0, false, 0,
                        watch.Elapsed.TotalSeconds, ex.Message));
                }
            }
        }

        var summary = Summarise(results);
        return (results, summary);
    }

    public static List<StrategySummary> Summarise(IReadOnlyList<QuestionResult> results) =>
        results
            .Where(r => r.Error is null)
            .GroupBy(r => (r.Strategy, r.Family))
            .Select(g => new StrategySummary(
                g.Key.Strategy,
                g.Key.Family,
                g.Count(),
                (int)g.Average(r => r.ContextTokens),
                (int)g.Average(r => r.InputTokens),
                (int)g.Average(r => r.OutputTokens),
                g.Average(r => r.Recall),
                g.Count(r => r.Perfect),
                g.Sum(r => r.Invented),
                g.Sum(r => r.Seconds)))
            .OrderBy(s => s.Family).ThenBy(s => s.Strategy)
            .ToList();

    public static string Render(List<StrategySummary> summary, IReadOnlyList<QuestionResult> results, bool contextOnly)
    {
        var text = new StringBuilder();
        text.AppendLine(contextOnly
            ? "Context-only run: no model was called, so this compares retrieval cost, not answer quality."
            : "Full run: identical instructions, one answer call per question per strategy.");
        text.AppendLine();
        text.AppendLine($"{"strategy",-11}{"family",-14}{"n",4}{"ctx tok",9}{"in tok",9}{"out tok",9}{"recall",8}{"perfect",9}{"invented",10}{"sec",7}");

        foreach (var s in summary)
        {
            text.AppendLine($"{s.Strategy,-11}{s.Family,-14}{s.Questions,4}{s.ContextTokens,9}" +
                            $"{s.InputTokens,9}{s.OutputTokens,9}{s.Recall,8:P0}{s.PerfectRate,9:P0}" +
                            $"{s.Invented,10}{s.Seconds,7:F1}");
        }

        var errors = results.Count(r => r.Error is not null);
        if (errors > 0) text.AppendLine($"\n{errors} question(s) failed - see the JSON for messages.");

        foreach (var group in summary.GroupBy(s => s.Strategy))
        {
            var ctx = (int)group.Average(s => s.ContextTokens);
            var input = (int)group.Average(s => s.InputTokens);
            var recall = group.Average(s => s.Recall);
            text.AppendLine();
            text.AppendLine($"{group.Key}: {Tokens.Describe(ctx)} context tokens/query, " +
                            $"{Tokens.Describe(input)} input tokens/query, recall {recall:P0}");
        }

        return text.ToString();
    }

    public static async Task WriteAsync(string path, BenchmarkOptions options,
        IReadOnlyList<QuestionResult> results, List<StrategySummary> summary, CancellationToken ct = default)
    {
        var payload = new
        {
            generatedAt = DateTimeOffset.UtcNow,
            options = new
            {
                options.IndexDirectory, options.RepositoryRoot, options.PerFamily,
                options.ContextBudget, options.ContextOnly, options.Limit,
            },
            summary,
            results,
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(path, json, ct);
    }
}
