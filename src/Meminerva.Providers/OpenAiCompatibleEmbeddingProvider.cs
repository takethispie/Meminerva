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

    public static OpenAiCompatibleEmbeddingProvider Create(string baseUrl, string? apiKey, string model, int dimensions = 1536)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(5),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        return new OpenAiCompatibleEmbeddingProvider(http, model, dimensions, ownsHttp: true);
    }

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        var request = new EmbeddingRequest(_model, new[] { text });
        using var content = new StringContent(JsonSerializer.Serialize(request, Json), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("embeddings", content, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Embedding provider returned {(int)response.StatusCode}: {(body.Length > 500 ? body[..500] : body)}");
        }

        var dto = await response.Content.ReadFromJsonAsync<EmbeddingDto>(Json, ct).ConfigureAwait(false);
        var vector = dto?.Data?.FirstOrDefault()?.Embedding ?? Array.Empty<float>();
        if (vector.Length > 0) _dimensions = vector.Length;
        return vector;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed record EmbeddingRequest(string Model, string[] Input);
    private sealed record EmbeddingDto(EmbedDto[]? Data);
    private sealed record EmbedDto(float[]? Embedding);
}
