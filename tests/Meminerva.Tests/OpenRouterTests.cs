using System.Net;
using System.Text;
using Meminerva.Providers;
using Meminerva.Tests.Fixtures;
using Microsoft.Extensions.AI;

namespace Meminerva.Tests;

[Collection("environment")]
public class OpenRouterTests
{
    private const string ChatJson = """{"choices":[{"message":{"role":"assistant","content":"ok"}}]}""";

    [Fact]
    public async Task Sends_bearer_token_and_attribution_headers()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ChatJson, Encoding.UTF8, "application/json"),
        });

        var client = OpenAiCompatibleChatClient.Create(
            ProviderFactory.OpenRouterBaseUrl, "sk-or-test", "openai/gpt-4o-mini",
            httpReferer: "https://example.test", appTitle: "Meminerva", handler: handler);

        await client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") });

        var headers = handler.RequestHeaders[0];
        Assert.Equal("Bearer", headers.Authorization!.Scheme);
        Assert.Equal("sk-or-test", headers.Authorization.Parameter);
        Assert.Equal("https://example.test", headers.GetValues("HTTP-Referer").Single());
        Assert.Equal("Meminerva", headers.GetValues("X-OpenRouter-Title").Single());
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", handler.RequestUris[0]!.ToString());
    }

    [Fact]
    public async Task Pins_encoding_format_to_float()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"embedding":[0.5,0.25]}]}""", Encoding.UTF8, "application/json"),
        });

        var provider = OpenAiCompatibleEmbeddingProvider.Create(
            ProviderFactory.OpenRouterBaseUrl, "sk-or-test", "openai/text-embedding-3-small", handler: handler);

        var vector = await provider.EmbedAsync("hello");

        Assert.Equal(2, vector.Length);
        Assert.Contains("\"encoding_format\":\"float\"", handler.RequestBodies[0]);
        Assert.Contains("\"model\":\"openai/text-embedding-3-small\"", handler.RequestBodies[0]);
        Assert.Equal("https://openrouter.ai/api/v1/embeddings", handler.RequestUris[0]!.ToString());
    }

    [Fact]
    public void Preset_uses_provider_model_slugs()
    {
        var settings = ProviderFactory.OpenRouter("sk-or-x", httpReferer: "https://example.test");

        Assert.Equal(ProviderFactory.OpenRouterBaseUrl, settings.BaseUrl);
        Assert.Equal("openai/gpt-4o-mini", settings.ChatModel);
        Assert.Equal("openai/text-embedding-3-small", settings.EmbeddingModel);
        Assert.Equal("https://example.test", settings.HttpReferer);
    }

    [Fact]
    public void Env_detection_switches_defaults_to_openrouter_slugs()
    {
        var saved = new[] { "MEMINERVA_BASE_URL", "MEMINERVA_API_KEY", "MEMINERVA_CHAT_MODEL", "MEMINERVA_EMBED_MODEL" }
            .ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("MEMINERVA_BASE_URL", "https://openrouter.ai/api/v1");
            Environment.SetEnvironmentVariable("MEMINERVA_API_KEY", "sk-or-x");
            Environment.SetEnvironmentVariable("MEMINERVA_CHAT_MODEL", null);
            Environment.SetEnvironmentVariable("MEMINERVA_EMBED_MODEL", null);

            var settings = ProviderFactory.FromEnvironment();

            Assert.NotNull(settings);
            Assert.Equal("openai/gpt-4o-mini", settings!.ChatModel);
            Assert.Equal("openai/text-embedding-3-small", settings.EmbeddingModel);
        }
        finally
        {
            foreach (var (key, value) in saved) Environment.SetEnvironmentVariable(key, value);
        }
    }
}
