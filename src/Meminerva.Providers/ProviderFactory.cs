using Meminerva.Core.Abstractions;

namespace Meminerva.Providers;

/// <summary>Provider configuration, normally read from the environment.</summary>
public sealed record ProviderSettings(
    string BaseUrl,
    string? ApiKey,
    string ChatModel,
    string EmbeddingModel,
    int EmbeddingDimensions);

/// <summary>
/// Builds real providers from environment variables so the memory layer can run against an
/// actual model, with no code changes to the pipeline.
///
///   MEMINERVA_BASE_URL        default https://api.openai.com/v1
///   MEMINERVA_API_KEY         if absent, TryFromEnvironment returns false (stay offline)
///   MEMINERVA_CHAT_MODEL      default gpt-4o-mini
///   MEMINERVA_EMBED_MODEL     default text-embedding-3-small
///   MEMINERVA_EMBED_DIMS      default 1536
/// </summary>
public static class ProviderFactory
{
    public static ProviderSettings? FromEnvironment()
    {
        var apiKey = Environment.GetEnvironmentVariable("MEMINERVA_API_KEY");
        var baseUrl = Environment.GetEnvironmentVariable("MEMINERVA_BASE_URL");
        var allowNoKey = string.Equals(Environment.GetEnvironmentVariable("MEMINERVA_ALLOW_NO_KEY"), "1", StringComparison.Ordinal);

        // Local runtimes (Ollama/LM Studio) need no key; cloud endpoints do.
        if (string.IsNullOrWhiteSpace(apiKey) && !allowNoKey) return null;

        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";

        var chatModel = Environment.GetEnvironmentVariable("MEMINERVA_CHAT_MODEL") ?? "gpt-4o-mini";
        var embedModel = Environment.GetEnvironmentVariable("MEMINERVA_EMBED_MODEL") ?? "text-embedding-3-small";
        var dims = int.TryParse(Environment.GetEnvironmentVariable("MEMINERVA_EMBED_DIMS"), out var d) ? d : 1536;

        return new ProviderSettings(baseUrl!, apiKey, chatModel, embedModel, dims);
    }

    public static OpenAiCompatibleChatClient CreateChatClient(ProviderSettings settings) =>
        OpenAiCompatibleChatClient.Create(settings.BaseUrl, settings.ApiKey, settings.ChatModel);

    public static IEmbeddingProvider CreateEmbeddingProvider(ProviderSettings settings) =>
        OpenAiCompatibleEmbeddingProvider.Create(settings.BaseUrl, settings.ApiKey, settings.EmbeddingModel, settings.EmbeddingDimensions);

    public static bool TryFromEnvironment(out OpenAiCompatibleChatClient? chatClient, out IEmbeddingProvider? embeddings)
    {
        var settings = FromEnvironment();
        if (settings is null)
        {
            chatClient = null;
            embeddings = null;
            return false;
        }

        chatClient = CreateChatClient(settings);
        embeddings = CreateEmbeddingProvider(settings);
        return true;
    }
}
