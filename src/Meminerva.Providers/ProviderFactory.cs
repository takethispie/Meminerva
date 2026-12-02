using Meminerva.Core.Abstractions;
using Meminerva.Core.Configuration;
using ProviderConfiguration = Meminerva.Core.Configuration.RunConfiguration.ProviderConfiguration;

namespace Meminerva.Providers;

/// <summary>Provider configuration, normally read from the environment.</summary>
public sealed record ProviderSettings(
    string BaseUrl,
    string? ApiKey,
    string ChatModel,
    string EmbeddingModel,
    int EmbeddingDimensions,
    string? HttpReferer = null,
    string? AppTitle = null,
    string? EmbeddingBaseUrl = null,
    string? EmbeddingApiKey = null);

/// <summary>
/// Builds real providers from environment variables so the memory layer can run against an
/// actual model, with no code changes to the pipeline.
///
///   MEMINERVA_BASE_URL        default https://api.openai.com/v1
///   MEMINERVA_API_KEY         if absent, TryFromEnvironment returns false (stay offline)
///   MEMINERVA_ALLOW_NO_KEY=1  permit keyless endpoints (Ollama / LM Studio)
///   MEMINERVA_CHAT_MODEL      default gpt-4o-mini
///   MEMINERVA_EMBED_MODEL     default text-embedding-3-small
///   MEMINERVA_EMBED_DIMS      default 1536
///   MEMINERVA_EMBED_BASE_URL  optional: different endpoint for embeddings
///   MEMINERVA_EMBED_API_KEY   optional: different key for embeddings
///   MEMINERVA_HTTP_REFERER    optional: OpenRouter app attribution (rankings)
///   MEMINERVA_APP_TITLE       optional: OpenRouter app title
///
/// OpenRouter: set MEMINERVA_BASE_URL=https://openrouter.ai/api/v1. Its model ids are
/// "provider/model" (chat "openai/gpt-4o-mini", embeddings "openai/text-embedding-3-small"),
/// which this factory applies as the default when it detects the OpenRouter host.
/// </summary>
public static class ProviderFactory
{
    public const string OpenRouterBaseUrl = "https://openrouter.ai/api/v1";

    /// <summary>
    /// Resolved settings: the environment first, then <paramref name="file"/> (the config file's provider
    /// section), then the built-in default. Environment wins on purpose - a committed config file must not be
    /// able to redirect traffic away from the endpoint the machine's operator configured.
    /// </summary>
    public static ProviderSettings? FromEnvironment(ProviderConfiguration? file = null)
    {
        var apiKey = Environment.GetEnvironmentVariable("MEMINERVA_API_KEY");
        var baseUrl = Environment.GetEnvironmentVariable("MEMINERVA_BASE_URL") ?? file?.BaseUrl;
        var allowNoKey = string.Equals(Environment.GetEnvironmentVariable("MEMINERVA_ALLOW_NO_KEY"), "1", StringComparison.Ordinal)
                         || file?.AllowNoKey == true;

        // Local runtimes (Ollama/LM Studio) need no key; cloud endpoints do.
        if (string.IsNullOrWhiteSpace(apiKey) && !allowNoKey) return null;

        var isOpenRouter = baseUrl is not null && baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";

        // OpenRouter model ids are "provider/model"; bare names fail there.
        var defaultChat = isOpenRouter ? "openai/gpt-4o-mini" : "gpt-4o-mini";
        var defaultEmbed = isOpenRouter ? "openai/text-embedding-3-small" : "text-embedding-3-small";

        var chatModel = Environment.GetEnvironmentVariable("MEMINERVA_CHAT_MODEL") ?? file?.ChatModel ?? defaultChat;
        var embedModel = Environment.GetEnvironmentVariable("MEMINERVA_EMBED_MODEL") ?? file?.EmbeddingModel ?? defaultEmbed;
        var dims = int.TryParse(Environment.GetEnvironmentVariable("MEMINERVA_EMBED_DIMS"), out var d)
            ? d
            : file?.EmbeddingDimensions ?? 1536;

        return new ProviderSettings(
            baseUrl!,
            apiKey,
            chatModel,
            embedModel,
            dims,
            Environment.GetEnvironmentVariable("MEMINERVA_HTTP_REFERER") ?? file?.HttpReferer,
            Environment.GetEnvironmentVariable("MEMINERVA_APP_TITLE") ?? file?.AppTitle,
            Environment.GetEnvironmentVariable("MEMINERVA_EMBED_BASE_URL") ?? file?.EmbeddingBaseUrl,
            Environment.GetEnvironmentVariable("MEMINERVA_EMBED_API_KEY"));
    }

    /// <summary>Preset for OpenRouter, which routes 400+ models behind "provider/model" slugs.</summary>
    public static ProviderSettings OpenRouter(
        string apiKey,
        string chatModel = "openai/gpt-4o-mini",
        string embeddingModel = "openai/text-embedding-3-small",
        int embeddingDimensions = 1536,
        string? httpReferer = null,
        string? appTitle = null) =>
        new(OpenRouterBaseUrl, apiKey, chatModel, embeddingModel, embeddingDimensions, httpReferer, appTitle);

    public static OpenAiCompatibleChatClient CreateChatClient(ProviderSettings settings) =>
        OpenAiCompatibleChatClient.Create(
            settings.BaseUrl, settings.ApiKey, settings.ChatModel, settings.HttpReferer, settings.AppTitle);

    public static IEmbeddingProvider CreateEmbeddingProvider(ProviderSettings settings) =>
        OpenAiCompatibleEmbeddingProvider.Create(
            settings.EmbeddingBaseUrl ?? settings.BaseUrl,
            settings.EmbeddingApiKey ?? settings.ApiKey,
            settings.EmbeddingModel,
            settings.EmbeddingDimensions,
            settings.HttpReferer,
            settings.AppTitle);

    public static bool TryFromEnvironment(
        out OpenAiCompatibleChatClient? chatClient, out IEmbeddingProvider? embeddings,
        ProviderConfiguration? file = null)
    {
        var settings = FromEnvironment(file);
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
