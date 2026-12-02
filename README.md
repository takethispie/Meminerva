# Meminerva

A **memory layer for LLMs specialized in C#**: it indexes a .NET codebase into a
*code knowledge graph* and layers generated descriptions (technical, implementation,
domain, role) on top of it, so a coding agent can recall **what code exists**, **how it
works**, and **what it means in domain terms**.

The premise: for C#, the graph is not something an LLM should guess. Roslyn can tell you
exactly what calls what, what implements what, and what contains what. Meminerva uses the
compiler for structure and reserves the LLM for interpretation (summaries).

---

## Design in one picture

```
                ┌──────────────────────────┐
   source  ─▶   │  Roslyn indexer           │  exact structure (compiler truth)
                │  Indexing/                │
                └────────────┬─────────────┘
                             ▼
                ┌──────────────────────────┐
                │  CodeGraph                │  nodes + edges + summaries + concepts
                │  Core/                    │
                └───────┬──────────┬────────┘
                        │          │
        ┌───────────────▼──┐   ┌───▼────────────────────┐
        │ Summarization     │   │ Query / retrieval       │
        │ Memory/           │   │ Query/                  │
        │ per-layer, hashed │   │ traversal + semantic    │
        └───────────────┬───┘   └───┬────────────────────┘
                        │           │
                        └─────┬─────┘
                              ▼
                     coding agent / CLI / your app
```

Two retrieval modes, used together:

- **Structured traversal** answers impact questions: *who calls this, what does it call,
  what implements this interface*. Exact, cheap, no model needed.
- **Semantic search** answers locate questions: *where is the auth stuff*. Embeddings over
  generated summaries, then the graph expands the hits into real structure.

---

## Projects

| Project | Responsibility |
|---|---|
| `Meminerva.Core` | Domain model (nodes/edges/summaries/concepts), abstractions, hashing |
| `Meminerva.Indexing` | Roslyn extractor: source → `CodeGraph` (structure only) |
| `Meminerva.Storage` | Persistence: JSON graph store, SQLite graph store, in-memory store, vector store |
| `Meminerva.Memory` | Summarization pipeline, domain concepts, embeddings, prompt building |
| `Meminerva.Providers` | Real providers: OpenAI-compatible `IChatClient` + embeddings (no heavy SDK) |
| `Meminerva.Query` | `MemoryQueryEngine`: traversal + semantic retrieval + composite query |
| `Meminerva.Cli` | End-to-end command line: index → summarize → query |
| `Meminerva.Tests` | xUnit: 98 tests — indexer, query, retrieval, summarization, providers, store, incremental, concurrency, grounding, grading |
| `Meminerva.Benchmark` | Side-by-side benchmark: graph+summaries context vs grep+read, graded on graph ground truth |

---

## The graph

**Nodes**: `Assembly`, `Project`, `Namespace`, `Type`, `Member`, `Parameter`,
`Attribute`, `DomainConcept`.

**Edges** (each tagged with `Provenance` = Compiler / Heuristic / Llm / Human, so ground
truth is never confused with inference):

| Edge | Meaning |
|---|---|
| `Contains` | structural nesting (project→namespace→type→member) |
| `Calls` | resolved invocation / object construction — a call site |
| `References` | non-call usage: field/property/event reads & writes, method groups |
| `Inherits`, `Implements`, `Overrides` | type hierarchy |
| `UsesType`, `ReturnsType`, `HasParameter` | signature & reference structure |
| `DecoratedWith` | attributes |
| `ImplementsConcept`, `InvokesConcept` | links to extracted domain concepts |

**Node identity** is the Roslyn documentation-comment id, e.g.
`M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)`. It encodes the signature and
survives recompilation, unlike file+line. Ids are the stable key for everything downstream.

**Partial indexes are disclosed, never silent.** A project MSBuild cannot load is recorded in
`CodeGraph.Diagnostics` and surfaced by `meminerva index`, `meminerva stats` and
`meminerva_graph_stats` — a graph missing a whole project must not look complete.

---

## Summaries are layered, grounded, and invalidated

Each symbol gets descriptions at four abstraction levels, plus a synthesized rollup:

| Layer | What it captures |
|---|---|
| `Technical` | signature: inputs, outputs, void/return, modifiers |
| `Implementation` | how it works: callees, algorithm, dependencies |
| `Domain` | business capability / concept, **derived from the neighborhood** |
| `Role` | cross-cutting role (entry point, data access, validation, ...) |
| `Rollup` | type/namespace summary synthesized from children summaries |

Four rules make this trustworthy rather than plausible-sounding fiction:

1. **Grounding.** The summarizer receives compiler-extracted facts plus the symbol's
   *neighborhood* (callers, callees, peers, base types) — never the isolated body. A
   function's domain meaning usually lives in its neighbors, not its own source.
2. **Citation.** Every layer instruction ends with a concrete `Evidence: [id], [id]` line and the
   ids are parsed from it onto the `SummaryNode`. Stating the rule only in the system prompt as
   prose did not work: 451 of 491 uncited summaries had citable ids right there in the prompt, while
   the Domain layer's explicit `Concept:` line was obeyed reliably. Requirements given an explicit
   closing line are followed; general prose rules are not.
3. **Invalidation.** Every summary records the owner's `SourceHash` and the `PromptVersion`.
   Source hashes fold in the call neighborhood, so changing a caller invalidates the callee's
   summary too. Re-runs only regenerate what changed — *including rollups*, which track the prompt
   version as well, because they are synthesized from member summaries rather than from the type's
   own source.
4. **Protection.** Output an LLM (or a human) produced is never overwritten by a cheaper
   summariser without `--force`. Running `summarize` without `--llm` over an `--llm` index is
   **refused outright** — that work is not free to recompute. Upgrading *free* output (the
   deterministic summariser, rollups) to `--llm` needs no override, because there is nothing of
   value to lose.

Together these keep the corpus *trustworthy* (never invented), *current* (never silently stale)
and *safe to regenerate* (never silently overwritten).

### Measuring grounding

Citations are only worth storing if they are real and countable, so there is a command for it:

```
$ meminerva citations --out .meminerva-llm
  layer          summaries   cited  coverage  recoverable
  Domain               189     189     100%            0
  Implementation       189     189     100%            0
  Role                 189     189     100%            0
  Technical            189     189     100%            0
  TOTAL                756     756     100%            0
```

`recoverable` is the column that matters: units that missed the property even though the prompt
supplied what they needed. Reporting it apart from units that had nothing to cite is what separates
a prompt problem from a data problem — they need opposite fixes. `--prompt-version V` scores only
the summaries one prompt version wrote, which is what makes a cheap `--limit` probe readable: a few
units are invisible in a corpus average still dominated by the old version.

How this repo got there, measured at each step:

| | coverage |
|---|---|
| citation rule stated only as prose in the system prompt | 265 / 756 (35%) |
| same rule re-requested as an explicit `Evidence: [id], [id]` closing line | 735 / 756 (97%) |
| + lenient parsing and a retroactive re-parse (`meminerva reparse-citations`) | **756 / 756** |

The leniency earns its keep: the model writes the `Evidence:` line but sometimes drops the brackets
it was asked for, and a parser demanding `[id]` silently discards evidence it was just handed.
Recovery is free because the summary text is already on disk — the re-parse makes **zero model
calls**, which is why it is a separate command rather than another paid run.

---

## Domain concepts

Domain concepts are first-class nodes (`C:order`), so the domain vocabulary is queryable
alongside the structure. Two producers feed them, told apart by `Provenance`:

- **Heuristic** — `DomainConceptExtractor` derives concepts from type names (`OrderService` →
  concept **Order**), confidence 0.4. It fills in symbols nothing else modelled.
- **Llm** — with `--llm`, the Domain layer's `Concept:` line is recorded as that symbol's concept.
  The deterministic pass *defers* to it instead of second-guessing it, and a rebuild deletes only
  its own provenance, so the model's work is never erased on the next run.

On the LLM index in this repo, 189 symbols produced 153 concepts this way.

---

## Quick start

```bash
# 1. Build the structural graph from a solution or project
dotnet run --project src/Meminerva.Cli -- index Meminerva.sln

# 1b. Re-index incrementally (reuses the graph when nothing changed)
dotnet run --project src/Meminerva.Cli -- index Meminerva.sln --incremental

# 2. Generate summaries + domain concepts + embeddings
dotnet run --project src/Meminerva.Cli -- summarize

# 2b. ... with a real model (needs MEMINERVA_API_KEY; falls back if absent)
dotnet run --project src/Meminerva.Cli -- summarize --llm

# 2c. Validate the provider on a bounded trial first - tens of calls, not thousands
dotnet run --project src/Meminerva.Cli -- summarize --llm --limit 8 --out .meminerva-probe
dotnet run --project src/Meminerva.Cli -- citations --prompt-version v3 --out .meminerva-probe

# 3. Ask questions
dotnet run --project src/Meminerva.Cli -- query "how does the pipeline decide what to regenerate"
dotnet run --project src/Meminerva.Cli -- callers M:Meminerva.Memory.SummaryPipeline.RunAsync
dotnet run --project src/Meminerva.Cli -- concepts
```

Artifacts land in `.meminerva/` (`graph.json`, `embeddings.json`, `embeddings.meta.json`,
`files.json`). Use
`--out <dir>` to change that. `summarize --force` regenerates everything ignoring hashes.

### Configuration file

Every flag can live in `meminerva.json` instead of on the command line. It is read from the artifact directory
(`<out>/meminerva.json`), then from the working directory; `--config <path>` names one explicitly.

```json
{
  "out": "G:/dev/meminerva-genelife",
  "only": "Genelife.Api.*",
  "shard": "1/4",
  "concurrency": 8,
  "llm": true,
  "sqlite": true,
  "maxHops": 4,
  "edges": ["calls"]
}
```

```bash
dotnet run --project src/Meminerva.Cli -- summarize      # no flags at all
dotnet run --project src/Meminerva.Cli -- --print-config # what this run will actually use
```

Provider settings live here too, so a local model run needs no environment at all:

```json
{
  "provider": {
    "baseUrl": "http://127.0.0.1:1234/v1",
    "chatModel": "qwen2.5-coder-16b",
    "embeddingBaseUrl": "http://127.0.0.1:11434/v1",
    "embeddingModel": "nomic-embed-text",
    "embeddingDimensions": 768,
    "allowNoKey": true
  }
}
```

Three rules make it safe to rely on: **explicit flags win over the file** (a flag list replaces the file's
list rather than extending it); **unknown or misspelt settings are an error naming the key**, because a typo
that is silently ignored runs with a setting nobody chose; and **secrets are not read from this file** — the
API key stays in `MEMINERVA_API_KEY`, and a `provider.apiKey` entry is rejected with that reminder.

For provider settings the order is **environment, then file, then default** — the opposite of the other
settings, on purpose: a committed config file must not be able to redirect traffic away from the endpoint the
machine's operator configured. Resolution is per setting, so env can pin the endpoint while the file supplies
the model names. `--print-config` shows each one with where it came from (`[env]`, `[file]`, `[default]`).
A full example lives in `meminerva.sample.json`.

### Commands

```
meminerva index <path> [--incremental]   Index a .sln/.csproj (or a dir) into the graph
                                         --only <glob>    index these projects only, e.g. "Genelife.Api*"
meminerva summarize [options]            Summaries + domain concepts + embeddings
                                         --llm            use the configured endpoint
                                         --force          regenerate everything, ignoring hashes
                                         --limit N        cap the symbol count (cheap trial run)
                                         --concurrency N  calls in flight (default 8)
meminerva merge --out <base> <dir...>    Fold shard runs back into one graph
meminerva sqlite                         Build graph.sqlite from the existing graph (disposable)
meminerva query "<question>"             Semantic + graph retrieval
meminerva find <name>                    Fuzzy symbol lookup
meminerva callers <symbol>               Who calls this
meminerva callees <symbol>               What this calls
meminerva between <from> <to>            Every node on any path between two symbols
                                         --edge <kind|all>  which edges may be walked (default: calls)
                                         --max-hops N       stop after N hops
meminerva neighborhood <symbol>          Structural context of a symbol
meminerva concepts                       List extracted domain concepts
meminerva stats                          Graph statistics
meminerva estimate                       Cost preflight: calls, tokens and $ for this graph
meminerva citations [--prompt-version V] Grounding coverage: how many summaries cite evidence
meminerva reparse-citations              Re-derive citations from stored text (no model calls)
meminerva provider                       Show the resolved --llm config (no secrets)
```

`<symbol>` is a bare name (`GetPlayerId`), a name qualified by its declaring type
(`AppearanceEndpoints.Me`), or an exact document id. A name that matches several symbols is refused with
the candidates listed rather than guessed between — three endpoints called `Me` are genuinely ambiguous, and
a silent pick is the plausible-wrong-answer this layer exists to prevent.

> On .NET 10, `dotnet new sln` emits `.slnx`; `MSBuildWorkspace` needs the classic `.sln`.
> This repo ships a `Meminerva.sln` for that reason (`dotnet new sln --format sln`).

---

## Providers: running summaries on a real model

The default `DeterministicSummarizer` needs no API keys — it derives descriptions from
extracted facts, so the whole pipeline runs (and tests) offline. To use a real model, point
Meminerva at any **OpenAI-compatible endpoint** (OpenAI, Azure OpenAI v1, Ollama, LM Studio,
vLLM, OpenRouter…):

```bash
export MEMINERVA_BASE_URL=https://api.openai.com/v1     # default
export MEMINERVA_API_KEY=sk-...                          # required unless MEMINERVA_ALLOW_NO_KEY=1
export MEMINERVA_CHAT_MODEL=gpt-4o-mini                  # default
export MEMINERVA_EMBED_MODEL=text-embedding-3-small      # default
dotnet run --project src/Meminerva.Cli -- summarize --llm
```

`--llm` swaps in `LlmSummarizer` plus real embeddings; with no credentials it warns and falls
back to the offline path. `Meminerva.Providers` implements `IChatClient` and the embedding
provider over plain `HttpClient` — no OpenAI SDK dependency — so it also works against local
runtimes (`MEMINERVA_ALLOW_NO_KEY=1`, `MEMINERVA_BASE_URL=http://localhost:11434/v1`).

Programmatically:

```csharp
IChatClient client = /* any MEAI IChatClient, incl. ProviderFactory.CreateChatClient(...) */;
var pipeline = new SummaryPipeline(graph, new LlmSummarizer(client, "gpt-4o-mini"));
await pipeline.RunAsync();
```

`PromptBuilder` produces the grounded prompt; `LlmSummarizer` parses the closing
`Evidence: [id], [id]` line into the summary's citations and the `Concept:` line into a domain
concept. The LLM path is verified offline in tests with a stub `IChatClient` and a fake
`HttpMessageHandler`, so no network or key is needed to run CI.

### OpenRouter

OpenRouter speaks the same OpenAI-compatible surface for both chat and embeddings, so it works
with the provider above — with three specifics handled for you:

```bash
export MEMINERVA_BASE_URL=https://openrouter.ai/api/v1
export MEMINERVA_API_KEY=sk-or-...
# model ids MUST be "provider/model" — bare names 404 on OpenRouter:
export MEMINERVA_CHAT_MODEL=anthropic/claude-3.5-sonnet
export MEMINERVA_EMBED_MODEL=openai/text-embedding-3-small   # omitting these defaults to the slugs below
# optional, only affects OpenRouter leaderboard placement:
export MEMINERVA_HTTP_REFERER=https://your-app.example
export MEMINERVA_APP_TITLE=Meminerva
dotnet run --project src/Meminerva.Cli -- summarize --llm
```

1. **Model slugs.** `ProviderFactory` detects the `openrouter.ai` host and defaults to
   `openai/gpt-4o-mini` + `openai/text-embedding-3-small`; `ProviderFactory.OpenRouter(apiKey)`
   gives the same preset programmatically.
2. **Attribution headers.** `MEMINERVA_HTTP_REFERER` / `MEMINERVA_APP_TITLE` are sent as
   `HTTP-Referer` and `X-OpenRouter-Title`. Optional, but `HTTP-Referer` is required for app
   attribution.
3. **`encoding_format: "float"`** is sent explicitly, so a provider default of `base64` can't
   break vector parsing.

If you want OpenRouter for chat but a different embeddings endpoint, set
`MEMINERVA_EMBED_BASE_URL` / `MEMINERVA_EMBED_API_KEY` independently.

`scripts/use-openrouter.ps1` sets all of these for the current session, so the key never touches
the command line or shell history. It must be **dot-sourced** (note the leading `. `) or the
variables die with the child process:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force   # Windows defaults to Restricted
. .\scripts\use-openrouter.ps1
```

`-Scope Process` affects only that window, needs no administrator rights, and reverts when the
window closes.

---

## Cost and speed

A full pass over this repo is 189 symbols x 4 layers = **756 model calls**. Three things keep that
affordable, and keep it from being spent twice.

**Calls run concurrently.** These are HTTP waits, so the ceiling is latency rather than CPU — a
*stronger* model would be slower here, since larger models generate more slowly. Work is planned
serially (every graph read happens up front) and the calls then run with bounded parallelism; only
the graph writes are serialised. Measured on 120 calls:

| `--concurrency` | 1 | 4 | **8** (default) | 16 |
|---|---|---|---|---|
| wall clock | 36.2s | 9.1s | 4.6s | 2.5s |

Near-linear, so provider rate limits become the real ceiling. `--concurrency 1` restores strictly
sequential behaviour for endpoints that throttle (429s surface as `failed=N`, and a re-run picks up
only what is missing).

**You can cost a run before paying for it.** `meminerva estimate` builds every prompt the run would
actually send and reports the measured input tokens, the call count, and the price at the rates you
pass. Nothing is guessed from symbol count alone, because prompt size depends on each symbol's
neighbourhood and excerpt:

```
$ meminerva estimate --out .meminerva-llm
  symbols            189 (163 members, 26 types)
  chat calls         756
  prompt tokens      239,325  (measured across every real prompt)
  completion tokens  257,040  (assumed 340/call - calibrate with --output-tokens)
  chat               $0.1901   (@ $0.15/M in, $0.60/M out)
  embeddings         $0.0053   (@ $0.02/M)
  TOTAL              $0.1954
```

Calibrated against a real run: it predicted 189 symbols, 756 calls, 782 embedding inputs and ~7
minutes for the index above, which is what the live run then reported.

**An interrupted run resumes instead of re-paying.** Progress is reported per symbol with elapsed
time and an ETA, and the graph is checkpointed every 25 symbols — so killing a run mid-flight keeps
what was already paid for. Re-running **without** `--force` skips summaries whose hash and prompt
version already match and continues where it stopped. `--limit N` bounds a live run to a handful of
symbols, so "is the provider configured?" and "is the output any good?" cost tens of calls, not
thousands.

**Embeddings are batched and reused.** The `/embeddings` endpoint takes an array, so summaries go
several per request, and every stored vector records a hash of the text it was built from:

| | requests |
|---|---|
| 426 summaries, one request each | 426 |
| 426 summaries, batched | **7** |
| unchanged re-run | **0** |
| one summary edited | **1** |

A batch the endpoint rejects (too many inputs, or one input over a per-request limit) is **halved and
retried** rather than lost, degrading to one call per text instead of failing the whole batch. Vectors
are pruned rather than cleared, so nothing still valid is thrown away.

---

## Incremental indexing

`--incremental` keeps a content-hash manifest (`files.json`) and a previous graph:

- **Nothing changed** → the previous graph is returned untouched; Roslyn is not run at all.
- **Something changed** → only the changed files are re-extracted. Untouched files keep their
  nodes, edges and summaries; summaries belonging to changed symbols are dropped, and a changed
  symbol's neighbours have their `SourceHash` shift so exactly the affected summaries regenerate.
- **Most of the tree changed** → a full pass is cheaper than a surgical merge, and the reported
  `strategy` says which path ran (`reused` / `incremental` / `full`).

Edges are dropped by *source*, never by target: an edge from an untouched file into a changed one
is still derived from unchanged source, and the untouched file is never re-walked — dropping it by
target loses it permanently. Verified by comparing an incremental graph against a full one: node
signatures and edge sets are identical (1078 nodes / 4619 edges both ways on this repo).

> The incremental path trusts its seed graph, and a renamed symbol can leave incoming edges from
> untouched files stale. That case is detected and reported as an index warning; a full index is
> always the ground truth.

```
Incremental: changedFiles=50 reusedAll=False summariesReused=1373 summariesDropped=102
Incremental: changedFiles=0  reusedAll=True  summariesReused=0    summariesDropped=0
```

The first line is a real re-index after adding a project; the second is a genuine fast path.

---

## Running the summaries in parallel

Summarising is the expensive step (calls, not CPU), so it splits: give each worker a shard of one shared
graph, then merge. `--shard K/N` takes a contiguous range of the id-sorted symbols, so the slices tile
exactly — disjoint, evenly sized, and identical in every process. `--only` narrows first, by project name when
indexing and by symbol id/name when summarising.

```bash
meminerva index . --out base                    # once, shared
cp base/graph.json w1/ ; ... w4/                # each worker starts from the same graph
meminerva summarize --out w1 --shard 1/4        # ... 2/4, 3/4, 4/4 in parallel
meminerva merge --out merged w1 w2 w3 w4        # fold them back
meminerva summarize --out merged                # one pass: rebuilds the rollups, skips everything else
```

Each worker needs its own `--out`: the summariser persists as it goes, and two writers on one graph is
corruption rather than parallelism.

What the merge takes, and nothing else:

- **Summaries** only while the owner's content hash still matches — the rule the incremental path already
  uses, and what makes parallel work safe: a worker's paid text survives exactly when the code it describes
  has not moved since that worker ran.
- **Concept nodes and their edges**, dropping edges whose endpoints no longer exist.
- **Vector records by their `(owner, layer)` key.** The store is a map, not a positional array, so shard
  vectors union cleanly.
- **Not the rollups.** A rollup composes its children, and a shard only ever saw its own, so every shard's
  rollup is a partial answer: they are refused and rebuilt by the single pass above. The report says how many.

Structure that *disagrees* between a shard and the base is counted and reported, never resolved in favour of
whichever directory was listed last.

Verified on a small project: three shards took 4 / 4 / 5 symbols, and the merged corpus matched a single
unsharded run exactly — same keys, same text layer for layer, same vector count, no diagnostics.

---

## Storage options

| Store | Use |
|---|---|
| `JsonGraphStore` | default; whole graph as one JSON document |
| `SqliteGraphStore` | real tables (`nodes`, `edges`, `summaries`, `concepts`) with indexes |
| `InMemoryGraphStore` | tests / one-shot runs |

`SqliteGraphStore` is a drop-in `IGraphStore` for larger graphs and lets a database do the
querying/joining. Both are exercised by the same round-trip tests.

**Checkpoints append; they do not rewrite.** A long summarise run persists every 25 symbols, and rewriting the
whole document each time costs more than the model calls it protects: on this repo's 60 MB graph a full save is
275 ms, while appending a 100-summary checkpoint is **1.5 ms** (183×). `JsonGraphStore` therefore appends to an
append-only `graph.json.journal` and replays it on load — so an interrupted run resumes with everything it paid
for, and a torn final line is dropped and reported rather than silently accepted. The finishing `summarize` save
`SqliteGraphStore` does the same job as one upsert per summary in a transaction.
At 1M LoC this is the difference between ~26 hours of checkpoint I/O and about half a minute.

**The SQLite store runs in WAL mode**, with `synchronous=NORMAL` and a 5 s busy timeout. Measured on the GeneLife
index, with a writer committing checkpoints while a reader kept querying:

| | WAL | default rollback journal |
|---|---|---|
| reader latency while writing | median 1.2 ms, p95 16.4 ms, 0 failures | median 1.0 ms, **1 commit completed** |
| writer progress in the same window | **17 commits**, 7.1 ms each | 1 commit, 166 ms |

That is the whole point: one process indexing or summarising no longer stalls the agents reading the same file.
It is also honest about what it does *not* buy — bulk save is the same either way, and read latency is unchanged
(278 ms vs 269 ms for `between`, i.e. noise). `synchronous=NORMAL` keeps the database consistent across a process
crash, trading durability against a power cut, which is the right trade for an artefact that can be rebuilt.
Connections are deliberately **not** pooled: a pooled handle keeps the file open, so the store could no longer be
deleted, replaced or copied by a backup.

Writing the store prepares one statement per table and rebinds its parameters per row, instead of building a
command for each of the ~130,000 rows: 1850 ms -> **1424 ms** on the 60 MB graph. That is 23%, not the order of
magnitude it looks like it should be, and the measurement says why — the floor is the 130,000 round trips
themselves (~10 us each), not the SQL parsing. Turning the journal's fsync off during a full rebuild changed
nothing either (1411 ms), because one transaction commits once, so it was reverted.

**The load is the cost of a one-shot query, so an index answers it instead.** On this repo's 60 MB graph a
`callers` question spends 494 ms of its 517 ms loading and 12 ms traversing. `meminerva sqlite` writes a
queryable `graph.sqlite` beside the JSON (95 MB, 6 s, `--sqlite` on `index` does it in the same pass), and
`callers`/`callees` then answer from indexed SQL with a recursive CTE instead of materialising the corpus:

| on the GeneLife index (49 MB, 99,334 edges) | loading the graph | from `graph.sqlite` | |
|---|---|---|---|
| `callers GetPlayerId` | 577 ms | **112 ms** | 5.1× |
| `callees AppearanceEndpoints.Me` | 577 ms | **167 ms** | 3.4× |
| `find Wallet` | 555 ms | **118 ms** | 4.7× |
| `neighborhood AppearanceEndpoints.Me` | 596 ms | **186 ms** | 3.2× |
| `between AppearanceEndpoints.Me GetPlayerId` | 801 ms | **182 ms** | 4.4× |
| output identical, line for line | | **yes** | |

The same question answered by both paths is byte-identical, which took some deliberate work: the engine and the
index now agree on *order* (nearest first, then by id) and on *caps* (a 25-of-37 bucket is cut after sorting,
not during the walk), because two implementations that disagree about which 25 of 37 callers to show look like
they disagree about the code.

`graph.json` stays the artifact of record — diffable, greppable, what the merge tooling reads — and the
side-car is disposable: delete it and the CLI falls back to loading. Exact ids and exact names resolve
through the index; anything fuzzy, or a name that needs ranking, deliberately falls back to the in-memory
resolver, and an ambiguous name is still refused with candidates rather than guessed at. A parity test
asserts the SQL walk and the in-memory walk return the same nodes at depths 1–3 for *every* member in the
fixture, because a faster wrong answer is worse than the slow right one.

---

## Using it from a coding agent (MCP)

`Meminerva.Mcp` is a **Model Context Protocol server** over stdio: it loads the index and exposes
the query surface as tools, so Claude Code / Codex / any MCP client can interrogate the codebase.

```bash
dotnet build src/Meminerva.Mcp
# the server reads the index from MEMINERVA_INDEX (default: .meminerva)
```

Client configuration (e.g. Claude Code's `.mcp.json`):

```json
{
  "mcpServers": {
    "meminerva": {
      "command": "dotnet",
      "args": ["C:\\path\\to\\Meminerva\\src\\Meminerva.Mcp\\bin\\Debug\\net10.0\\Meminerva.Mcp.dll"],
      "env": { "MEMINERVA_INDEX": "C:\\path\\to\\Meminerva\\.meminerva" }
    }
  }
}
```

Every tool that takes a symbol accepts a bare name, a type-qualified name or an exact id — the resolved
name and id are echoed back, so a model never has to spell a documentation id to ask a question.
Tools:

| Tool | Use |
|---|---|
| `meminerva_find_symbol` | fuzzy name → symbol ids, when you want to see the candidates |
| `meminerva_get_callers` / `_callees` | dependents / dependencies (impact analysis) |
| `meminerva_get_subgraph_between` | every node on any path between two symbols, with roles |
| `meminerva_get_implementations` | implementers of an interface, overriders of a member |
| `meminerva_get_usage` | every indexed reference |
| `meminerva_get_members` | members of a type |
| `meminerva_get_neighborhood` | structure **plus** generated summaries for a symbol |
| `meminerva_recall` | semantic + graph retrieval for open questions |
| `meminerva_list_concepts` | extracted domain concepts |
| `meminerva_graph_stats` | index statistics |

### One server, many clients

The stdio transport spawns **one server process per client**, so every client carries its own copy of the graph
— 154 MB each on a 60 MB index, with its own load on start. For a deployment, run one process and let clients
connect over HTTP:

```bash
MEMINERVA_INDEX=/srv/meminerva \
MEMINERVA_MCP_HTTP=http://0.0.0.0:8080 \
MEMINERVA_MCP_TOKEN=... \
  dotnet src/Meminerva.Mcp/bin/Debug/net10.0/Meminerva.Mcp.dll
```

```json
{ "mcpServers": { "meminerva": { "url": "http://server:8080/", "headers": { "Authorization": "Bearer ..." } } } }
```

- `MEMINERVA_MCP_HTTP` selects HTTP; leave it unset and the server speaks stdio as before.
- `MEMINERVA_MCP_TOKEN` is **required** unless the address is loopback. An unauthenticated endpoint hands the
  whole codebase to anyone who can reach the port, so the server refuses to start rather than warn.
- **The index is reloaded when it changes on disk** (`graph.json`, `embeddings.json`, `embeddings.meta.json`),
  so a re-index reaches every connected client without a restart. Verified end to end: with the server running,
  swapping the index made a symbol that did not exist become findable, and restoring it made it disappear again.
  The check is a file stat per tool call — microseconds — and an unchanged index is never reloaded.

A missing index is reported as an actionable message from the tool, not a server crash.

**A malformed call is not.** If a client omits a required argument or misspells one, the SDK answers
`An error occurred invoking '<tool>'.`, and the real reason - "The arguments dictionary is missing a value for
the required parameter 'query'" - is logged only to the server's stderr, alongside an unhandled-exception line.
The schema from `tools/list` is therefore the authoritative contract, and the server log is where to look when a
client sees that message; nothing else about the failure is inferable from the response.

> Embedding provenance matters: `summarize` writes `embeddings.meta.json` recording which
> provider produced the vectors. The server only uses vectors whose provider matches (and whose
> dimensions agree) — otherwise it silently falls back to lexical search rather than comparing
> mismatched vectors, which would corrupt cosine similarity. For the same reason, `summarize` only
> reuses persisted vectors when the stored provider name matches; switching embedding model
> rebuilds rather than mixing two vector spaces.

---

## Retrieval

`recall` uses both retrievers, because neither is sufficient alone:

1. **BM25** over the summary corpus — pins exact identifiers (`PlaceOrder`,
   `EdgeKind.References`) that embeddings blur. The tokenizer splits camelCase, so "query engine"
   finds `MemoryQueryEngine`.
2. **Vector search** over summary embeddings — catches paraphrases sharing no terms.
3. **Reciprocal rank fusion** (k = 60) merges the rankings: a candidate found by either retriever
   survives, and one found by both rises.
4. **Reranking** on query-term coverage and symbol-name agreement.

The reranker blends the fused score (weight 1.0) with coverage (0.6) and name agreement (0.4)
rather than scoring on lexical signals alone: a purely lexical reranker scores a vector-only match
at zero and truncates it, cancelling the embeddings retriever for exactly the queries it exists to
serve. `IReranker` is pluggable, so a cross-encoder or LLM reranker can replace `HeuristicReranker`.

---

## Benchmarking: with and without the memory layer

`benchmarks/Meminerva.Benchmark` answers the obvious question — *is any of this worth it?* — by
asking the same questions two ways and measuring both.

| strategy | context the model receives |
|---|---|
| `meminerva` | compiler-derived structure plus the layered summaries for the subject, retrieved through the graph and (when configured) the vector store |
| `grep` | keyword search over the source tree, then the matching regions read in full — what a coding agent does today |

Fairness rules, because a benchmark that ignores them measures nothing:

- **One model, one instruction set, one answer call per question per strategy.** The system prompt
  is byte-identical on both sides.
- **The same token budget** (`--context-budget`, default 4000). Otherwise this degenerates into a
  comparison of how much context each side was willing to spend.
- **Correctness is graded, never assumed.** Both sides must end with a machine-checkable
  `Symbols: ...` line, and recall is scored against ground truth derived from the **compiled graph**
  — never from a model. Tokens alone are meaningless, because answering worse always costs fewer
  tokens. Names that exist nowhere in the graph are reported separately as `invented`.
- **The explain family is not handed its own answer key.** It is graded on the callees it names, so
  the structural lists are withheld from that family alone; it gets summaries and source, which is
  the claim a summary layer actually makes.
- **Locate questions are never traversed from their subject**, because the subject *is* the answer.

Question families are generated from the graph (impact, dependencies, explain) alongside
concept-based and curated locate questions, with the answer keys read straight off the graph's edges.

### Running it

Free and offline — retrieval cost only, no model calls:

```bash
dotnet run --project benchmarks/Meminerva.Benchmark -- --index .meminerva-llm --repo . --context-only
```

The full run needs an endpoint. The wrapper reads the key with hidden input and exports it to the
child process, so it never reaches the command line or the shell history:

```powershell
.\scripts\run-benchmark.cmd
```

Per-question tokens, recall, invented names and wall clock land in `benchmark-results.json`. The runs
behind the tables below are committed alongside it, so every figure in this section can be recomputed:
`benchmark-results-big-{800,4000,4000-repeat}.json` and `benchmark-results-big-local-{800,4000}.json`
are the 124-question sample (the `repeat` file is the identical-config cloud rerun behind the
noise-floor figure), and the earlier `-gpu-*` and `-cloud-*` files are the 52-question sample the
tables compare against, including the `-cloud-a` / `-cloud-b` identical pair.

> The harness itself is verified offline against a stub endpoint in two modes: one that echoes the
> symbol names it can see in the context, one that fabricates names. Echoing answers score high
> recall; fabricated ones score zero with their inventions counted. That proves the plumbing and the
> grader, and says nothing about model behaviour — only a live run does.

### Measured on this repo

The question this layer exists to answer is *how much context an answer costs*. Raw tokens alone
say nothing (a wrong answer is cheap) and recall alone says nothing (a verbose right answer is
expensive), so the metric below is **tokens spent per symbol recovered** — total tokens (input plus
output) divided by the gold symbols actually named, where recall is weighted by how many gold symbols
each question has. A quoted percentage is marked **gold-weighted** on that basis or **unweighted** when
it is the plain mean over questions; the two differ, and where they disagree the basis is stated.

One index (`.meminerva-gpu`: 3829 summaries, 3712 model-written), one answer call per question per
strategy, `--context-budget` swept over 800 / 4000, token counts read back from the provider API, 0
errors in every run, two answering models.

**These numbers are a 124-question sample** (`--per-family 30`: Dependencies 30, Explain 30, Impact 30,
Locate 34), replacing the 52-question sample this section previously reported. The sample change is
not cosmetic: at 52 questions two different recall bases happened to agree, and at 124 they do not, so
every figure below names its basis and the earlier claims that did not survive are retired in place
rather than quietly reworded.

Local 16B model — `deepseek-coder-v2-lite-instruct`, served by LM Studio on a local GPU:

| context budget | strategy | input tok/query | recall (gold-weighted) | perfect | tok / recovered symbol |
|---|---|---|---|---|---|
| 800 | **meminerva** | 846 | **53.6%** | 70/124 | **577** |
| 800 | grep | 598 | 26.3% | 20/124 | 838 |
| 4000 | **meminerva** | 2287 | **82.9%** | 90/124 | **894** |
| 4000 | grep | 2327 | 34.4% | 27/124 | 2151 |

Cloud model — `deepseek/deepseek-v4.1-flash` over OpenRouter, same index and summaries, embeddings
still served locally so retrieval is identical across runs:

| context budget | strategy | input tok/query | recall (gold-weighted) | perfect | tok / recovered symbol |
|---|---|---|---|---|---|
| 800 | **meminerva** | 824 | **63.0%** | 80/124 | **591** |
| 800 | grep | 599 | 38.1% | 35/124 | 731 |
| 4000 | **meminerva** | 2168 | **88.5%** | 95/124 | **921** |
| 4000 | grep | 2256 | 63.3% | 61/124 | 1337 |

**The headline is the two results that held across both the sample increase and both models:**

- **At the same budget the layer is worth 25 to 49 recall points, and more where the model is weaker.**
  On the 16B: +27.3 points at 800 (53.6% against 26.3%), +48.5 at 4000 (82.9% against 34.4%). On the
  cloud model: +24.9 at 800 (63.0% against 38.1%), +25.2 at 4000 (88.5% against 63.3%). The weaker the
  answerer, the more the layer is worth — 25 points at both budgets on the strong model, 27 and 49 on
  the weak one.
- **The layer recovers a symbol for less context in all four model-and-budget cells.** 577 against
  grep's 838, and 894 against 2151, on the 16B; 591 against 731, and 921 against 1337, on the cloud
  model. On the 16B at 4000 that is 2.4x less context per symbol recovered. The tightest budget
  remains the cheapest operating point on both sides.

**At a fifth of the budget the outcome depends on the model, so it is stated per model.** Against grep
at 4000, the layer at 800:

- **on the 16B it wins: 53.6% against 34.4%, +19.2 points** (and +28.8 points unweighted), for 2.4x
  fewer tokens per query. Per family on the gold-weighted basis it takes Dependencies, Explain and
  Impact, and loses Locate — **3 of 4**.
- **on the cloud model it is level: 63.0% against 63.3%, -0.2 points**, inside the 0.2-point spread
  measured between two identical repeats. Unweighted that basis reads +9.3 points (74.7% against
  65.4%), and the per-family split is mixed on both bases — 1 of 4 gold-weighted, 3 of 4 unweighted.

Two claims this section used to make are **retired**, not reworded:

- **"At 800 tokens the memory layer beats grep at 4000, in every family" is withdrawn.** It was a
  52-question claim, quoted without measuring the noise floor at the sample size it was quoted at. At
  124 questions the outcome splits by model as above, and no family set is unanimous on both bases.
- **"At an equal budget the layer costs ~11% more input tokens" is retired as factually wrong for this
  data.** At 4000 the layer is slightly *cheaper* per query in total tokens on both models — 2,844
  against 2,955 on the cloud (3.8% less) — where the 52-question sample had it 11% more. The honest
  form of the original point is narrower: reaching that recall with far less context is the advantage,
  not being cheaper at any fixed budget.

The 1500-token budget is no longer tabulated: it was measured at 52 questions and not repeated at 124,
and mixing sample sizes in one table is exactly the error this revision is correcting.

#### What the numbers do not support

- **The invented-name count is not treated as a finding either way.** On the cloud model two identical
  runs at 124 questions produced identical invented counts for the layer (453 and 453) and 98% of
  answers got the same perfect-verdict, so the earlier 236-then-129 swing was a small-sample artifact.
  The 16B model does invent far more with grep than with the layer at a tight budget (918 against 171
  at 800), which is consistent with the rest of the weak-model result, but it is one run and not
  quoted as a claim.
- **The repeat spread is measured on the cloud model only.** The 0.2-point figure comes from two
  identical cloud runs; the 16B budgets were each run once, so the local numbers carry an unmeasured
  spread of at least that order and the 3-of-4 family split there should be read as a direction, not a
  threshold.

Scope: one codebase, 124 questions, two answering models. A signal for this repository, not a general
claim.

`.github/workflows/ci.yml` restores, builds and tests on Ubuntu **and** Windows. The suite needs no
API key and no network — provider paths run against a stub `IChatClient` and a fake
`HttpMessageHandler`, and Roslyn tests build in-memory compilations instead of loading MSBuild. A
final step asserts the CLI still reports *no credentials* when none are set, guarding that
offline guarantee.

---

## Extending

- **Storage**: `IGraphStore` is pluggable (JSON, SQLite, in-memory ship today). A Postgres
  store with the same `nodes`/`edges` schema is a direct port of `SqliteGraphStore`.
  `Microsoft.Extensions.VectorData` slots into `VectorMemoryStore`'s place.
- **Finer-grained incremental indexing**: today the manifest is checked per tree but Roslyn
  still re-resolves the whole compilation on change; restricting extraction to changed syntax
  trees is the next optimization (partial-class members spanning files are the hard case).
- **LLM-written rollups**: rollups are synthesized locally from children's summaries today (still
  the weakest text in the corpus). They already track the prompt version and the producer, so an LLM
  rollup pass slots in as another producer without touching the invalidation logic.

---

## Known limitations (by design, for now)

- `Calls` covers invocation and object-creation sites; `References` covers field, property
  and event reads/writes plus method groups. References are recorded only for symbols that
  are themselves in the index, so framework members do not show up as usages.
- Edges to external/framework types point at ids with no node in the graph; queries skip
  them. Creating placeholder nodes for framework types is a deliberate non-goal so far.
- A node-less target is not a defect by itself. `new Wallet()` on a struct that declares only
  `Wallet(Money)` binds to the compiler-generated parameterless constructor, `M:Ns.Type.#ctor` — a
  different symbol from the declared `#ctor(Args)`, and correctly absent from the graph. A reduced
  extension method once produced the same shape and *was* a bug, so the distinction is pinned by a
  test rather than assumed either way.
- Domain concepts have two producers: the heuristic type-name extractor (confidence 0.4, filling
  in symbols nothing else modelled) and the model's `Concept:` line. The heuristic still runs as a
  fallback, so the concept vocabulary is not uniformly model-derived.
- Citations are stored as written and not all of them join to a graph node: **94.3% resolve** on the
  LLM index here. The rest are overwhelmingly methods cited without their parameter list where
  overloads genuinely exist, so resolving them would mean guessing which overload was meant.
  `reparse-citations` corrects only the deterministic cases — a wrong `M:`/`T:`/`P:` prefix when
  exactly one node answers to the name.
- The incremental path re-walks changed files only; a symbol renamed or deleted there can leave
  incoming edges from untouched files stale. This is detected and reported, not silently ignored.
- MSBuild solution loading still dominates indexing time (≈4s of a ≈5s run on this repo), so
  incremental indexing saves far more in summarisation than in wall clock.
