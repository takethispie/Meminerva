using System.Text;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>
/// A no-dependency summarizer that derives descriptions from the extracted graph facts.
/// It is deliberately honest: low confidence, deterministic, and always available so the
/// whole pipeline runs with no API keys. Replace with <see cref="LlmSummarizer"/> in prod.
/// </summary>
public sealed class DeterministicSummarizer : ISummarizer
{
    public string Name => "deterministic";

    public Task<SummaryResult> SummarizeAsync(SummaryRequest request, CancellationToken ct = default)
    {
        var ctx = request.Context;
        var sb = new StringBuilder();
        switch (request.Layer)
        {
            case SummaryLayer.Technical: BuildTechnical(sb, ctx); break;
            case SummaryLayer.Implementation: BuildImplementation(sb, ctx); break;
            case SummaryLayer.Domain: BuildDomain(sb, ctx); break;
            case SummaryLayer.Role: BuildRole(sb, ctx); break;
        }

        var cited = new List<string>();
        if (ctx.DeclaringType is not null) cited.Add(ctx.DeclaringType.Id);
        cited.AddRange(ctx.Callees.Take(10).Select(c => c.Id));
        cited.AddRange(ctx.Callers.Take(10).Select(c => c.Id));

        return Task.FromResult(new SummaryResult
        {
            Text = sb.ToString().Trim(),
            Confidence = 0.4,
            CitedSymbols = cited,
            ConceptName = request.Layer == SummaryLayer.Domain ? DomainConceptExtractor.InferConceptName(ctx) : null,
        });
    }

    private static void BuildTechnical(StringBuilder sb, NeighborhoodContext ctx)
    {
        var t = ctx.Target;
        sb.Append($"Signature: {t.Signature ?? t.FullName}.");
        if (t.GetMeta("isAsync") == "True") sb.Append(" Asynchronous.");
        if (t.GetMeta("isStatic") == "True") sb.Append(" Static.");
        if (t.GetMeta("isAbstract") == "True") sb.Append(" Abstract.");
        if (t.GetMeta("returnsVoid") == "True") sb.Append(" Returns nothing.");
        if (!string.IsNullOrWhiteSpace(t.Documentation)) sb.Append($" Documented: {t.Documentation}");
    }

    private static void BuildImplementation(StringBuilder sb, NeighborhoodContext ctx)
    {
        var callees = ctx.Callees.Select(c => c.Name).Distinct().ToList();
        sb.Append(callees.Count == 0
            ? "Performs no calls to indexed code (leaf or pure data member)."
            : $"Calls: {string.Join(", ", callees.Take(12))}.");
        var types = ctx.Callees
            .Where(c => c.DeclaringTypeId is not null)
            .Select(c => c.DeclaringTypeId!)
            .Distinct().Count();
        if (types > 0) sb.Append($" Interacts with {types} type(s).");

        // Only non-constant fields/properties/events of the declaring type count as this
        // member's own state; enum constants and members reached through a parameter do not.
        var dataMembers = ctx.References
            .Where(r => r.GetMeta("memberKind") is "Field" or "Property" or "Event")
            .Where(r => r.GetMeta("isConst") != "True" && r.GetMeta("isEnumMember") != "True")
            .ToList();

        var state = dataMembers
            .Where(r => r.DeclaringTypeId is not null && r.DeclaringTypeId == ctx.Target.DeclaringTypeId)
            .Select(r => r.Name).Distinct().Take(8).ToList();
        if (state.Count > 0) sb.Append($" Touches state: {string.Join(", ", state)}.");

        var externalReads = dataMembers
            .Where(r => r.DeclaringTypeId is null || r.DeclaringTypeId != ctx.Target.DeclaringTypeId)
            .Select(r => r.Name).Distinct().Take(8).ToList();
        if (externalReads.Count > 0) sb.Append($" Also reads: {string.Join(", ", externalReads)}.");

        var methodGroups = ctx.References
            .Where(r => r.GetMeta("memberKind") == "Method")
            .Select(r => r.Name).Distinct().Take(6).ToList();
        if (methodGroups.Count > 0) sb.Append($" References methods: {string.Join(", ", methodGroups)}.");
    }

    private static void BuildDomain(StringBuilder sb, NeighborhoodContext ctx)
    {
        var t = ctx.Target;
        var ns = t.Namespace ?? "(global)";
        // A member is named by its declaring type; a type is named by itself.
        var owner = t.Kind == NodeKind.Member ? ctx.DeclaringType?.Name ?? ns : t.Name;

        // Lead with the qualified name: otherwise every member of a type produces identical
        // text, and rolling those up just concatenates duplicates.
        sb.Append(t.Kind == NodeKind.Member ? $"{owner}.{t.Name}" : owner);
        sb.Append($" ({ns}).");

        var concept = DomainConceptExtractor.InferConceptName(ctx);
        sb.Append($" Domain concept: {concept}.");

        if (!string.IsNullOrWhiteSpace(t.Documentation)) sb.Append($" Documented as: {t.Documentation}");

        var callees = ctx.Callees.Select(c => c.Name).Distinct().Take(6).ToList();
        if (callees.Count > 0) sb.Append($" Works via: {string.Join(", ", callees)}.");

        var callers = ctx.Callers.Select(c => c.Name).Distinct().Take(6).ToList();
        if (callers.Count > 0) sb.Append($" Reached from: {string.Join(", ", callers)}.");

        var usedBy = ctx.ReferencedBy.Select(r => r.Name).Distinct().Take(6).ToList();
        if (usedBy.Count > 0) sb.Append($" Used by: {string.Join(", ", usedBy)}.");

        if (ctx.BaseTypes.Count > 0)
            sb.Append($" Related types: {string.Join(", ", ctx.BaseTypes.Select(b => b.Name).Take(6))}.");
    }

    private static void BuildRole(StringBuilder sb, NeighborhoodContext ctx)
    {
        var name = ctx.Target.Name;
        var roles = new List<string>();
        if (name.EndsWith("Async", StringComparison.Ordinal)) roles.Add("asynchronous operation");
        if (name.Contains("Handler", StringComparison.Ordinal)) roles.Add("event/command handler");
        if (name.Contains("Controller", StringComparison.Ordinal)) roles.Add("entry point (controller)");
        if (name.Contains("Repository", StringComparison.Ordinal)) roles.Add("data access");
        if (name.Contains("Validator", StringComparison.Ordinal)) roles.Add("validation boundary");
        if (name.Contains("Factory", StringComparison.Ordinal)) roles.Add("construction");
        if (name.Contains("Service", StringComparison.Ordinal)) roles.Add("service/orchestration");
        if (name.StartsWith("Get", StringComparison.Ordinal) || name.StartsWith("Find", StringComparison.Ordinal)) roles.Add("read/query");
        if (name.StartsWith("Save", StringComparison.Ordinal) || name.StartsWith("Update", StringComparison.Ordinal)) roles.Add("write/mutation");
        sb.Append(roles.Count == 0 ? "General-purpose member." : "Roles: " + string.Join(", ", roles.Distinct()) + ".");
    }
}
