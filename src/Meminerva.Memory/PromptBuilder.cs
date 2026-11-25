using System.Text;
using System.Text.RegularExpressions;
using Meminerva.Core.Model;

namespace Meminerva.Memory;

/// <summary>
/// Builds grounded LLM prompts. The model receives extracted facts plus the structural
/// neighborhood and is required to cite symbol ids; it is never asked to guess structure.
/// </summary>
public static class PromptBuilder
{
    private static readonly Regex Citation = new(@"\[([^\]]+)\]", RegexOptions.Compiled);

    public const string System =
        "You are a senior C# engineer building a memory layer for a codebase. " +
        "You will be given compiler-extracted facts and the symbol's neighborhood. " +
        "Produce a precise description for the requested layer. " +
        "Cite the id of every symbol you rely on in square brackets, e.g. [M:Ns.Type.Method]. " +
        "Never invent behavior that is not supported by the provided code or neighborhood. " +
        "If evidence is insufficient, say so explicitly.";

    public static string Build(SummaryRequest request)
    {
        var ctx = request.Context;
        var t = ctx.Target;
        var sb = new StringBuilder();

        sb.AppendLine($"# Task: {request.Layer} summary");
        sb.AppendLine(LayerInstruction(request.Layer));
        sb.AppendLine();

        sb.AppendLine("## Target");
        sb.AppendLine($"id: {t.Id}");
        sb.AppendLine($"kind: {t.Kind}");
        sb.AppendLine($"full name: {t.FullName}");
        if (t.Signature is not null) sb.AppendLine($"signature: {t.Signature}");
        if (t.Namespace is not null) sb.AppendLine($"namespace: {t.Namespace}");
        foreach (var (k, v) in t.Metadata)
            if (k is not "excerpt" and not "bodyHash") sb.AppendLine($"{k}: {v}");
        if (!string.IsNullOrWhiteSpace(t.Documentation)) sb.AppendLine($"xml doc: {t.Documentation}");
        sb.AppendLine();

        if (ctx.DeclaringType is not null) sb.AppendLine($"Declaring type: {ctx.DeclaringType.Name} [{ctx.DeclaringType.Id}]");
        if (ctx.BaseTypes.Count > 0)
            sb.AppendLine("Related types: " + string.Join(", ", ctx.BaseTypes.Select(b => $"{b.Name} [{b.Id}]")));
        if (ctx.Callers.Count > 0)
            sb.AppendLine("Called by: " + string.Join(", ", ctx.Callers.Select(c => $"{c.Name} [{c.Id}]")));
        if (ctx.Callees.Count > 0)
            sb.AppendLine("Calls: " + string.Join(", ", ctx.Callees.Select(c => $"{c.Name} [{c.Id}]")));
        if (ctx.References.Count > 0)
            sb.AppendLine("Uses (fields/properties/methods): "
                + string.Join(", ", ctx.References.Select(r => $"{r.Name} [{r.Id}]")));
        if (ctx.ReferencedBy.Count > 0)
            sb.AppendLine("Used by: " + string.Join(", ", ctx.ReferencedBy.Select(r => $"{r.Name} [{r.Id}]")));
        if (ctx.Siblings.Count > 0)
            sb.AppendLine("Type peers: " + string.Join(", ", ctx.Siblings.Select(s => s.Name).Take(12)));
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(ctx.SourceExcerpt))
        {
            sb.AppendLine("## Source");
            sb.AppendLine("```csharp");
            sb.AppendLine(ctx.SourceExcerpt);
            sb.AppendLine("```");
        }

        return sb.ToString();
    }

    private static string LayerInstruction(SummaryLayer layer) => layer switch
    {
        SummaryLayer.Technical =>
            "Describe the signature: inputs, outputs, throw/void behavior, and modifiers. Keep it factual.",
        SummaryLayer.Implementation =>
            "Describe HOW it works: the algorithm, the calls it makes, and its dependencies. Do not describe business intent.",
        SummaryLayer.Domain =>
            "Describe WHAT business capability or domain concept this represents, using the neighborhood. " +
            "End with a single line 'Concept: <name>' naming the domain concept.",
        SummaryLayer.Role =>
            "Classify its cross-cutting role (e.g. entry point, data access, validation, orchestration, construction) with justification.",
        _ => "Summarize the symbol.",
    };

    public static List<string> ExtractCitations(string text) =>
        Citation.Matches(text).Select(m => m.Groups[1].Value.Trim()).Distinct().ToList();
}
