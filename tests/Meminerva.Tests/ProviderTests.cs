using System.Net;
using System.Text;
using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Memory;
using Meminerva.Providers;
using Meminerva.Tests.Fixtures;
using Microsoft.Extensions.AI;

namespace Meminerva.Tests;

[Collection("environment")]
public class ProviderTests
{
    private static HttpClient ClientWith(FakeHttpHandler handler) =>
        new(handler) { BaseAddress = new Uri("https://example.test/v1/") };

    [Fact]
    public async Task Chat_client_parses_openai_compatible_response()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"role":"assistant","content":"hello world"}}]}""",
                Encoding.UTF8, "application/json"),
        });

        var client = new OpenAiCompatibleChatClient(ClientWith(handler), "test-model");
        var response = await client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") });

        Assert.Equal("hello world", response.Text);
        Assert.Contains("test-model", handler.RequestBodies[0]);
        Assert.EndsWith("chat/completions", handler.RequestUris[0]!.ToString());
    }

    [Fact]
    public async Task Chat_client_surfaces_provider_errors()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":\"bad key\"}", Encoding.UTF8, "application/json"),
        });

        var client = new OpenAiCompatibleChatClient(ClientWith(handler), "m");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") }));

        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public async Task Embedding_provider_parses_vector_and_learns_dimensions()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"embedding":[0.1,0.2,0.3]}]}""",
                Encoding.UTF8, "application/json"),
        });

        var provider = new OpenAiCompatibleEmbeddingProvider(ClientWith(handler), "emb", 1536);
        var vector = await provider.EmbedAsync("hello");

        Assert.Equal(3, vector.Length);
        Assert.Equal(3, provider.Dimensions);
        Assert.EndsWith("embeddings", handler.RequestUris[0]!.ToString());
    }

    [Fact]
    public async Task Llm_summarizer_produces_cited_grounded_summaries()
    {
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        var stub = new StubChatClient();
        var pipeline = new SummaryPipeline(graph, new LlmSummarizer(stub, "stub"));

        var report = await pipeline.RunAsync();

        Assert.True(report.Generated > 0);
        Assert.NotEmpty(stub.Requests);

        var id = "M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)";
        var domain = graph.Summaries[$"{id}::{SummaryLayer.Domain}"];
        Assert.Contains("Ordering", domain.Text);
        Assert.Contains("M:Shop.Orders.OrderService.Charge(System.Decimal)", domain.CitedSymbols);

        // The prompt must carry grounding context, not just the isolated body.
        var prompts = stub.Requests.Select(msgs => string.Join("\n", msgs.Select(m => m.Text))).ToList();
        Assert.Contains(prompts, p => p.Contains("Called by"));
    }

    [Fact]
    public void Factory_returns_null_without_credentials_and_settings_with_them()
    {
        // Must not depend on the ambient environment (e.g. a shell with MEMINERVA_ALLOW_NO_KEY=1),
        // so clear every variable the factory reads.
        string[] keys = { "MEMINERVA_API_KEY", "MEMINERVA_ALLOW_NO_KEY", "MEMINERVA_BASE_URL" };
        var saved = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, null);

            Assert.Null(ProviderFactory.FromEnvironment());
            Assert.False(ProviderFactory.TryFromEnvironment(out _, out _));

            Environment.SetEnvironmentVariable("MEMINERVA_API_KEY", "test-key");
            var settings = ProviderFactory.FromEnvironment();
            Assert.NotNull(settings);
            Assert.Equal("test-key", settings!.ApiKey);
        }
        finally
        {
            foreach (var (key, value) in saved) Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Fact]
    public void Prompt_gives_the_model_reference_grounding_too()
    {
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
        var ctx = new NeighborhoodBuilder(graph).Build("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)");

        var prompt = PromptBuilder.Build(new SummaryRequest
        {
            Target = ctx.Target,
            Layer = SummaryLayer.Implementation,
            Context = ctx,
        });

        Assert.Contains("Uses (fields/properties/methods):", prompt);
        Assert.Contains("_notifier", prompt);
    }

}
