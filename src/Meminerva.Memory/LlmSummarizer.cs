using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Microsoft.Extensions.AI;

namespace Meminerva.Memory;

/// <summary>
/// Summarizer backed by any <see cref="IChatClient"/> (Microsoft.Extensions.AI).
/// Wire a provider client in from the host; the memory layer stays provider-agnostic.
/// </summary>
public sealed class LlmSummarizer : ISummarizer
{
    private readonly IChatClient _client;
    private readonly string _model;

    public LlmSummarizer(IChatClient client, string model = "chat")
    {
        _client = client;
        _model = model;
    }

    public string Name => $"llm:{_model}";

    public async Task<SummaryResult> SummarizeAsync(SummaryRequest request, CancellationToken ct = default)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, PromptBuilder.System),
            new(ChatRole.User, PromptBuilder.Build(request)),
        };

        var response = await _client.GetResponseAsync(messages, cancellationToken: ct).ConfigureAwait(false);

        // Normalize before the text becomes part of the graph: a model that opens by reproducing the
        // prompt would otherwise store instruction prose as the summary - and a rollup keeps the first
        // 200 characters of the first six member summaries, so it would spread to the type layer too.
        var text = PromptBuilder.NormalizeAnswer(response.Text ?? string.Empty);

        return new SummaryResult
        {
            Text = text.Trim(),
            Confidence = 0.7,
            Provenance = Provenance.Llm,
            CitedSymbols = PromptBuilder.ExtractCitations(text),
            ConceptName = request.Layer == SummaryLayer.Domain ? ExtractConcept(text) : null,
        };
    }

    /// <summary>
    /// Shares PromptBuilder's tolerant reader: a runtime that renders the closing lines as markdown
    /// headings otherwise loses every concept, and the graph quietly falls back to the heuristic.
    /// </summary>
    private static string? ExtractConcept(string text) => PromptBuilder.LabelledValue(text, "Concept");
}
