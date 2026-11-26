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
        var text = response.Text ?? string.Empty;

        return new SummaryResult
        {
            Text = text.Trim(),
            Confidence = 0.7,
            Provenance = Provenance.Llm,
            CitedSymbols = PromptBuilder.ExtractCitations(text),
            ConceptName = request.Layer == SummaryLayer.Domain ? ExtractConcept(text) : null,
        };
    }

    private static string? ExtractConcept(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Concept:", StringComparison.OrdinalIgnoreCase))
                return trimmed["Concept:".Length..].Trim();
        }
        return null;
    }
}
