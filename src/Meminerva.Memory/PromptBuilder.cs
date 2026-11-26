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
        "Never invent behavior that is not supported by the provided code or neighborhood. " +
        "If evidence is insufficient, say so explicitly.";

    /// <summary>
    /// Every layer instruction ends with this. A citation rule stated only in the system prompt as
    /// prose gets ignored - field evidence showed 451 of 491 uncited summaries had ids available in
    /// the prompt. An explicit "end with this line" directive is obeyed, which the Domain layer's
    /// 'Concept:' line already demonstrated, so citations are asked for the same way.
    /// </summary>
    private const string EvidenceRule =
        "End your answer with a line 'Evidence: [id], [id]' listing the id of every symbol you relied " +
        "on, each in square brackets. If you relied on nothing beyond the target itself, use the " +
        "target's own id.";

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
            "Describe the signature: inputs, outputs, throw/void behavior, and modifiers. Keep it factual. " + EvidenceRule,
        SummaryLayer.Implementation =>
            "Describe HOW it works: the algorithm, the calls it makes, and its dependencies. Do not describe business intent. " + EvidenceRule,
        SummaryLayer.Domain =>
            "Describe WHAT business capability or domain concept this represents, using the neighborhood. " +
            "Finish with these two lines, in this order:" + Environment.NewLine +
            "Evidence: [id], [id]" + Environment.NewLine +
            "Concept: <name>" + Environment.NewLine +
            "Evidence lists, in square brackets, the id of every symbol you relied on - use the target's " +
            "own id if you relied on nothing else. Concept names the domain concept.",
        SummaryLayer.Role =>
            "Classify its cross-cutting role (e.g. entry point, data access, validation, orchestration, construction) with justification. " + EvidenceRule,
        _ => "Summarize the symbol. " + EvidenceRule,
    };

    /// <summary>
    /// Reads a labelled closing line, tolerating the shapes models actually emit. Measured: the same
    /// model served by a different runtime wrote the markdown-emphasised form
    /// (<c>**Evidence:**</c>) with the value on the following line, and a strict
    /// <c>^Evidence:</c> match found nothing - so citations survived only via the fallback scan and
    /// the Concept line was lost entirely.
    /// </summary>
    private static readonly char[] Decoration = { ' ', '\t', '*', '#', '>', '-', '_', '`', '~' };

    public static string? LabelledValue(string text, string label)
    {
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var inline = AfterLabel(lines[i], label);
            if (inline is null) continue;
            if (inline.Length > 0) return inline;

            // Marker alone on its line: the value is the next line that has anything on it.
            for (int j = i + 1; j < lines.Length; j++)
            {
                var next = lines[j].Trim().Trim('*', '_', '`', '~').Trim();
                if (next.Length > 0) return next;
            }
            return null;
        }
        return null;
    }

    /// <summary>
    /// What follows <paramref name="label"/> and its colon, or null if the line is not that label.
    /// Decoration is stripped only around the label: removing '-' or '_' everywhere would corrupt
    /// values that legitimately contain them, such as <c>_graph</c> or "Age-Related Policy".
    /// </summary>
    private static string? AfterLabel(string line, string label)
    {
        var clean = line.TrimStart(Decoration);
        if (!clean.StartsWith(label, StringComparison.OrdinalIgnoreCase)) return null;

        var rest = clean[label.Length..].TrimStart(Decoration).TrimStart('*', '`', '~', '_').TrimStart();
        if (rest.Length == 0 || rest[0] != ':') return null;

        return rest[1..].Trim().Trim('*', '_', '`', '~').Trim();
    }

    /// <summary>
    /// Ids the model said it relied on. The dedicated 'Evidence:' line is authoritative when it is
    /// present and usable; the broad bracket scan stays as a fallback for responses that only cite
    /// inline, so nothing that used to be captured is lost.
    /// </summary>
    private static readonly Regex IdShape = new(@"^[A-Za-z]{1,3}:[\w.`<>,\[\]() ]+$", RegexOptions.Compiled);

    public static List<string> ExtractCitations(string text)
    {
        var evidence = LabelledValue(text, "Evidence");
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            var line = evidence;

            var bracketed = Ids(line);
            if (bracketed.Count > 0) return bracketed;

            // The model often writes the line without the brackets it was asked for. These are
            // plainly ids, so accept them - discarding them loses evidence we already paid for.
            var bare = SplitTopLevel(line)
                .Select(part => part.Trim().Trim('[', ']').Trim())
                .Where(part => part.Length > 0 && IdShape.IsMatch(part))
                .Distinct()
                .ToList();
            if (bare.Count > 0) return bare;
        }

        return Ids(text);
    }

    /// <summary>
    /// Splits a comma-separated id list without breaking an id that carries its own parameter list,
    /// such as M:X.Y(System.String, System.Int32) - splitting naively there yields two half-ids.
    /// </summary>
    private static IEnumerable<string> SplitTopLevel(string text)
    {
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(': depth++; break;
                case ')': depth = Math.Max(0, depth - 1); break;
                case ',':
                case ';':
                    if (depth == 0) { yield return text[start..i]; start = i + 1; }
                    break;
            }
        }
        yield return text[start..];
    }

    private static List<string> Ids(string text) =>
        Citation.Matches(text)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(id => id.Length > 0)
            .Distinct()
            .ToList();
}
