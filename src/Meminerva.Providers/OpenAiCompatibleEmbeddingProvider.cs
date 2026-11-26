using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meminerva.Core.Abstractions;

namespace Meminerva.Providers;

/// <summary>Embeddings from any OpenAI-compatible /embeddings endpoint.</summary>
public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly string _model;
    private readonly bool _ownsHttp;
    private int _dimensions;

    public OpenAiCompatibleEmbeddingProvider(HttpClient http, string model, int dimensions = 1536, bool ownsHttp = false)
    {
        _http = http;
        _model = model;
        _dimensions = dimensions;
        _ownsHttp = ownsHttp;
    }

    public string Name => $"openai-compat:{_model}";
    public int Dimensions => _dimensions;

    public static OpenAiCompatibleEmbeddingProvider Create(
        string baseUrl,
        string? apiKey,
        string model,
        int dimensions = 1536,
        string? httpReferer = null,
        string? appTitle = null,
        HttpMessageHandler? handler = null) =>
        new(OpenAiHttp.Create(baseUrl, apiKey, httpReferer, appTitle, handler), model, dimensions, ownsHttp: true);

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        var vectors = await EmbedBatchAsync(new[] { text }, ct).ConfigureAwait(false);
        return vectors.Count > 0 ? vectors[0] : Array.Empty<float>();
    }

    /// <summary>
    /// One request for the whole batch. The endpoint takes an array of inputs, so this is the
    /// difference between one HTTP round-trip per summary and one per batch.
    /// </summary>
    public async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        if (texts.Count == 0) return Array.Empty<float[]>();

        var request = new EmbeddingRequest(_model, texts.ToArray(), "float");
        using var content = new StringContent(JsonSerializer.Serialize(request, Json), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("embeddings", content, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Embedding provider returned {(int)response.StatusCode}: {(body.Length > 500 ? body[..500] : body)}");
        }

        var dto = await response.Content.ReadFromJsonAsync<EmbeddingDto>(Json, ct).ConfigureAwait(false);
        var data = dto?.Data ?? Array.Empty<EmbedDto>();

        // Place by the returned index rather than by position: the API is not obliged to answer in
        // request order, and a misaligned vector silently attaches the wrong meaning to a summary.
        var vectors = new float[texts.Count][];
        for (int position = 0; position < data.Length; position++)
        {
            var slot = data[position].Index ?? position;
            if (slot < 0 || slot >= vectors.Length) continue;
            vectors[slot] = data[position].Embedding ?? Array.Empty<float>();
        }

        var missing = 0;
        for (int i = 0; i < vectors.Length; i++)
            if (vectors[i] is null) { vectors[i] = Array.Empty<float>(); missing++; }

        // Fail loudly: a short response means silently unsearchable summaries, which is worse than
        // an error the caller can split the batch over.
        if (missing > 0)
            throw new InvalidOperationException(
                $"Embedding provider returned {data.Length} vectors for {texts.Count} inputs; {missing} are missing.");

        if (vectors[0].Length > 0) _dimensions = vectors[0].Length;
        return vectors;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // Explicit names: camelCase policy would emit "encodingFormat", but the API expects
    // snake_case "encoding_format" and would silently ignore the unknown field.
    private sealed record EmbeddingRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string[] Input,
        [property: JsonPropertyName("encoding_format")] string EncodingFormat);
    private sealed record EmbeddingDto(EmbedDto[]? Data);
    private sealed record EmbedDto(
        [property: JsonPropertyName("index")] int? Index,
        [property: JsonPropertyName("embedding")] float[]? Embedding);
}
