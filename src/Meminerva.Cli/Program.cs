using Meminerva.Core.Abstractions;
using Meminerva.Core.Configuration;
using Meminerva.Core.Model;
using Meminerva.Core.Utilities;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Providers;
using Meminerva.Query;
using Meminerva.Storage;

// ---- argument parsing -------------------------------------------------------
if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
{
    PrintHelp();
    return 0;
}

var command = args[0];
// --print-config is the one flag that stands alone: every other flag needs a verb to act on.
var printConfigFirst = command == "--print-config";
if (printConfigFirst) command = string.Empty;

// ---- configuration -----------------------------------------------------------
// A config file exists so a run need not be spelled out on the command line every time. Precedence is explicit
// flag > config file > built-in default, which is why the file is read *before* the argument loop: the loop then
// simply overwrites whatever it is given, and no flag needs to know whether it was set.
string? configPath = null;
string? outFromArgs = null;
for (var i = 1; i < args.Length - 1; i++)
{
    if (args[i] == "--config") configPath = args[i + 1];
    else if (args[i] == "--out") outFromArgs = args[i + 1];
}

RunConfiguration config;
try
{
    var located = RunConfiguration.Locate(configPath, outFromArgs ?? ".meminerva");
    config = located is null ? new RunConfiguration() : RunConfiguration.Load(located);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var artifactDir = config.Out ?? outFromArgs ?? ".meminerva";
var force = config.Force ?? false;
string? only = config.Only;
int shardIndex = 0, shardCount = 1;
var writeSqlite = config.Sqlite ?? false;
var incremental = config.Incremental ?? false;
var useLlm = config.Llm ?? false;
var symbolLimit = config.Limit ?? 0;
var concurrency = config.Concurrency ?? 0;
var promptVersionFilter = config.PromptVersion ?? "";
var inputPrice = config.InputPrice ?? 0.15;
var outputPrice = config.OutputPrice ?? 0.60;
var embeddingPrice = config.EmbeddingPrice ?? 0.02;
var outputTokensPerCall = config.OutputTokensPerCall ?? 340;
var positionals = new List<string>();
var edgeFilter = new List<EdgeKind>();
var maxHops = config.MaxHops ?? 0;
var printConfig = printConfigFirst;
// The command line replaces a config file's list rather than extending it: `--edge calls` on a file that says
// ["references"] must mean calls, not both.
var edgeFilterFromArgs = false;

if (!string.IsNullOrWhiteSpace(config.Shard))
{
    try
    {
        (shardIndex, shardCount) = RunConfiguration.ParseShard(config.Shard);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"{config.LoadedFrom}: {ex.Message}");
        return 1;
    }
}

foreach (var kind in config.Edges ?? new List<string>())
{
    if (!TryParseEdge(kind, edgeFilter, out var edgeError))
    {
        Console.Error.WriteLine($"{config.LoadedFrom}: {edgeError}");
        return 1;
    }
}

for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out": artifactDir = args[++i]; break;
        case "--config": ++i; break;                 // already read, before the loop
        case "--print-config": printConfig = true; break;
        case "--force": force = true; break;
        case "--only": only = args[++i]; break;
        case "--sqlite": writeSqlite = true; break;
        case "--shard":
        {
            var spec = args[++i];
            var parts = spec.Split('/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var k) || !int.TryParse(parts[1], out var n)
                || n < 1 || k < 1 || k > n)
            {
                Console.Error.WriteLine($"--shard expects K/N with 1 <= K <= N (got \"{spec}\").");
                return 1;
            }
            shardIndex = k - 1;
            shardCount = n;
            break;
        }
        case "--incremental": incremental = true; break;
        case "--llm": useLlm = true; break;
        case "--limit": symbolLimit = int.Parse(args[++i]); break;
        case "--concurrency": concurrency = int.Parse(args[++i]); break;
        case "--prompt-version": promptVersionFilter = args[++i]; break;
        case "--in-price": inputPrice = double.Parse(args[++i]); break;
        case "--out-price": outputPrice = double.Parse(args[++i]); break;
        case "--embed-price": embeddingPrice = double.Parse(args[++i]); break;
        case "--output-tokens": outputTokensPerCall = int.Parse(args[++i]); break;
        case "--max-hops": maxHops = int.Parse(args[++i]); break;
        case "--edge":
        {
            // Fail loudly: a typo'd edge kind that silently fell back to the default would answer a
            // different question than the one asked, and the answer would look perfectly reasonable.
            var kindArgument = args[++i];
            if (!edgeFilterFromArgs)
            {
                edgeFilter.Clear();
                edgeFilterFromArgs = true;
            }

            if (!TryParseEdge(kindArgument, edgeFilter, out var edgeError))
            {
                Console.Error.WriteLine(edgeError);
                return 1;
            }
            break;
        }
        default:
            if (!args[i].StartsWith("--")) positionals.Add(args[i]);
            break;
    }
}

var graphPath = Path.Combine(artifactDir, "graph.json");
var vectorPath = Path.Combine(artifactDir, "embeddings.json");
var store = new JsonGraphStore(graphPath);
var embeddingProvider = new HashingEmbeddingProvider();

if (printConfig)
{
    // Print what the run will actually use, not what the file said: the point of this is to catch the case where
    // a setting did not take effect, which is invisible in a file that merely looks right.
    Console.WriteLine($"config: {config.LoadedFrom ?? "(none; defaults and flags only)"}");
    Console.WriteLine($"  out              = {artifactDir}");
    var onlyLabel = string.IsNullOrWhiteSpace(only) ? "(all)" : only;
    var shardLabel = shardCount <= 1 ? "(none)" : $"{shardIndex + 1}/{shardCount}";
    var edgesLabel = edgeFilter.Count == 0 ? "(default: calls)" : string.Join(", ", edgeFilter);
    Console.WriteLine($"  only             = {onlyLabel}");
    Console.WriteLine($"  shard            = {shardLabel}");
    Console.WriteLine($"  incremental      = {incremental}");
    Console.WriteLine($"  force            = {force}");
    Console.WriteLine($"  llm              = {useLlm}");
    Console.WriteLine($"  sqlite           = {writeSqlite}");
    Console.WriteLine($"  limit            = {symbolLimit}");
    Console.WriteLine($"  concurrency      = {concurrency}");
    Console.WriteLine($"  maxHops          = {maxHops}");
    Console.WriteLine($"  edges            = {edgesLabel}");
    Console.WriteLine($"  promptVersion    = {(promptVersionFilter.Length == 0 ? "(any)" : promptVersionFilter)}");
    Console.WriteLine($"  prices           = in {inputPrice}/M, out {outputPrice}/M, embed {embeddingPrice}/M");
    Console.WriteLine($"  outputTokensCall = {outputTokensPerCall}");

    // Provider settings come from the environment first, then the file - shown with where each one came from,
    // because "I put it in the file and nothing changed" is the failure this line exists to answer.
    static string Origin(string envName, string? fileValue) =>
        Environment.GetEnvironmentVariable(envName) is not null ? "env"
        : fileValue is not null ? "file"
        : "default";

    var resolvedProvider = ProviderFactory.FromEnvironment(config.Provider);
    if (resolvedProvider is null)
    {
        Console.WriteLine("  provider         = (offline: no MEMINERVA_API_KEY and allowNoKey not set)");
    }
    else
    {
        Console.WriteLine($"  provider.baseUrl = {resolvedProvider.BaseUrl}  [{Origin("MEMINERVA_BASE_URL", config.Provider?.BaseUrl)}]");
        Console.WriteLine($"  provider.chat    = {resolvedProvider.ChatModel}  [{Origin("MEMINERVA_CHAT_MODEL", config.Provider?.ChatModel)}]");
        Console.WriteLine($"  provider.embed   = {resolvedProvider.EmbeddingModel} ({resolvedProvider.EmbeddingDimensions})  [{Origin("MEMINERVA_EMBED_MODEL", config.Provider?.EmbeddingModel)}]");
        Console.WriteLine($"  provider.embedUrl= {resolvedProvider.EmbeddingBaseUrl ?? resolvedProvider.BaseUrl}  [{Origin("MEMINERVA_EMBED_BASE_URL", config.Provider?.EmbeddingBaseUrl)}]");
        Console.WriteLine($"  provider.apiKey  = {(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEMINERVA_API_KEY")) ? "absent" : "set (never printed)")}");
    }

    return 0;
}

try
{
    switch (command)
    {
        case "index":
        {
            var target = positionals.FirstOrDefault() ?? Directory.GetCurrentDirectory();
            var manifestPath = Path.Combine(artifactDir, "files.json");

            if (incremental && only is not null)
            {
                Console.Error.WriteLine(
                    "--only cannot be combined with --incremental: the incremental path chooses which projects to " +
                    "touch from the file manifest, not from a filter. Index the slice into its own --out directory.");
                return 1;
            }

            if (incremental)
            {
                Console.WriteLine($"Incremental index of {target} ...");
                var previous = await store.LoadAsync();
                var previousManifest = await FileManifest.LoadAsync(manifestPath);
                var result = await new IncrementalIndexer().IndexAsync(target, previous, previousManifest);
                await store.SaveAsync(result.Graph);
                await result.Manifest.SaveAsync(manifestPath);
                Console.WriteLine($"Incremental: strategy={result.Strategy} changedFiles={result.ChangedFiles} reusedAll={result.ReusedAll} summariesReused={result.SummariesReused} summariesDropped={result.SummariesDropped}");
                PrintStats(result.Graph);
                Console.WriteLine($"Saved graph to {graphPath}");
                break;
            }

            if (only is not null)
                Console.WriteLine($"  project filter: --only \"{only}\"");

            Console.WriteLine($"Indexing {target} ...");
            var graph = await new RoslynCodeIndexer().IndexAsync(
                target, only is null ? null : new IndexingOptions { Projects = only });
            await store.SaveAsync(graph);

            if (writeSqlite)
            {
                // A queryable side-car: graph.json stays the artifact of record (diffable, greppable, what the
                // merge tooling reads); SQLite is written only so one-shot questions need not load the graph.
                var startedAt = System.Diagnostics.Stopwatch.StartNew();
                var sideCarPath = SqliteGraphQuery.PathFor(artifactDir);
                await new SqliteGraphStore(sideCarPath).SaveAsync(graph);
                Console.WriteLine($"SQLite query index: {sideCarPath} ({new FileInfo(sideCarPath).Length / 1e6:F1} MB, {startedAt.ElapsedMilliseconds} ms)");
            }
            await FileManifest.Scan(Path.GetDirectoryName(Path.GetFullPath(target)) ?? ".").SaveAsync(manifestPath);
            PrintStats(graph);
            Console.WriteLine($"Saved graph to {graphPath}");
            break;
        }

        case "summarize":
        {
            var graph = await RequireGraph(store, graphPath);

            ISummarizer summarizer = new DeterministicSummarizer();
            IEmbeddingProvider embedder = embeddingProvider;

            if (useLlm)
            {
                if (ProviderFactory.TryFromEnvironment(out var chatClient, out var remoteEmbeddings, config.Provider) && chatClient is not null)
                {
                    // Record the model that actually wrote the text, not the literal "remote". Two
                    // consequences: the artifact says which model produced it (otherwise a corpus
                    // built with a local model is indistinguishable from one built with a paid API),
                    // and switching models counts as switching producer, so the summaries are
                    // regenerated instead of silently reused.
                    var chatModel = ProviderFactory.FromEnvironment(config.Provider)?.ChatModel ?? "remote";
                    summarizer = new LlmSummarizer(chatClient, chatModel);
                    if (remoteEmbeddings is not null) embedder = remoteEmbeddings;
                    Console.WriteLine("Using LLM summarizer (OpenAI-compatible endpoint).");
                }
                else
                {
                    Console.Error.WriteLine("--llm requested but no credentials found (set MEMINERVA_API_KEY; see README). Falling back to deterministic.");
                }
            }

            // Say up front what this will cost in calls, so nobody waits blind.
            var partition = new WorkPartition { Only = only, ShardIndex = shardIndex, ShardCount = shardCount };
            var layerCount = new SummaryPipelineOptions().Layers.Count;
            var candidates = graph.NodesOfKind(NodeKind.Member).Concat(graph.NodesOfKind(NodeKind.Type)).ToList();
            // Count what THIS run will do, not what the graph contains: a worker told "shard 2 of 4" must be
            // able to read its own cost off the line before it starts paying for it.
            var symbolCount = partition.Select(candidates).Count;
            if (!partition.TakesEverything)
                Console.WriteLine($"Partition: shard {shardIndex + 1}/{shardCount}" +
                                  (only is null ? "" : $" of --only \"{only}\"") +
                                  $" -> {symbolCount} of {candidates.Count} symbols");
            if (symbolLimit > 0) symbolCount = Math.Min(symbolCount, symbolLimit);
            var effectiveConcurrency = concurrency > 0 ? concurrency : new SummaryPipelineOptions().MaxConcurrency;
            Console.WriteLine($"Summarizing {symbolCount} symbols x {layerCount} layers = ~{symbolCount * layerCount} chat calls" +
                              $", up to {effectiveConcurrency} in flight" +
                              (symbolLimit > 0 ? $" (capped by --limit {symbolLimit})" : "") + ".");

            var pipeline = new SummaryPipeline(graph, summarizer,
                flush: batch => store.AppendSummariesAsync(batch),
                progress: p =>
                {
                    var rate = p.Elapsed.TotalSeconds > 0 ? p.Completed / p.Elapsed.TotalSeconds : 0;
                    var remaining = rate > 0 ? TimeSpan.FromSeconds((p.Total - p.Completed) / rate) : TimeSpan.Zero;
                    Console.WriteLine($"  [{p.Completed}/{p.Total} summaries] {Duration(p.Elapsed)} elapsed," +
                                      $" ~{Duration(remaining)} left  (generated={p.Generated} failed={p.Failed})");
                });

            var pipelineOptions = new SummaryPipelineOptions
            {
                Force = force, MaxSymbols = symbolLimit, Partition = partition,
            };
            if (concurrency > 0) pipelineOptions.MaxConcurrency = concurrency;

            var report = await pipeline.RunAsync(pipelineOptions);
            DomainConceptExtractor.Extract(graph);

            // Persist the summaries BEFORE the embedding step: chat calls are the expensive part
            // and must survive an embedding failure.
            await store.SaveAsync(graph);
            Console.WriteLine($"Summaries: {report}");
            if (report.ReplacedFromDifferentProducer > 0)
            {
                Console.Error.WriteLine(
                    $"  note: {report.ReplacedFromDifferentProducer} summaries were replaced from another summariser " +
                    "(allowed because --force was passed).");
            }
            Console.WriteLine($"Domain concepts: {graph.Concepts.Count}");
            foreach (var err in report.Errors.Take(5)) Console.WriteLine($"  ! {err}");

            var vectors = new VectorMemoryStore();
            try
            {
                // Reuse the vectors already persisted for this provider: each is skipped by text
                // hash, so a re-run only pays for what actually changed. Vectors from a different
                // provider are never mixed in - cosine would compare them up to the shorter length
                // and be silently wrong instead of failing.
                var metaPath = Path.Combine(artifactDir, "embeddings.meta.json");
                var priorMeta = await EmbeddingMeta.LoadAsync(metaPath);
                // The provider *name* identifies the model and therefore the vector space. Its
                // declared Dimensions is not usable here: a provider may only learn its real width
                // from the first response, so comparing it to the stored width refuses to reuse
                // vectors that are in fact perfectly compatible.
                if (priorMeta is not null && priorMeta.Provider == embedder.Name)
                {
                    await vectors.LoadAsync(vectorPath);
                }
                else if (priorMeta is not null)
                {
                    Console.WriteLine($"  embeddings were built by '{priorMeta.Provider}' ({priorMeta.Dimensions}d); " +
                                      $"rebuilding for '{embedder.Name}' ({embedder.Dimensions}d).");
                }

                var embeddingReport = await EmbeddingIndexer.BuildAsync(graph, embedder, vectors);
                await vectors.SaveAsync(vectorPath);
                await EmbeddingMeta.SaveAsync(metaPath, new EmbeddingMeta(embedder.Name, embedder.Dimensions));
                Console.WriteLine($"Embeddings: {embeddingReport} via {embedder.Name}.");
                foreach (var err in embeddingReport.Errors.Take(3)) Console.Error.WriteLine($"  ! {err}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    $"Embedding failed: {ex.Message}\n" +
                    "  Summaries are saved. Semantic search will use lexical matching until embeddings succeed.");
            }
            break;
        }

        case "query":
        {
            var question = string.Join(' ', positionals);
            if (string.IsNullOrWhiteSpace(question)) { Console.Error.WriteLine("usage: meminerva query \"<question>\""); return 2; }
            var graph = await RequireGraph(store, graphPath);
            var vectors = new VectorMemoryStore();
            await vectors.LoadAsync(vectorPath);
            var engine = new MemoryQueryEngine(graph, vectors, embeddingProvider);
            var result = await engine.QueryAsync(question);

            Console.WriteLine($"Question: {question}");
            Console.WriteLine();
            Console.WriteLine("Top summaries:");
            foreach (var s in result.Summaries.Take(8))
                Console.WriteLine($"  ({s.Score:F2}) [{s.Summary.Layer}] {Truncate(s.Summary.Text, 160)}");
            Console.WriteLine();
            Console.WriteLine("Seeds:");
            foreach (var seed in result.Seeds)
                Console.WriteLine($"  ({seed.Score:F2}) {seed.Node.Kind} {seed.Node.FullName}");
            Console.WriteLine();
            Console.WriteLine($"Neighborhood: {result.Neighborhood.Count} node(s), {result.Edges.Count} edge(s)");
            break;
        }

        case "find":
        {
            var name = positionals.FirstOrDefault() ?? "";
            if (SqliteGraphQuery.TryOpen(artifactDir) is { } findIndex)
            {
                // Same ranking, same order, without loading the corpus.
                foreach (var hit in findIndex.FindSymbol(name))
                    Console.WriteLine($"  ({hit.Score:F2}) {hit.Node.Kind} {hit.Node.FullName}  {hit.Node.Id}");
                break;
            }

            var graph = await RequireGraph(store, graphPath);
            var engine = new MemoryQueryEngine(graph);
            foreach (var hit in engine.FindSymbol(name))
                Console.WriteLine($"  ({hit.Score:F2}) {hit.Node.Kind} {hit.Node.FullName}  {hit.Node.Id}");
            break;
        }

        case "callers" or "callees":
        {
            // With a SQLite side-car this is answered by indexed SQL; the load is ~95% of the cost of a one-shot
            // query, so a question that is one join should not pay for the corpus it never reads.
            if (SqliteGraphQuery.TryOpen(artifactDir) is { } sideCar
                && TryAnswerFromIndex(sideCar, command, positionals.FirstOrDefault() ?? "", out var fastExit))
            {
                return fastExit;
            }

            var graph = await RequireGraph(store, graphPath);
            var engine = new MemoryQueryEngine(graph);
            var resolution = engine.ResolveSymbol(positionals.FirstOrDefault() ?? "");
            if (!resolution.IsResolved)
            {
                Console.Error.WriteLine(ExplainResolution(resolution));
                return 1;
            }

            var id = resolution.Node!.Id;
            var nodes = command == "callers" ? engine.GetCallers(id) : engine.GetCallees(id);
            Console.WriteLine($"{command} of {resolution.Node.FullName}: {nodes.Count}");
            foreach (var n in nodes.Take(40)) Console.WriteLine($"  {n.Kind} {n.FullName}");
            break;
        }

        case "neighborhood":
        {
            var reference = positionals.FirstOrDefault() ?? "";
            if (SqliteGraphQuery.TryOpen(artifactDir) is { } neighbourhoodIndex
                && neighbourhoodIndex.FindUnique(reference) is { } nearby)
            {
                PrintNeighborhood(neighbourhoodIndex.Neighborhood(nearby.Id));
                break;
            }

            // Unresolved, or ambiguous: the resolver ranks and reports, and that needs the graph.

            var graph = await RequireGraph(store, graphPath);
            var resolution = new MemoryQueryEngine(graph).ResolveSymbol(reference);
            if (!resolution.IsResolved)
            {
                Console.Error.WriteLine(ExplainResolution(resolution));
                return 1;
            }

            PrintNeighborhood(new NeighborhoodBuilder(graph).Build(resolution.Node!.Id));
            break;
        }

        case "between":
        {
            // Arguments are references, not ids: a name, a name qualified by its declaring type, or an exact
            // id. Making callers spell out `M:Ns.Type.Method(System.Args)` hands them C# identifier syntax to
            // get wrong, and there is no reason for it - the resolver below is the same one `find` uses.
            var fromRef = positionals.ElementAtOrDefault(0) ?? "";
            var toRef = positionals.ElementAtOrDefault(1) ?? "";

            if (SqliteGraphQuery.TryOpen(artifactDir) is { } pathIndex
                && pathIndex.FindUnique(fromRef) is { } pathFrom
                && pathIndex.FindUnique(toRef) is { } pathTo)
            {
                PrintSubgraph(
                    pathIndex.Between(pathFrom.Id, pathTo.Id, edgeFilter.Count > 0 ? edgeFilter : null, maxHops),
                    pathFrom.Id, pathTo.Id);
                break;
            }

            // Either reference unresolved or ambiguous: ranking decides, and ranking needs the graph.

            var graph = await RequireGraph(store, graphPath);
            var engine = new MemoryQueryEngine(graph);
            var fromResolution = engine.ResolveSymbol(fromRef);
            var toResolution = engine.ResolveSymbol(toRef);

            if (!fromResolution.IsResolved || !toResolution.IsResolved)
            {
                foreach (var (resolution, which) in new[] { (fromResolution, "from"), (toResolution, "to") })
                {
                    if (resolution.IsResolved) continue;
                    Console.Error.WriteLine(ExplainResolution(resolution, which));
                }
                return 1;
            }

            var from = fromResolution.Node!.Id;
            var to = toResolution.Node!.Id;
            var walked = edgeFilter.Count > 0 ? edgeFilter : null;
            PrintSubgraph(engine.GetSubgraphBetween(from, to, walked, maxHops), from, to);
            break;
        }

        case "concepts":
        {
            var graph = await RequireGraph(store, graphPath);
            DomainConceptExtractor.Extract(graph);
            foreach (var concept in graph.Concepts.Values.OrderBy(c => c.Name))
                Console.WriteLine($"  {concept.Name}: {concept.Definition}");
            break;
        }

        case "sqlite":
        {
            // Build the queryable side-car from an existing graph, so an index that took minutes to produce does
            // not have to be rebuilt to become fast to query.
            var graph = await RequireGraph(store, graphPath);
            var sideCarPath = SqliteGraphQuery.PathFor(artifactDir);
            var startedAt = System.Diagnostics.Stopwatch.StartNew();
            await new SqliteGraphStore(sideCarPath).SaveAsync(graph);
            Console.WriteLine($"Wrote {sideCarPath} ({new FileInfo(sideCarPath).Length / 1e6:F1} MB) in {startedAt.ElapsedMilliseconds} ms");
            Console.WriteLine("callers/callees now answer from this index instead of loading the graph.");
            break;
        }

        case "merge":
        {
            var target = await RequireGraph(store, graphPath);
            if (positionals.Count == 0)
            {
                Console.Error.WriteLine(
                    "merge needs the shard directories, e.g.: meminerva merge --out base-graph-direction w1 w2 w3 w4");
                return 1;
            }

            var shards = new List<CodeGraph>();
            var shardVectors = new List<VectorMemoryStore>();
            foreach (var dir in positionals)
            {
                var path = Path.Combine(dir, "graph.json");
                if (!File.Exists(path))
                {
                    Console.Error.WriteLine($"No graph at {path} - each shard directory is the --out of a summarize run.");
                    return 1;
                }

                shards.Add(await new JsonGraphStore(path).LoadAsync());
                var vectors = new VectorMemoryStore();
                await vectors.LoadAsync(Path.Combine(dir, "embeddings.json"));
                shardVectors.Add(vectors);
            }

            var report = GraphMerge.MergeShards(target, shards);

            // Persist the summaries BEFORE touching vectors, for the same reason a summarize run does: the text
            // is what cannot be recomputed for free.
            await store.SaveAsync(target);

            var vectorsMerged = new VectorMemoryStore();
            await vectorsMerged.LoadAsync(vectorPath);
            var owners = target.Summaries.Values.Select(s => s.OwnerId).ToHashSet();
            var absorbed = shardVectors.Sum(v => vectorsMerged.Absorb(v, (owner, _) => owners.Contains(owner)));
            if (absorbed > 0) await vectorsMerged.SaveAsync(vectorPath);

            Console.WriteLine($"Merged {shards.Count} shard(s) into {artifactDir}: {report}");
            Console.WriteLine($"Summaries: {target.Summaries.Count} | vectors: {vectorsMerged.Count} (+{absorbed} from shards)");
            Console.WriteLine("Next: run `meminerva summarize` once more to rebuild the rollups, which are partial by shard.");
            break;
        }

        case "stats":
        {
            var graph = await RequireGraph(store, graphPath);
            PrintStats(graph);
            break;
        }

        case "reparse-citations":
        {
            var graph = await RequireGraph(store, graphPath);
            var recovery = CitationRecovery.Recover(graph);
            await store.SaveAsync(graph);
            Console.WriteLine($"Citations recovered from stored text: {recovery.Reparsed} summaries " +
                              $"re-parsed, {recovery.Canonicalised} ids corrected to a real symbol.");
            Console.WriteLine("No model calls were made.");
            break;
        }

        case "estimate":
        {
            var graph = await RequireGraph(store, graphPath);

            // Measured, not guessed: every prompt this run would send is built here so the input
            // token figure reflects the actual neighbourhoods and excerpts, which no formula on
            // symbol count can predict.
            var pipelineOptions = new SummaryPipelineOptions();
            var neighborhood = new NeighborhoodBuilder(graph);
            var targets = graph.NodesOfKind(NodeKind.Member).Concat(graph.NodesOfKind(NodeKind.Type)).ToList();

            long promptChars = 0;
            long calls = 0;
            foreach (var node in targets)
            {
                var context = neighborhood.Build(node.Id);
                foreach (var layer in pipelineOptions.Layers)
                {
                    promptChars += PromptBuilder.System.Length +
                                   PromptBuilder.Build(new SummaryRequest
                                   {
                                       Target = node, Layer = layer, Context = context,
                                   }).Length;
                    calls++;
                }
            }

            int completionTokens = outputTokensPerCall;
            long inputTokens = promptChars / 4;
            long outputTokens = calls * completionTokens;

            // What gets embedded is the generated text (plus one rollup per type).
            long embeddingInputs = calls + graph.NodesOfKind(NodeKind.Type).Count();
            long embeddingTokens = embeddingInputs * completionTokens;

            double chatCost = inputTokens / 1_000_000.0 * inputPrice + outputTokens / 1_000_000.0 * outputPrice;
            double embedCost = embeddingTokens / 1_000_000.0 * embeddingPrice;

            Console.WriteLine($"Cost estimate: {Path.GetFullPath(graphPath)}");
            Console.WriteLine();
            Console.WriteLine($"  symbols            {targets.Count} ({graph.NodesOfKind(NodeKind.Member).Count()} members, {graph.NodesOfKind(NodeKind.Type).Count()} types)");
            Console.WriteLine($"  layers             {pipelineOptions.Layers.Count} per symbol");
            Console.WriteLine($"  chat calls         {calls:N0}");
            Console.WriteLine($"  prompt tokens      {inputTokens:N0}  (measured: {promptChars:N0} chars across every real prompt)");
            Console.WriteLine($"  completion tokens  {outputTokens:N0}  (assumed {completionTokens}/call - calibrate with --output-tokens)");
            Console.WriteLine($"  embedding inputs   {embeddingInputs:N0}  (~{embeddingTokens:N0} tokens, batched {Math.Ceiling(embeddingInputs / 64.0):N0} requests)");
            Console.WriteLine();
            Console.WriteLine($"  chat               ${chatCost:F4}   (@ ${inputPrice:F2}/M in, ${outputPrice:F2}/M out)");
            Console.WriteLine($"  embeddings         ${embedCost:F4}   (@ ${embeddingPrice:F2}/M)");
            Console.WriteLine($"  TOTAL              ${chatCost + embedCost:F4}");
            Console.WriteLine();
            // Measured per-call latency (4.4s) divided by the concurrency actually in flight. Using
            // an already-concurrent rate here would double-count and understate the wait eightfold.
            const double perCallSeconds = 4.4;
            var inFlight = new SummaryPipelineOptions().MaxConcurrency;
            Console.WriteLine($"  at --concurrency {inFlight}: roughly {calls * perCallSeconds / inFlight / 60.0:F0} min wall clock" +
                              $" (at {perCallSeconds}s/call; measure yours with a trial run)");
            Console.WriteLine($"  a {Math.Max(1, calls / 20)}-symbol trial (5% of the run) costs about ${(chatCost + embedCost) * 0.05:F4}");
            break;
        }

        case "citations":
        {
            var graph = await RequireGraph(store, graphPath);
            var grounding = GroundingReport.Build(
                graph, promptVersionFilter.Length > 0 ? promptVersionFilter : null);

            Console.WriteLine($"Grounding coverage: {Path.GetFullPath(graphPath)}"
                              + (promptVersionFilter.Length > 0 ? $"  [prompt version {promptVersionFilter}]" : ""));
            Console.WriteLine();
            Console.WriteLine(string.Format("  {0,-14}{1,10}{2,8}{3,10}{4,13}",
                "layer", "summaries", "cited", "coverage", "recoverable"));
            foreach (var row in grounding.Rows)
            {
                Console.WriteLine(string.Format("  {0,-14}{1,10}{2,8}{3,9:P0}{4,13}",
                    row.Layer, row.Summaries, row.Cited, row.Coverage, row.UncitedWithEvidence));
            }
            Console.WriteLine(string.Format("  {0,-14}{1,10}{2,8}{3,9:P0}{4,13}",
                "TOTAL", grounding.Summaries, grounding.Cited, grounding.Coverage, grounding.Fixable));
            Console.WriteLine();
            Console.WriteLine($"  Model-written summaries only; the deterministic summarizer and rollups are not scored.");
            Console.WriteLine($"  recoverable = uncited even though the prompt contained a citable id " +
                              $"({grounding.Fixable} of {grounding.Summaries - grounding.Cited} uncited).");
            Console.WriteLine($"  The other {grounding.Unfixable} had no neighborhood ids to cite at all.");
            break;
        }

        case "provider":
        {
            var settings = ProviderFactory.FromEnvironment(config.Provider);
            if (settings is null)
            {
                Console.WriteLine("No credentials found, so --llm would silently fall back to deterministic summaries.");
                Console.WriteLine("Set MEMINERVA_API_KEY (plus MEMINERVA_BASE_URL / MEMINERVA_CHAT_MODEL for non-OpenAI endpoints).");
                Console.WriteLine($"OpenRouter: MEMINERVA_BASE_URL={ProviderFactory.OpenRouterBaseUrl} with provider/model slugs.");
                return 4;
            }

            Console.WriteLine("Provider resolved for --llm:");
            Console.WriteLine($"  chat model:  {settings.ChatModel}");
            Console.WriteLine($"  embeddings:  {settings.EmbeddingModel} ({settings.EmbeddingDimensions} dims)");
            Console.WriteLine($"  endpoint:    {settings.BaseUrl}");
            Console.WriteLine(settings.ApiKey is null
                ? "  api key:     none (keyless endpoint via MEMINERVA_ALLOW_NO_KEY=1)"
                : $"  api key:     present ({settings.ApiKey.Length} chars, not shown)");
            if (settings.EmbeddingBaseUrl is not null) Console.WriteLine($"  embed URL:   {settings.EmbeddingBaseUrl}");
            if (settings.HttpReferer is not null) Console.WriteLine($"  referer:     {settings.HttpReferer}");
            break;
        }

        default:
            Console.Error.WriteLine($"unknown command: {command}");
            PrintHelp();
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

return 0;

// ---- helpers ----------------------------------------------------------------
static async Task<CodeGraph> RequireGraph(JsonGraphStore store, string graphPath)
{
    var graph = await store.LoadAsync();
    if (graph is null)
    {
        Console.Error.WriteLine($"No graph found at {graphPath}. Run: meminerva index <path>");
        Environment.Exit(3);
    }
    return graph!;
}

static void PrintStats(CodeGraph graph)
{
    static int Count(CodeGraph g, NodeKind k) => g.Nodes.Values.Count(n => n.Kind == k);
    Console.WriteLine($"Nodes: {graph.Nodes.Count} (types={Count(graph, NodeKind.Type)}, members={Count(graph, NodeKind.Member)}, namespaces={Count(graph, NodeKind.Namespace)}, parameters={Count(graph, NodeKind.Parameter)}, concepts={Count(graph, NodeKind.DomainConcept)})");
    Console.WriteLine($"Edges: {graph.Edges.Count}");
    foreach (var group in graph.Edges.GroupBy(e => e.Kind).OrderByDescending(g => g.Count()))
        Console.WriteLine($"  {group.Key,-16} {group.Count()}");
    Console.WriteLine($"Summaries: {graph.Summaries.Count}");
    Console.WriteLine($"Domain concepts: {graph.Concepts.Count}");
    if (graph.Diagnostics.Count > 0)
    {
        Console.WriteLine($"Index warnings: {graph.Diagnostics.Count}");
        foreach (var diagnostic in graph.Diagnostics.Take(5)) Console.WriteLine($"  ! {diagnostic}");
    }
}

/// <summary>
/// The neighborhood report, shared by the in-memory builder and the SQLite index, so the two paths cannot drift
/// into printing different shapes from the same data.
/// </summary>
static void PrintNeighborhood(NeighborhoodContext ctx)
{
    Console.WriteLine($"Target: {ctx.Target.FullName}");
    Console.WriteLine($"Declaring type: {ctx.DeclaringType?.Name ?? "-"}");
    Console.WriteLine($"Callers: {string.Join(", ", ctx.Callers.Select(c => c.Name))}");
    Console.WriteLine($"Callees: {string.Join(", ", ctx.Callees.Select(c => c.Name))}");
    Console.WriteLine($"Namespace peers: {string.Join(", ", ctx.NamespacePeers.Select(n => n.Name))}");
}

/// <summary>The between-symbols report, shared by both paths for the same reason.</summary>
static void PrintSubgraph(PathSubgraph subgraph, string from, string to)
{
    var kinds = string.Join(", ", subgraph.Kinds).ToLowerInvariant();
    if (!subgraph.HasPath)
    {
        Console.WriteLine($"No path from {from} to {to} over {kinds}.");
        Console.WriteLine("Nothing connects them in that direction. Try the other order, or --edge all.");
        return;
    }

    Console.WriteLine($"{subgraph.Nodes.Count} node{(subgraph.Nodes.Count == 1 ? "" : "s")} and " +
                      $"{subgraph.Edges.Count} edge{(subgraph.Edges.Count == 1 ? "" : "s")} between {from} and {to}");
    Console.WriteLine($"  walked edge kinds: {kinds}");
    foreach (var node in subgraph.Nodes)
        Console.WriteLine($"  {subgraph.RoleOf(node.Id),-12} {node.Kind,-9} {node.FullName}  [{node.Id}]");

    if (subgraph.Edges.Count == 0) return;

    // Names come from the subgraph itself: every endpoint of an induced edge is on the path, so it is already
    // in the node list - which is what lets this print identically with or without a graph in hand.
    var names = subgraph.Nodes.ToDictionary(n => n.Id, n => n.FullName);
    Console.WriteLine("  edges:");
    foreach (var edge in subgraph.Edges)
        Console.WriteLine($"    {(names.TryGetValue(edge.SourceId, out var s) ? s : edge.SourceId)} -> " +
                          $"{(names.TryGetValue(edge.TargetId, out var t) ? t : edge.TargetId)}  ({edge.Kind.ToString().ToLowerInvariant()})");
}

/// <summary>One edge-kind parser for the flag and the config file, so the accepted spellings cannot differ.</summary>
static bool TryParseEdge(string kind, List<EdgeKind> into, out string error)
{
    if (kind.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        into.AddRange(Enum.GetValues<EdgeKind>());
        error = "";
        return true;
    }

    if (Enum.TryParse<EdgeKind>(kind, ignoreCase: true, out var parsed))
    {
        into.Add(parsed);
        error = "";
        return true;
    }

    error = $"Unknown edge kind '{kind}'. Known kinds: {string.Join(", ", Enum.GetNames<EdgeKind>())}, or 'all'.";
    return false;
}

static string Duration(TimeSpan value) =>
    value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");

static string Truncate(string text, int max) =>
    string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "...";

/// <summary>
/// Answer callers/callees straight from the SQLite side-car. Returns false - and the caller falls back to the
/// in-memory resolver - unless the reference names exactly one symbol, so that ambiguity is always reported by
/// the resolver, with its ranking and its candidates, rather than by a second opinion here.
/// </summary>
static bool TryAnswerFromIndex(SqliteGraphQuery index, string verb, string reference, out int exitCode)
{
    exitCode = 0;
    if (index.FindUnique(reference) is not { } node) return false;
    var nodes = verb == "callers" ? index.Callers(node.Id) : index.Callees(node.Id);
    Console.WriteLine($"{verb} of {node.FullName}: {nodes.Count}");
    foreach (var n in nodes.Take(40)) Console.WriteLine($"  {n.Kind} {n.FullName}");
    return true;
}

/// <summary>
/// One message for a reference that did not resolve, shared by every verb that takes a symbol,
/// exit behaviour cannot drift between them. The candidate ids are the point: the caller fixes it without
/// another round trip, and is never handed a silent choice between two symbols.
/// </summary>
static string ExplainResolution(SymbolResolution resolution, string which = "")
{
    var where = which.Length == 0 ? "" : $" ({which})";
    return resolution.IsAmbiguous
        ? $"'{resolution.Reference}'{where} matches {resolution.Candidates.Count} symbols - give more of the " +
          $"name, or pass an id:\n{resolution.CandidateList()}"
        : $"No symbol matches '{resolution.Reference}'{where}. Try: meminerva find \"{resolution.Reference}\"";
}

static void PrintHelp()
{
    Console.WriteLine("""
meminerva - a code knowledge-graph memory layer for C#

  meminerva index <path>              Index a .sln/.csproj (or dir) into the graph
  meminerva index <path> --incremental  Reuse the previous graph when nothing changed
  meminerva index <path> --sqlite       Also write graph.sqlite: callers/callees then answer from an
                                        index instead of loading the graph (~1 ms vs ~500 ms at 60 MB)
  meminerva summarize [--force] [--llm] [--limit N] [--concurrency N]
                                      Generate summaries + concepts + embeddings
                                      --limit N       caps the symbol count (cheap trial run)
                                      --concurrency N calls in flight (default 8, lower if rate-limited)

  Parallel work on one graph - any verb above accepts:
                                      --only <glob>   project names when indexing ("Genelife.Api*"),
                                                      symbol ids/names when summarizing ("Genelife.Api.*")
                                      --shard K/N     this run owns piece K of N, disjoint from the others
                                      e.g. four workers on one graph:
                                        summarize --only "Genelife.Api.*" --shard 1/4 --out w1
                                        summarize --only "Genelife.Api.*" --shard 2/4 --out w2
                                      Each worker writes its own --out directory; combine the results
                                      afterwards instead of pointing several writers at one graph.
  meminerva sqlite                       Build graph.sqlite from the existing graph (one-off, ~2 s)
  meminerva merge --out <base> <dir...>
                                      Fold shard runs back into one graph (the --out must hold the base graph).
                                      Carries a summary only while its owner's content hash still matches;
                                      rebuilds nothing, so run `summarize` once afterwards for the rollups.
  meminerva query "<question>"        Semantic + graph retrieval
  meminerva find <name>               Fuzzy symbol lookup

  A <symbol> is a bare name (GetPlayerId), a name qualified by its declaring type
  (AppearanceEndpoints.Me), or an exact documentation id. A name several symbols
  answer to is refused with the candidates rather than guessed at.
  meminerva callers <symbol>          Who calls this
  meminerva callees <symbol>          What this calls
  meminerva neighborhood <symbol>     Structural context of a symbol
  meminerva between <from> <to>       Whole subgraph on some path between two symbols
                                      [--edge <kind|all>] [--max-hops N], default calls
  meminerva concepts                  List extracted domain concepts
  meminerva stats                     Graph statistics
  meminerva estimate                  Cost preflight: calls, tokens and $ for this graph
                                      --in-price/--out-price/--embed-price  per 1M tokens
                                      --output-tokens N  assumed completion tokens per call
  meminerva reparse-citations          Re-derive citations from stored summaries (no model calls)
  meminerva citations [--prompt-version v3]
                                      Grounding coverage: how many summaries cite evidence
                                      --prompt-version V scores only summaries at that version
  meminerva provider                  Show the resolved --llm provider config (no secrets)

  --out <dir>   Artifact directory (default: .meminerva)

  Configuration file - every flag above except --edge can live in meminerva.json,
  so a run needs no long command line:
      meminerva.json is read from the artifact directory, then the working directory
      --config <path>      use that file instead
      --print-config       print the settings this run will use, then exit
  A "provider" block carries baseUrl, chatModel, embeddingBaseUrl, embeddingModel,
  embeddingDimensions, httpReferer, appTitle and allowNoKey.
  Explicit flags win over the file. An unknown or misspelt setting is an error, not a
  silent default. For provider settings the environment wins over the file, so a
  committed config cannot redirect traffic away from the configured endpoint.
  Secrets stay in the environment (MEMINERVA_API_KEY), never in the file - a
  provider.apiKey entry is rejected.
  --llm         Use the OpenAI-compatible endpoint from the environment
                (MEMINERVA_API_KEY / MEMINERVA_BASE_URL / MEMINERVA_CHAT_MODEL).
""");
}
