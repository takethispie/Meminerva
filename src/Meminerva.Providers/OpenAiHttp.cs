namespace Meminerva.Providers;

/// <summary>Shared HttpClient construction for OpenAI-compatible endpoints.</summary>
internal static class OpenAiHttp
{
    public static HttpClient Create(
        string baseUrl,
        string? apiKey,
        string? httpReferer = null,
        string? appTitle = null,
        HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new HttpClientHandler())
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(5),
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
            http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        // OpenRouter app attribution (optional; only affects leaderboard placement).
        // TryAddWithoutValidation: "HTTP-Referer" is not a standard header name.
        if (!string.IsNullOrWhiteSpace(httpReferer))
            http.DefaultRequestHeaders.TryAddWithoutValidation("HTTP-Referer", httpReferer);
        if (!string.IsNullOrWhiteSpace(appTitle))
            http.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenRouter-Title", appTitle);

        return http;
    }
}
