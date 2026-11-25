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
| `Meminerva.Storage` | Persistence: JSON graph store, in-memory store, vector store |
| `Meminerva.Memory` | Summarization pipeline, domain concepts, embeddings, prompt building |
| `Meminerva.Query` | `MemoryQueryEngine`: traversal + semantic retrieval + composite query |
| `Meminerva.Cli` | End-to-end command line: index → summarize → query |
| `Meminerva.Tests` | xUnit: indexer correctness, query traversal, summarization |

---

## The graph

**Nodes**: `Assembly`, `Project`, `Namespace`, `Type`, `Member`, `Parameter`,
`Attribute`, `DomainConcept`.

**Edges** (each tagged with `Provenance` = Compiler / Heuristic / Llm / Human, so ground
truth is never confused with inference):

| Edge | Meaning |
|---|---|
| `Contains` | structural nesting (project→namespace→type→member) |
| `Calls` | resolved invocation / object construction — the core usage edge |
| `Inherits`, `Implements`, `Overrides` | type hierarchy |
| `UsesType`, `ReturnsType`, `HasParameter` | signature & reference structure |
| `DecoratedWith` | attributes |
| `ImplementsConcept`, `InvokesConcept` | links to extracted domain concepts |

**Node identity** is the Roslyn documentation-comment id, e.g.
`M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)`. It encodes the signature and
survives recompilation, unlike file+line. Ids are the stable key for everything downstream.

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

Three rules make this trustworthy rather than plausible-sounding fiction:

1. **Grounding.** The summarizer receives compiler-extracted facts plus the symbol's
   *neighborhood* (callers, callees, peers, base types) — never the isolated body. A
   function's domain meaning usually lives in its neighbors, not its own source.
2. **Citation.** `PromptBuilder` requires the model to cite symbol ids and forbids inventing
   behavior; citations are stored on the `SummaryNode`.
3. **Invalidation.** Every summary records the owner's `SourceHash` and the
   `PromptVersion`. Source hashes fold in the call neighborhood, so changing a caller
   invalidates the callee's summary too. Re-runs only regenerate what changed.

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

# 2. Generate summaries + domain concepts + embeddings
dotnet run --project src/Meminerva.Cli -- summarize

# 3. Ask questions
dotnet run --project src/Meminerva.Cli -- query "how does the pipeline decide what to regenerate"
dotnet run --project src/Meminerva.Cli -- callers M:Meminerva.Memory.SummaryPipeline.RunAsync
dotnet run --project src/Meminerva.Cli -- concepts
```

Artifacts land in `.meminerva/` (`graph.json`, `embeddings.json`). Use `--out <dir>` to
change that. `summarize --force` regenerates everything ignoring hashes.

### Commands

```
meminerva index <path>            Index a .sln/.csproj into the graph
meminerva summarize [--force]     Summaries + domain concepts + embeddings
meminerva query "<question>"      Semantic + graph retrieval
meminerva find <name>             Fuzzy symbol lookup
meminerva callers <symbolId>      Who calls this
meminerva callees <symbolId>      What this calls
meminerva neighborhood <symbolId> Structural context of a symbol
meminerva concepts                List extracted domain concepts
meminerva stats                   Graph statistics
```

> On .NET 10, `dotnet new sln` emits `.slnx`; `MSBuildWorkspace` needs the classic `.sln`.
> This repo ships a `Meminerva.sln` for that reason (`dotnet new sln --format sln`).

---

## Wiring a real LLM summarizer

The default `DeterministicSummarizer` needs no API keys — it derives descriptions from
extracted facts, so the whole pipeline runs (and tests) offline. For production summaries,
supply any Microsoft.Extensions.AI `IChatClient`:

```csharp
IChatClient client = /* your provider: OpenAI, Azure OpenAI, Ollama, ... */;
var pipeline = new SummaryPipeline(graph, new LlmSummarizer(client, "gpt-4o"));
await pipeline.RunAsync();
```

`PromptBuilder` produces the grounded prompt; `LlmSummarizer` parses citations and the
`Concept:` line. Nothing else changes — the memory layer stays provider-agnostic.

Embeddings work the same way: replace `HashingEmbeddingProvider` with a provider backed by
MEAI's `IEmbeddingGenerator<string, Embedding<float>>`.

---

## Extending

- **Storage**: `IGraphStore` is pluggable. A Postgres/SQLite store with `nodes`/`edges`
  tables is the natural next step for large repos; swap `IGraphStore` and the query engine
  is unchanged. `Microsoft.Extensions.VectorData` slots into `VectorMemoryStore`'s place.
- **Incremental indexing**: the hashes and stable ids are already in place; re-resolving
  only changed documents is an optimization on top of `RoslynCodeIndexer`.
- **LLM concept extraction**: feed the Domain summaries' `ConceptName` into
  `DomainConceptExtractor` to replace the name heuristic with real modeling.

---

## Known limitations (by design, for now)

- Only `Calls` from invocation / object-creation sites are captured; member-access-only
  references (e.g. property reads) are not yet edges.
- Edges to external/framework types point at ids with no node in the graph; queries skip
  them. Creating placeholder nodes for framework types is a deliberate non-goal so far.
- The domain concept extractor is heuristic, not semantic.
- Storage is JSON; not yet a database. Fine for tens of thousands of nodes, not millions.
