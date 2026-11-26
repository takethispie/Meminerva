using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Meminerva.Providers;

/// <summary>
/// A dependency-light <see cref="IChatClient"/> for any OpenAI-compatible endpoint
/// (OpenAI, Azure OpenAI v1, Ollama, LM Studio, vLLM, OpenRouter, ...).
/// </summary>
public sealed class OpenAiCompatibleChatClient : IChatClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly string _model;
    private readonly bool _ownsHttp;

    public OpenAiCompatibleChatClient(HttpClient http, string model, bool ownsHttp = false)
    {
        _http = http;
        _model = model;
        _ownsHttp = ownsHttp;
    }

    public static OpenAiCompatibleChatClient Create(
        string baseUrl,
        string? apiKey,
        string model,
        string? httpReferer = null,
        string? appTitle = null,
        HttpMessageHandler? handler = null) =>
        new(OpenAiHttp.Create(baseUrl, apiKey, httpReferer, appTitle, handler), model, ownsHttp: true);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ChatRequest(
            options?.ModelId ?? _model,
            messages.Select(m => new MessageDto(Role(m.Role), Text(m))).ToArray(),
            options?.Temperature);

        using var content = new StringContent(JsonSerializer.Serialize(request, Json), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("chat/completions", content, cancellationToken).ConfigureAwait(false);
        await ThrowIfError(response, cancellationToken).ConfigureAwait(false);

        var completion = await response.Content
            .ReadFromJsonAsync<CompletionDto>(Json, cancellationToken).ConfigureAwait(false);

        var text = completion?.Choices?.FirstOrDefault()?.Message?.Content ?? string.Empty;

        // The provider's own usage block is the only authoritative token count; a caller that needs
        // to reason about cost (a benchmark, a cost report) must not have to guess from characters.
        var usage = completion?.Usage;
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        {
            Usage = usage is null
                ? null
                : new UsageDetails
                {
                    InputTokenCount = usage.PromptTokens,
                    OutputTokenCount = usage.CompletionTokens,
                    TotalTokenCount = usage.TotalTokens,
                },
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text ?? string.Empty);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private static string Role(ChatRole role) =>
        role == ChatRole.System ? "system" : role == ChatRole.Assistant ? "assistant" : "user";

    /// <summary>Flattens text contents; ChatMessage.Text is null for some roles in some versions.</summary>
    private static string Text(ChatMessage message) =>
        message.Text ?? string.Concat(message.Contents.OfType<TextContent>().Select(c => c.Text));

    private static async Task ThrowIfError(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (body.Length > 500) body = body[..500];
        throw new InvalidOperationException($"Chat provider returned {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
    }

    private sealed record ChatRequest(string Model, MessageDto[] Messages, double? Temperature);
    private sealed record MessageDto(string Role, string Content);
    private sealed record CompletionDto(ChoiceDto[]? Choices, UsageDto? Usage);

    // Explicit snake_case names: the camelCase policy would emit promptTokens and the API would
    // silently ignore it, leaving usage null.
    private sealed record UsageDto(
        [property: JsonPropertyName("prompt_tokens")] long? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] long? CompletionTokens,
        [property: JsonPropertyName("total_tokens")] long? TotalTokens);
    private sealed record ChoiceDto(MessageDto? Message);
}
