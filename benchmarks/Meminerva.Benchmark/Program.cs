using Meminerva.Benchmark;
using Meminerva.Core.Abstractions;
using Meminerva.Memory;
using Meminerva.Providers;
using Meminerva.Query;
using Meminerva.Storage;
using Microsoft.Extensions.AI;

var options = new BenchmarkOptions();
string? strategiesArg = null;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--index": options.IndexDirectory = args[++i]; break;
        case "--repo": options.RepositoryRoot = args[++i]; break;
        case "--out": options.OutputPath = args[++i]; break;
        case "--per-family": options.PerFamily = int.Parse(args[++i]); break;
        case "--context-budget": options.ContextBudget = int.Parse(args[++i]); break;
        case "--limit": options.Limit = int.Parse(args[++i]); break;
        case "--strategies": strategiesArg = args[++i]; break;
        case "--context-only": options.ContextOnly = true; break;
        case "help" or "-h" or "--help": PrintHelp(); return 0;
    }
}

var graphPath = Path.Combine(options.IndexDirectory, "graph.json");
if (!File.Exists(graphPath))
{
    Console.Error.WriteLine($"No index at {Path.GetFullPath(graphPath)}. Build one first:");
    Console.Error.WriteLine($"  dotnet run --project src/Meminerva.Cli -- index <path> --out {options.IndexDirectory}");
    return 3;
}

var graph = await new JsonGraphStore(graphPath).LoadAsync();
if (graph is null)
{
    Console.Error.WriteLine($"Could not read {graphPath}.");
    return 3;
}

// --- optional semantic retrieval: only when the stored vectors are usable here ---------------
var vectorPath = Path.Combine(options.IndexDirectory, "embeddings.json");
var meta = await EmbeddingMeta.LoadAsync(Path.Combine(options.IndexDirectory, "embeddings.meta.json"));
var vectors = new VectorMemoryStore();
IEmbeddingProvider? embeddings = null;
CountingEmbeddingProvider? countedEmbeddings = null;

if (meta is not null && File.Exists(vectorPath)
    && ProviderFactory.TryFromEnvironment(out _, out var remote) && remote is not null
    && remote.Name == meta.Provider)
{
    await vectors.LoadAsync(vectorPath);
    countedEmbeddings = new CountingEmbeddingProvider(remote);
    embeddings = countedEmbeddings;
}

var engine = new MemoryQueryEngine(graph, embeddings is null ? null : vectors, embeddings);

// --- credits: without credentials this degrades to context-only, loudly ----------------------
IChatClient? client = null;
if (!options.ContextOnly)
{
    if (ProviderFactory.TryFromEnvironment(out var chat, out _) && chat is not null)
    {
        client = chat;
    }
    else
    {
        Console.Error.WriteLine(
            "No credentials found (set MEMINERVA_API_KEY), so no answers can be generated.\n" +
            "Falling back to --context-only: retrieval cost is measured, answer quality is not.");
        options.ContextOnly = true;
    }
}

var available = new List<IContextStrategy>
{
    new MeminervaContextStrategy(graph, engine, options.ContextBudget),
    new GrepContextStrategy(options.RepositoryRoot, options.ContextBudget),
};

var wanted = strategiesArg?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
             ?? new[] { "meminerva", "grep" };
var strategies = available.Where(s => wanted.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
if (strategies.Count == 0)
{
    Console.Error.WriteLine($"No strategy matched '{strategiesArg}'. Available: meminerva, grep.");
    return 2;
}

var questions = QuestionBuilder.Build(graph, options.PerFamily);
if (options.Limit > 0) questions = questions.Take(options.Limit).ToList();

var llmSummaries = graph.Summaries.Values.Count(s => s.Model.StartsWith("llm", StringComparison.OrdinalIgnoreCase));
var summaryTokens = Tokens.Estimate(string.Concat(graph.Summaries.Values.Select(s => s.Text)));

Console.WriteLine("Meminerva benchmark: with and without the memory layer");
Console.WriteLine();
Console.WriteLine($"  index          {Path.GetFullPath(graphPath)}");
Console.WriteLine($"  graph          {graph.Nodes.Count} nodes, {graph.Edges.Count} edges");
Console.WriteLine($"  summaries      {graph.Summaries.Count} ({llmSummaries} model-written), ~{Tokens.Describe(summaryTokens)} tokens to build");
Console.WriteLine($"  semantic half  {(embeddings is null ? "OFF (no matching embedding provider configured)" : $"ON via {embeddings.Name}")}");
Console.WriteLine($"  repository     {Path.GetFullPath(options.RepositoryRoot)}");
Console.WriteLine($"  context budget {Tokens.Describe(options.ContextBudget)} tokens per strategy");
Console.WriteLine($"  mode           {(options.ContextOnly ? "context-only (no model calls)" : "full (answers + grading)")}");
Console.WriteLine($"  questions      {questions.Count} across {questions.Select(q => q.Family).Distinct().Count()} families");
foreach (var family in questions.GroupBy(q => q.Family).OrderBy(g => g.Key))
    Console.WriteLine($"                   {family.Key,-14} {family.Count()}");
Console.WriteLine();

var (results, summary) = await BenchmarkRunner.RunAsync(options, graph, questions, strategies, client);
Console.WriteLine(BenchmarkRunner.Render(summary, results, options.ContextOnly));

// A run where nothing worked must not look like a successful run with poor scores, and must not
// overwrite a good previous result file with evidence of its own failure.
var failed = results.Count(r => r.Error is not null);
if (results.Count > 0 && failed == results.Count)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine($"Every question failed ({failed}/{results.Count}). Nothing was written; " +
                            "check the endpoint and credentials with: meminerva provider");
    Console.Error.WriteLine($"  first error: {results.First(r => r.Error is not null).Error}");
    return 1;
}
if (failed * 10 > results.Count)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine($"warning: {failed} of {results.Count} questions failed - treat the table as partial.");
}

if (countedEmbeddings is not null)
    Console.WriteLine($"\nembedding calls made by the semantic path: {countedEmbeddings.Calls}");

await BenchmarkRunner.WriteAsync(options.OutputPath, options, results, summary);
Console.WriteLine($"\nWrote {Path.GetFullPath(options.OutputPath)}");

return 0;

static void PrintHelp()
{
    Console.WriteLine("""
        meminerva benchmark - compare answers with and without the memory layer

          dotnet run --project benchmarks/Meminerva.Benchmark -- [options]

          --index <dir>        index directory to read (default: .meminerva)
          --repo <dir>         source tree the grep baseline reads (default: .)
          --out <file>         results JSON (default: benchmark-results.json)
          --per-family N       questions sampled per family (default: 12)
          --context-budget N   token budget per strategy, both sides (default: 4000)
          --limit N            cap the total number of questions
          --strategies a,b     meminerva, grep (default: both)
          --context-only       skip the model entirely: measure retrieval cost only, free

        Both strategies get the same model, the same instructions, the same context budget and one
        answer call each. Correctness is graded against ground truth derived from the compiled graph,
        so a cheaper answer that is also a worse answer cannot look like a win.
        """);
}
