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
| `Meminerva.Tests` | xUnit: 62 tests — indexer, query, retrieval, summarization, providers, store, incremental |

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

That last point is what keeps this affordable and correct at repo scale.

---

## Domain concepts

`DomainConceptExtractor` turns type names into queryable domain concept nodes
(`OrderService` → concept **Order**) and links members to them, so the domain vocabulary
becomes part of the graph. The shipped extractor is a **heuristic** (provenance =
`Heuristic`, confidence 0.4). For real domain modeling, wire the LLM summarizer's
`ConceptName` output into concept creation — the interface is already there.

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

# 3. Ask questions
dotnet run --project src/Meminerva.Cli -- query "how does the pipeline decide what to regenerate"
dotnet run --project src/Meminerva.Cli -- callers M:Meminerva.Memory.SummaryPipeline.RunAsync
dotnet run --project src/Meminerva.Cli -- concepts
```

Artifacts land in `.meminerva/` (`graph.json`, `embeddings.json`, `files.json`). Use
`--out <dir>` to change that. `summarize --force` regenerates everything ignoring hashes.

### Commands

```
meminerva index <path> [--incremental]  Index a .sln/.csproj into the graph
meminerva summarize [--force] [--llm]   Summaries + domain concepts + embeddings
meminerva citations [--prompt-version V]  Grounding coverage: how many summaries cite evidence
meminerva reparse-citations            Re-derive citations from stored text (no model calls)
meminerva query "<question>"            Semantic + graph retrieval
meminerva find <name>                   Fuzzy symbol lookup
meminerva callers <symbolId>            Who calls this
meminerva callees <symbolId>            What this calls
meminerva neighborhood <symbolId>       Structural context of a symbol
meminerva concepts                      List extracted domain concepts
meminerva stats                         Graph statistics
```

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

`PromptBuilder` produces the grounded prompt; `LlmSummarizer` parses citations and the
`Concept:` line. The LLM path is verified offline in tests with a stub `IChatClient` and a
fake `HttpMessageHandler`, so no network or key is needed to run CI.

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

## Storage options

| Store | Use |
|---|---|
| `JsonGraphStore` | default; whole graph as one JSON document |
| `SqliteGraphStore` | real tables (`nodes`, `edges`, `summaries`, `concepts`) with indexes |
| `InMemoryGraphStore` | tests / one-shot runs |

`SqliteGraphStore` is a drop-in `IGraphStore` for larger graphs and lets a database do the
querying/joining. Both are exercised by the same round-trip tests.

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

Tools (ids are always echoed so the model can chain calls):

| Tool | Use |
|---|---|
| `meminerva_find_symbol` | resolve a fuzzy name to symbol ids — start here |
| `meminerva_get_callers` / `_callees` | dependents / dependencies (impact analysis) |
| `meminerva_get_implementations` | implementers of an interface, overriders of a member |
| `meminerva_get_usage` | every indexed reference |
| `meminerva_get_members` | members of a type |
| `meminerva_get_neighborhood` | structure **plus** generated summaries for a symbol |
| `meminerva_recall` | semantic + graph retrieval for open questions |
| `meminerva_list_concepts` | extracted domain concepts |
| `meminerva_graph_stats` | index statistics |

A missing index is reported as an actionable message from the tool, not a server crash.

> Embeddings are batched and reused. The `/embeddings` endpoint takes an array, so several
> summaries go per request, and each stored vector records a hash of the text it was built from.
> A re-run therefore re-embeds only what actually changed — editing one summary costs one call,
> and an unchanged index costs none. A batch the provider rejects (too many inputs, one input over
> a per-request limit) is **halved and retried** rather than lost, degrading to one call per text
> instead of failing 64 summaries at once.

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

## Continuous integration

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
- **LLM concept extraction**: feed the Domain summaries' `ConceptName` into
  `DomainConceptExtractor` to replace the name heuristic with real modeling.

---

## Known limitations (by design, for now)

- `Calls` covers invocation and object-creation sites; `References` covers field, property
  and event reads/writes plus method groups. References are recorded only for symbols that
  are themselves in the index, so framework members do not show up as usages.
- Edges to external/framework types point at ids with no node in the graph; queries skip
  them. Creating placeholder nodes for framework types is a deliberate non-goal so far.
- The domain concept extractor is heuristic, not semantic.
- The incremental path re-walks changed files only; a symbol renamed or deleted there can leave
  incoming edges from untouched files stale. This is detected and reported, not silently ignored.
- MSBuild solution loading still dominates indexing time (≈4s of a ≈5s run on this repo), so
  incremental indexing saves far more in summarisation than in wall clock.
