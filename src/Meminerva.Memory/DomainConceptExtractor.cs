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

    /// <summary>Populate domain concepts and their edges for the whole graph. Idempotent.</summary>
    public static void Extract(CodeGraph graph)
    {
        // Reset prior concept state so repeated runs do not accumulate stale concepts.
        foreach (var id in graph.Concepts.Keys) graph.Nodes.Remove(id);
        graph.Concepts.Clear();
        graph.Edges.RemoveAll(e => e.Kind is EdgeKind.ImplementsConcept or EdgeKind.InvokesConcept);
        graph.RebuildIndexes();

        foreach (var type in graph.NodesOfKind(NodeKind.Type).ToList())
        {
            var basis = type.Name;
            // Drop the leading "I" on interfaces so IPaymentGateway -> PaymentGateway -> Payment.
            if (type.GetMeta("typeKind") == "Interface"
                && basis.Length > 2 && basis[0] == 'I' && char.IsUpper(basis[1]))
            {
                basis = basis[1..];
            }

            var name = StripSuffix(basis);
            if (name.Length < 2) continue;
            if (type.Name.StartsWith('<')) continue;

            var id = SymbolIds.Concept(name);
            if (!graph.Concepts.TryGetValue(id, out var concept))
            {
                concept = new DomainConcept { Id = id, Name = name };
                graph.Concepts[id] = concept;
                graph.AddNode(new GraphNode { Id = id, Kind = NodeKind.DomainConcept, Name = name, FullName = name });
            }

            graph.AddEdge(new GraphEdge
            {
                SourceId = type.Id,
                TargetId = id,
                Kind = EdgeKind.ImplementsConcept,
                Provenance = Provenance.Heuristic,
                Confidence = 0.4,
            });
        }

        // Link members to their declaring type's concept.
        foreach (var member in graph.NodesOfKind(NodeKind.Member).ToList())
        {
            if (member.DeclaringTypeId is null) continue;
            var typeConcept = graph.Outgoing(member.DeclaringTypeId, EdgeKind.ImplementsConcept).FirstOrDefault();
            if (typeConcept is null) continue;
            graph.AddEdge(new GraphEdge
            {
                SourceId = member.Id,
                TargetId = typeConcept.TargetId,
                Kind = EdgeKind.InvokesConcept,
                Provenance = Provenance.Heuristic,
                Confidence = 0.3,
            });
        }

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
