using System.Text.RegularExpressions;
using Meminerva.Core.Model;
using Meminerva.Core.Utilities;

namespace Meminerva.Memory;

/// <summary>
/// Heuristic domain-concept extraction: turns type names into queryable domain concepts
/// and links members to them. This is the deterministic starting point; swap in an LLM
/// extractor (see <see cref="LlmSummarizer"/>) for higher-fidelity domain modeling.
/// </summary>
public static class DomainConceptExtractor
{
    private static readonly string[] Suffixes =
    {
        "Service", "Repository", "Controller", "Handler", "Manager", "Provider", "Factory",
        "Validator", "Client", "Store", "Indexer", "Builder", "Processor", "Mapper", "Gateway",
        "Middleware", "Resolver", "Adapter", "Filter", "Extensions", "Helper", "Utils", "Context",
    };

    public static string StripSuffix(string name)
    {
        foreach (var suffix in Suffixes)
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
                return name[..^suffix.Length];
        }
        return name;
    }

    public static string InferConceptName(NeighborhoodContext ctx)
    {
        var basis = ctx.DeclaringType?.Name ?? ctx.Target.Name;
        var stripped = StripSuffix(basis);
        return stripped.Length >= 2 ? stripped : basis;
    }

    /// <summary>
    /// Rebuilds the heuristic concept pass. Concepts recorded by a summarizer (provenance
    /// Llm/Human) are preserved: a name heuristic must never overwrite real domain modelling.
    /// Idempotent.
    /// </summary>
    public static void Extract(CodeGraph graph)
    {
        // Reset only the previous heuristic pass.
        graph.Edges.RemoveAll(e =>
            (e.Kind is EdgeKind.ImplementsConcept or EdgeKind.InvokesConcept) && e.Provenance == Provenance.Heuristic);

        // Drop concepts nothing references any more.
        foreach (var orphan in graph.Concepts.Values
                     .Where(c => !graph.Edges.Any(e => e.TargetId == c.Id))
                     .Select(c => c.Id).ToList())
        {
            graph.Concepts.Remove(orphan);
            graph.Nodes.Remove(orphan);
        }
        graph.RebuildIndexes();

        // Recover concepts from summaries that were generated before concept recording existed
        // (or whose regeneration was skipped), so an existing index improves without a re-run.
        ExtractFromSummaries(graph);

        var heuristicOwners = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var type in graph.NodesOfKind(NodeKind.Type).ToList())
        {
            // A summarizer already modelled this type's concept; do not second-guess it.
            if (graph.Outgoing(type.Id).Any(e => e.Kind == EdgeKind.ImplementsConcept)) continue;

            var basis = type.Name;
            // Drop the leading "I" on interfaces so IPaymentGateway -> PaymentGateway -> Payment.
            if (type.GetMeta("typeKind") == "Interface"
                && basis.Length > 2 && basis[0] == 'I' && char.IsUpper(basis[1]))
            {
                basis = basis[1..];
            }

            var name = StripSuffix(basis);
            if (name.Length < 2 || type.Name.StartsWith('<')) continue;

            var id = SymbolIds.Concept(name);
            EnsureConcept(graph, id, name);

            graph.AddEdge(new GraphEdge
            {
                SourceId = type.Id,
                TargetId = id,
                Kind = EdgeKind.ImplementsConcept,
                Provenance = Provenance.Heuristic,
                Confidence = 0.4,
            });
            heuristicOwners[type.Id] = id;
        }

        // Link members to the concept of a heuristically modelled declaring type.
        foreach (var member in graph.NodesOfKind(NodeKind.Member).ToList())
        {
            if (member.DeclaringTypeId is null) continue;
            if (!heuristicOwners.TryGetValue(member.DeclaringTypeId, out var conceptId)) continue;

            graph.AddEdge(new GraphEdge
            {
                SourceId = member.Id,
                TargetId = conceptId,
                Kind = EdgeKind.InvokesConcept,
                Provenance = Provenance.Heuristic,
                Confidence = 0.3,
            });
        }

        RefreshDefinitions(graph);
    }

    /// <summary>
    /// Records a concept produced by a summarizer. Without this the LLM's domain modelling is
    /// parsed and then discarded, leaving only the name heuristic.
    /// </summary>
    public static void Record(CodeGraph graph, GraphNode owner, string conceptName, Provenance provenance, double confidence)
    {
        var name = conceptName.Trim().TrimEnd('.');
        if (name.Length < 2 || name.Length > 60) return;

        var id = SymbolIds.Concept(name);
        EnsureConcept(graph, id, name);

        graph.AddEdge(new GraphEdge
        {
            SourceId = owner.Id,
            TargetId = id,
            Kind = owner.Kind == NodeKind.Type ? EdgeKind.ImplementsConcept : EdgeKind.InvokesConcept,
            Provenance = provenance,
            Confidence = confidence,
        });

        RefreshDefinitions(graph);
    }

    // Only the LLM prompt asks for a bare "Concept: <name>" line, so matching it here cannot
    // be confused with the deterministic text's embedded "Domain concept: X".
    private static readonly Regex ConceptLine = new(
        @"^\s*Concept:\s*(?<name>.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static void ExtractFromSummaries(CodeGraph graph)
    {
        foreach (var summary in graph.Summaries.Values.Where(s => s.Layer == SummaryLayer.Domain))
        {
            var owner = graph.Node(summary.OwnerId);
            if (owner is null) continue;

            foreach (Match match in ConceptLine.Matches(summary.Text))
                Record(graph, owner, match.Groups["name"].Value, Provenance.Llm, summary.Confidence);
        }
    }

    private static void EnsureConcept(CodeGraph graph, string id, string name)
    {
        if (graph.Concepts.ContainsKey(id)) return;
        graph.Concepts[id] = new DomainConcept { Id = id, Name = name };
        graph.AddNode(new GraphNode { Id = id, Kind = NodeKind.DomainConcept, Name = name, FullName = name });
    }

    private static void RefreshDefinitions(CodeGraph graph)
    {
        foreach (var concept in graph.Concepts.Values)
        {
            var implementers = graph.Incoming(concept.Id, EdgeKind.ImplementsConcept)
                .Select(e => graph.Node(e.SourceId))
                .Where(n => n is not null).Select(n => n!.Name)
                .Distinct().Take(12).ToList();
            concept.Definition = implementers.Count == 0
                ? "No implementing types."
                : "Implemented by: " + string.Join(", ", implementers);
        }
    }
}
