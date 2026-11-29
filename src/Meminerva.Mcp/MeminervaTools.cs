using System.ComponentModel;
using System.Text;
using Meminerva.Core.Model;
using Meminerva.Memory;
using Meminerva.Query;
using ModelContextProtocol.Server;

namespace Meminerva.Mcp;

/// <summary>
/// The query surface exposed to coding agents. Tools map onto <see cref="MemoryQueryEngine"/>:
/// structured traversal for impact questions, semantic recall for "where is X" questions.
/// Symbol ids are always echoed so the model can chain calls.
/// </summary>
[McpServerToolType]
public sealed class MeminervaTools
{
    private readonly MeminervaIndex _index;

    public MeminervaTools(MeminervaIndex index) => _index = index;

    [McpServerTool(Name = "meminerva_find_symbol")]
    [Description("Resolve a fuzzy name (type, method, property, namespace) to symbol ids in the indexed C# codebase. " +
                 "Start here when you do not know the exact symbol id that other tools require.")]
    public string FindSymbol(
        [Description("Name or partial name to look for, e.g. 'PlaceOrder' or 'IPaymentGateway'.")] string query,
        [Description("Maximum results to return.")] int limit = 10)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        var hits = engine.FindSymbol(query, Math.Clamp(limit, 1, 50));
        if (hits.Count == 0) return $"No symbol matched '{query}'.";

        var sb = new StringBuilder($"Symbols matching '{query}':");
        foreach (var hit in hits)
            sb.Append('\n').Append($"  {hit.Score:F2}  {hit.Node.Kind}  {hit.Node.FullName}  [{hit.Node.Id}]");
        return sb.ToString();
    }

    [McpServerTool(Name = "meminerva_get_callers")]
    [Description("Symbols that call the given symbol (its dependents). Use this for impact analysis: " +
                 "'what breaks if I change this?'. Pass an exact symbol id.")]
    public string GetCallers(
        [Description("Symbol to inspect: a plain name (\"PlaceOrder\"), a name qualified by its declaring type (\"OrderService.PlaceOrder\"), or an exact id. A name matching several symbols is reported with the candidates rather than guessed at.")] string symbolId,
        [Description("How many call levels to walk (1 = direct callers).")] int depth = 1)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        if (!TryResolve(engine, symbolId, out var node, out var why)) return why;
        return Render("callers of", node.FullName, engine.GetCallers(node.Id, Math.Clamp(depth, 1, 5)));
    }

    [McpServerTool(Name = "meminerva_get_callees")]
    [Description("Symbols that the given symbol calls. Use this to see what an implementation depends on. " +
                 "Pass an exact symbol id.")]
    public string GetCallees(
        [Description("Symbol to inspect: a plain name (\"PlaceOrder\"), a name qualified by its declaring type (\"OrderService.PlaceOrder\"), or an exact id. A name matching several symbols is reported with the candidates rather than guessed at.")] string symbolId,
        [Description("How many call levels to walk (1 = direct callees).")] int depth = 1)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        if (!TryResolve(engine, symbolId, out var node, out var why)) return why;
        return Render("callees of", node.FullName, engine.GetCallees(node.Id, Math.Clamp(depth, 1, 5)));
    }

    [McpServerTool(Name = "meminerva_get_subgraph_between")]
    [Description("The whole subgraph between two symbols: every symbol on some path from one to the other, " +
                 "with its role (Start/End/Intermediary) and the edges among them. Answers 'how does A reach " +
                 "B, and through what?'. Returns no nodes when nothing connects them.")]
    public string GetSubgraphBetween(
        [Description("Symbol to walk from. A plain name ('PlaceOrder'), a name qualified by its declaring type " +
                     "('OrderService.PlaceOrder'), or an exact id. A name matching several symbols is reported " +
                     "with the candidates rather than guessed at.")] string fromSymbol,
        [Description("Symbol to walk towards. Same forms as fromSymbol.")] string toSymbol,
        [Description("Comma-separated edge kinds to walk, or 'all'. Defaults to 'calls', which is the " +
                     "A calls C calls B question. Add 'contains' to start from a type instead of a method.")] string edgeKinds = "calls",
        [Description("Hop cap. 0 means unbounded, which returns the entire subgraph.")] int maxHops = 0)
    {
        if (!TryEngine(out var engine, out var error)) return error;

        var from = engine.ResolveSymbol(fromSymbol);
        if (!from.IsResolved) return DescribeResolution(from, "fromSymbol");
        var to = engine.ResolveSymbol(toSymbol);
        if (!to.IsResolved) return DescribeResolution(to, "toSymbol");

        var kinds = new List<EdgeKind>();
        foreach (var raw in edgeKinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Equals("all", StringComparison.OrdinalIgnoreCase)) { kinds.AddRange(Enum.GetValues<EdgeKind>()); continue; }
            if (!Enum.TryParse<EdgeKind>(raw, ignoreCase: true, out var parsed))
                return $"Unknown edge kind '{raw}'. Known kinds: {string.Join(", ", Enum.GetNames<EdgeKind>())}, or 'all'.";
            kinds.Add(parsed);
        }

        var subgraph = engine.GetSubgraphBetween(from.Node!.Id, to.Node!.Id, kinds.Count > 0 ? kinds : null, maxHops);
        var walked = string.Join(", ", subgraph.Kinds).ToLowerInvariant();

        if (!subgraph.HasPath)
            return $"No path from {from.Node.FullName} to {to.Node.FullName} over {walked}. Nothing connects them " +
                   "in that direction - try the other order, or edgeKinds='all'.";

        var sb = new StringBuilder($"{subgraph.Nodes.Count} node{(subgraph.Nodes.Count == 1 ? "" : "s")} and " +
                                   $"{subgraph.Edges.Count} edge{(subgraph.Edges.Count == 1 ? "" : "s")} between " +
                                   $"{from.Node.FullName} and {to.Node.FullName} (walked {walked}):");
        foreach (var node in subgraph.Nodes)
            sb.Append('\n').Append($"  {subgraph.RoleOf(node.Id)}  {node.Kind}  {node.FullName}  [{node.Id}]");
        if (subgraph.Edges.Count > 0)
        {
            sb.Append('\n').Append("Edges:");
            foreach (var edge in subgraph.Edges)
                sb.Append('\n').Append($"  {engine.Graph.Node(edge.SourceId)?.FullName ?? edge.SourceId} -> " +
                                        $"{engine.Graph.Node(edge.TargetId)?.FullName ?? edge.TargetId} ({edge.Kind})");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "meminerva_get_implementations")]
    [Description("Types that implement the given interface, or members that override the given virtual/abstract member.")]
    public string GetImplementations(
        [Description("Symbol to inspect: a plain name (\"PlaceOrder\"), a name qualified by its declaring type (\"OrderService.PlaceOrder\"), or an exact id. A name matching several symbols is reported with the candidates rather than guessed at.")] string symbolId)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        if (!TryResolve(engine, symbolId, out var node, out var why)) return why;
        return Render("implementations of", node.FullName, engine.GetImplementations(node.Id));
    }

    [McpServerTool(Name = "meminerva_get_usage")]
    [Description("Every indexed reference to a symbol: call sites, type usages and return positions. " +
                 "Broader than meminerva_get_callers.")]
    public string GetUsage(
        [Description("Symbol to inspect: a plain name (\"PlaceOrder\"), a name qualified by its declaring type (\"OrderService.PlaceOrder\"), or an exact id. A name matching several symbols is reported with the candidates rather than guessed at.")] string symbolId)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        if (!TryResolve(engine, symbolId, out var node, out var why)) return why;
        return Render("usages of", node.FullName, engine.GetUsage(node.Id));
    }

    [McpServerTool(Name = "meminerva_get_members")]
    [Description("Members (methods, properties, fields, events) declared by a type.")]
    public string GetMembers(
        [Description("Symbol to inspect: a plain name (\"PlaceOrder\"), a name qualified by its declaring type (\"OrderService.PlaceOrder\"), or an exact id. A name matching several symbols is reported with the candidates rather than guessed at.")] string typeId)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        if (!TryResolve(engine, typeId, out var node, out var why)) return why;
        return Render("members of", node.FullName, engine.GetMembers(node.Id));
    }

    [McpServerTool(Name = "meminerva_get_neighborhood")]
    [Description("Structural context of a symbol plus its generated summaries (technical, implementation, domain, role). " +
                 "Use this to understand what a symbol does AND how it fits into the codebase.")]
    public string GetNeighborhood(
        [Description("Symbol to inspect: a plain name (\"PlaceOrder\"), a name qualified by its declaring type (\"OrderService.PlaceOrder\"), or an exact id. A name matching several symbols is reported with the candidates rather than guessed at.")] string symbolId,
        [Description("How many call levels around the symbol to include.")] int hops = 1)
    {
        if (!TryEngine(out var engine, out var error)) return error;
        if (!TryResolve(engine, symbolId, out var node, out var why)) return why;
        var ctx = new NeighborhoodBuilder(engine.Graph).Build(node.Id, Math.Clamp(hops, 1, 3));
        var sb = new StringBuilder();

        sb.Append($"Target: {ctx.Target.Kind} {ctx.Target.FullName} [{ctx.Target.Id}]");
        if (ctx.Target.Signature is not null) sb.Append('\n').Append($"Signature: {ctx.Target.Signature}");
        if (ctx.DeclaringType is not null) sb.Append('\n').Append($"Declared on: {ctx.DeclaringType.Name} [{ctx.DeclaringType.Id}]");
        if (ctx.Documentation is not null) sb.Append('\n').Append($"XML doc: {ctx.Documentation}");

        AppendSummaries(sb, engine.Graph, node.Id);

        AppendList(sb, "Called by", ctx.Callers);
        AppendList(sb, "Calls", ctx.Callees);
        AppendList(sb, "Related types", ctx.BaseTypes);
        AppendList(sb, "Namespace peers", ctx.NamespacePeers.Take(10).ToList());

        if (!string.IsNullOrWhiteSpace(ctx.SourceExcerpt))
            sb.Append("\n\nSource:\n").Append(ctx.SourceExcerpt);

        return sb.ToString();
    }

    [McpServerTool(Name = "meminerva_recall")]
    [Description("Semantic + graph retrieval across the whole codebase. Use for open questions such as " +
                 "'how does authentication work' or 'where is pricing calculated'. Returns the best-matching " +
                 "generated summaries plus the symbols and call graph around them.")]
    public async Task<string> Recall(
        [Description("The natural-language question.")] string question,
        [Description("How many graph hops to expand from the best matches.")] int hops = 1,
        [Description("Maximum summaries and seeds to return.")] int limit = 5)
    {
        if (!TryEngine(out var engine, out var error)) return error;

        var result = await engine.QueryAsync(question, Math.Clamp(hops, 1, 3), Math.Clamp(limit, 1, 20));

        var sb = new StringBuilder($"Question: {question}");

        if (result.Summaries.Count == 0)
            sb.Append("\n\nNo summaries matched. If the index has no summaries yet, run 'meminerva summarize'.");
        else
        {
            sb.Append("\n\nBest matching summaries:");
            foreach (var hit in result.Summaries)
                sb.Append('\n').Append($"  {hit.Score:F2}  [{hit.Summary.Layer}]  {hit.Summary.OwnerId}")
                  .Append('\n').Append($"      {Trim(hit.Summary.Text, 300)}");
        }

        if (result.Seeds.Count > 0)
        {
            sb.Append("\n\nMatching symbols:");
            foreach (var seed in result.Seeds)
                sb.Append('\n').Append($"  {seed.Node.Kind}  {seed.Node.FullName}  [{seed.Node.Id}]");
        }

        if (result.Neighborhood.Count > 0)
        {
            sb.Append($"\n\nConnected symbols ({result.Neighborhood.Count}):");
            foreach (var node in result.Neighborhood.Take(30))
                sb.Append('\n').Append($"  {node.Kind}  {node.FullName}  [{node.Id}]");
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "meminerva_list_concepts")]
    [Description("Domain concepts extracted from the codebase and the types that implement them. " +
                 "Useful for mapping business vocabulary onto code.")]
    public string ListConcepts(
        [Description("Filter concepts by substring (case-insensitive). Empty lists all.")] string filter = "")
    {
        if (!TryEngine(out var engine, out var error)) return error;
        var concepts = engine.Graph.Concepts.Values
            .Where(c => string.IsNullOrWhiteSpace(filter) || c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Name)
            .ToList();

        if (concepts.Count == 0) return "No domain concepts found. Run 'meminerva summarize' to extract them.";

        var sb = new StringBuilder($"Domain concepts ({concepts.Count}):");
        foreach (var concept in concepts)
            sb.Append('\n').Append($"  {concept.Name}: {concept.Definition}");
        return sb.ToString();
    }

    [McpServerTool(Name = "meminerva_graph_stats")]
    [Description("Statistics about the current index: node/edge/summary counts and whether semantic search is available.")]
    public string GraphStats()
    {
        var sb = new StringBuilder();
        if (_index.Graph is null) return _index.Status;

        var graph = _index.Graph;
        sb.Append($"Root: {graph.Root}")
          .Append('\n').Append($"Indexed at: {graph.IndexedAt:u}")
          .Append('\n').Append($"Nodes: {graph.Nodes.Count}  Edges: {graph.Edges.Count}  " +
                               $"Summaries: {graph.Summaries.Count}  Concepts: {graph.Concepts.Count}")
          .Append('\n').Append(_index.Status);
        if (graph.Diagnostics.Count > 0)
        {
            sb.Append('\n').Append($"Index warnings ({graph.Diagnostics.Count}):");
            foreach (var diagnostic in graph.Diagnostics.Take(5))
                sb.Append('\n').Append($"  ! {diagnostic}");
        }
        return sb.ToString();
    }

    private bool TryEngine(out MemoryQueryEngine engine, out string error)
    {
        var resolved = _index.Engine;
        if (resolved is null)
        {
            engine = null!;
            error = _index.Status;
            return false;
        }
        engine = resolved;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Explain a reference that did not resolve. Naming every candidate is the point: the caller must be able to
    /// fix it without another round trip, and must never be handed a silent guess between two symbols.
    /// </summary>
    /// <summary>
    /// Resolve a symbol argument, or hand back the reason it did not resolve. Every tool that takes a symbol
    /// goes through here so the contract is one contract: names are accepted, ids still work, and a name that
    /// matches several symbols is reported instead of guessed between.
    /// </summary>
    private static bool TryResolve(MemoryQueryEngine engine, string reference, out GraphNode node, out string error)
    {
        var resolution = engine.ResolveSymbol(reference);
        node = resolution.Node!;
        error = resolution.IsResolved ? string.Empty : DescribeResolution(resolution, "symbol");
        return resolution.IsResolved;
    }

    private static string DescribeResolution(SymbolResolution resolution, string which) =>
        resolution.IsAmbiguous
            ? $"'{resolution.Reference}' ({which}) matches {resolution.Candidates.Count} symbols. Give more of " +
              $"the name, or pass one of these ids:\n{resolution.CandidateList()}"
            : $"No symbol matches '{resolution.Reference}' ({which}). Use meminerva_find_symbol to look it up.";

    private static string Render(string what, string symbolId, IReadOnlyList<GraphNode> nodes)
    {
        if (nodes.Count == 0) return $"No {what} {symbolId} found.";
        var sb = new StringBuilder($"{nodes.Count} {what} {symbolId}:");
        foreach (var node in nodes)
            sb.Append('\n').Append($"  {node.Kind}  {node.FullName}  [{node.Id}]");
        return sb.ToString();
    }

    private static void AppendList(StringBuilder sb, string label, IReadOnlyList<GraphNode> nodes)
    {
        if (nodes.Count == 0) return;
        sb.Append('\n').Append($"{label}: ");
        sb.Append(string.Join(", ", nodes.Select(n => $"{n.Name} [{n.Id}]")));
    }

    private static void AppendSummaries(StringBuilder sb, CodeGraph graph, string ownerId)
    {
        var summaries = graph.SummariesOf(ownerId).OrderBy(s => s.Layer).ToList();
        if (summaries.Count == 0) return;
        sb.Append("\n\nSummaries:");
        foreach (var summary in summaries)
            sb.Append('\n').Append($"  [{summary.Layer}] {summary.Text}");
    }

    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..max] + "...";
}
