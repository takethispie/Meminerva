using System.Text.Json;

namespace Meminerva.Core.Configuration;

/// <summary>
/// The settings a run can be started with, so that a long command line becomes a file. Every field is nullable:
/// null means "not stated here", which is what lets an explicit command-line flag win over the file without
/// guessing.</summary>
/// <remarks>
/// Parsing is deliberately strict. A config file with a misspelt key that is silently ignored is the worst
/// possible failure mode for this feature - the run proceeds with a setting nobody chose, and nothing anywhere
/// says so. Unknown keys are therefore an error that names the key and lists what is accepted.
///
/// Secrets are not read from here. An API key belongs in <c>MEMINERVA_API_KEY</c>, not in a file that gets
/// committed; provider settings stay in the environment for the same reason.
/// </remarks>
public sealed class RunConfiguration
{
    public const string FileName = "meminerva.json";

    /// <summary>Artifact directory (<c>--out</c>).</summary>
    public string? Out { get; set; }

    /// <summary>Glob over project names when indexing, symbol ids/names when summarising (<c>--only</c>).</summary>
    public string? Only { get; set; }

    /// <summary>Shard as "K/N" (<c>--shard</c>).</summary>
    public string? Shard { get; set; }

    public bool? Incremental { get; set; }
    public bool? Force { get; set; }
    public bool? Llm { get; set; }
    public bool? Sqlite { get; set; }

    /// <summary>Cap on symbols to summarise (<c>--limit</c>), 0 for all.</summary>
    public int? Limit { get; set; }

    /// <summary>Summariser calls in flight (<c>--concurrency</c>).</summary>
    public int? Concurrency { get; set; }

    /// <summary>Hop limit for <c>between</c> (<c>--max-hops</c>), 0 for unlimited.</summary>
    public int? MaxHops { get; set; }

    /// <summary>Edge kinds for <c>between</c>, e.g. ["calls"] or ["all"].</summary>
    public List<string>? Edges { get; set; }

    /// <summary>Only report citations from this prompt version (<c>--prompt-version</c>).</summary>
    public string? PromptVersion { get; set; }

    public double? InputPrice { get; set; }
    public double? OutputPrice { get; set; }
    public double? EmbeddingPrice { get; set; }
    public int? OutputTokensPerCall { get; set; }

    /// <summary>
    /// Provider settings that are safe in a file: endpoints and model names. Keys are deliberately absent - they
    /// belong in <c>MEMINERVA_API_KEY</c>, because this file is the one that gets committed.
    /// </summary>
    public ProviderConfiguration? Provider { get; set; }

    /// <summary>What a run talks to, and with which models.</summary>
    public sealed class ProviderConfiguration
    {
        /// <summary>Chat endpoint (<c>MEMINERVA_BASE_URL</c>).</summary>
        public string? BaseUrl { get; set; }

        /// <summary>Chat model id (<c>MEMINERVA_CHAT_MODEL</c>).</summary>
        public string? ChatModel { get; set; }

        /// <summary>Embedding endpoint, when it differs from the chat one (<c>MEMINERVA_EMBED_BASE_URL</c>).</summary>
        public string? EmbeddingBaseUrl { get; set; }

        /// <summary>Embedding model id (<c>MEMINERVA_EMBED_MODEL</c>).</summary>
        public string? EmbeddingModel { get; set; }

        /// <summary>Embedding width (<c>MEMINERVA_EMBED_DIMS</c>).</summary>
        public int? EmbeddingDimensions { get; set; }

        /// <summary>OpenRouter app attribution (<c>MEMINERVA_HTTP_REFERER</c> / <c>MEMINERVA_APP_TITLE</c>).</summary>
        public string? HttpReferer { get; set; }
        public string? AppTitle { get; set; }

        /// <summary>Permit a keyless endpoint, e.g. Ollama or LM Studio (<c>MEMINERVA_ALLOW_NO_KEY=1</c>).</summary>
        public bool? AllowNoKey { get; set; }

        internal static readonly string[] KnownKeys =
        {
            "baseUrl", "chatModel", "embeddingBaseUrl", "embeddingModel", "embeddingDimensions",
            "httpReferer", "appTitle", "allowNoKey",
        };
    }

    /// <summary>Where this came from, for the effective-settings listing.</summary>
    public string? LoadedFrom { get; set; }

    private static readonly string[] KnownKeys =
    {
        "out", "only", "shard", "incremental", "force", "llm", "sqlite", "limit", "concurrency", "maxHops",
        "edges", "promptVersion", "inputPrice", "outputPrice", "embeddingPrice", "outputTokensPerCall",
        "provider",
    };

    /// <summary>
    /// The file this run should read, if any: an explicitly named one must exist, otherwise
    /// <c>&lt;out&gt;/meminerva.json</c>, otherwise <c>./meminerva.json</c>, otherwise nothing.
    /// </summary>
    public static string? Locate(string? explicitPath, string artifactDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;

        foreach (var candidate in new[]
                 {
                     Path.Combine(artifactDirectory, FileName),
                     Path.Combine(Directory.GetCurrentDirectory(), FileName),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>Read a configuration file. Throws <see cref="InvalidOperationException"/> with the reason.</summary>
    public static RunConfiguration Load(string path)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"No config file at '{path}'.");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(path),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path}: not valid JSON - {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"{path}: expected a JSON object at the top level.");

            var unknown = root.EnumerateObject().Select(p => p.Name).Where(n => !KnownKeys.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"{path}: unknown setting{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(u => $"'{u}'"))}. " +
                    $"Accepted: {string.Join(", ", KnownKeys)}.");
            }

            var config = new RunConfiguration { LoadedFrom = Path.GetFullPath(path) };

            foreach (var property in root.EnumerateObject())
            {
                var name = property.Name;
                var value = property.Value;

                switch (name.ToLowerInvariant())
                {
                    case "out": config.Out = Str(path, name, value); break;
                    case "only": config.Only = Str(path, name, value); break;
                    case "shard": config.Shard = Str(path, name, value); break;
                    case "incremental": config.Incremental = Bool(path, name, value); break;
                    case "force": config.Force = Bool(path, name, value); break;
                    case "llm": config.Llm = Bool(path, name, value); break;
                    case "sqlite": config.Sqlite = Bool(path, name, value); break;
                    case "limit": config.Limit = Int(path, name, value); break;
                    case "concurrency": config.Concurrency = Int(path, name, value); break;
                    case "maxhops": config.MaxHops = Int(path, name, value); break;
                    case "outputtokenspercall": config.OutputTokensPerCall = Int(path, name, value); break;
                    case "promptversion": config.PromptVersion = Str(path, name, value); break;
                    case "inputprice": config.InputPrice = Number(path, name, value); break;
                    case "outputprice": config.OutputPrice = Number(path, name, value); break;
                    case "embeddingprice": config.EmbeddingPrice = Number(path, name, value); break;
                    case "provider": config.Provider = ReadProvider(path, value); break;
                    case "edges":
                        if (value.ValueKind != JsonValueKind.Array)
                            throw new InvalidOperationException($"{path}: 'edges' must be an array of edge kinds, e.g. [\"calls\"].");
                        config.Edges = value.EnumerateArray().Select(e => Str(path, name, e)).ToList();
                        break;
                }
            }

            return config;
        }
    }

    private static ProviderConfiguration ReadProvider(string path, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{path}: 'provider' must be an object, e.g. {{ \"baseUrl\": \"http://127.0.0.1:1234/v1\" }}.");

        var unknown = value.EnumerateObject().Select(p => p.Name)
            .Where(n => !ProviderConfiguration.KnownKeys.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"{path}: unknown provider setting{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(u => $"'{u}'"))}. " +
                $"Accepted: {string.Join(", ", ProviderConfiguration.KnownKeys)}. " +
                "API keys are not read from this file - use MEMINERVA_API_KEY.");
        }

        var provider = new ProviderConfiguration();
        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name.ToLowerInvariant())
            {
                case "baseurl": provider.BaseUrl = Str(path, "provider.baseUrl", property.Value); break;
                case "chatmodel": provider.ChatModel = Str(path, "provider.chatModel", property.Value); break;
                case "embeddingbaseurl": provider.EmbeddingBaseUrl = Str(path, "provider.embeddingBaseUrl", property.Value); break;
                case "embeddingmodel": provider.EmbeddingModel = Str(path, "provider.embeddingModel", property.Value); break;
                case "embeddingdimensions": provider.EmbeddingDimensions = Int(path, "provider.embeddingDimensions", property.Value); break;
                case "httpreferer": provider.HttpReferer = Str(path, "provider.httpReferer", property.Value); break;
                case "apptitle": provider.AppTitle = Str(path, "provider.appTitle", property.Value); break;
                case "allownokey": provider.AllowNoKey = Bool(path, "provider.allowNoKey", property.Value); break;
            }
        }

        return provider;
    }

    private static string Str(string path, string key, JsonElement value) =>
        value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new InvalidOperationException($"{path}: '{key}' must be a string.");

    private static bool Bool(string path, string key, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new InvalidOperationException($"{path}: '{key}' must be true or false."),
    };

    private static int Int(string path, string key, JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new InvalidOperationException($"{path}: '{key}' must be a whole number.");

    private static double Number(string path, string key, JsonElement value) =>
        value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : throw new InvalidOperationException($"{path}: '{key}' must be a number.");

    /// <summary>Parse a "K/N" shard specification, rejecting the impossible ones by name.</summary>
    public static (int Index, int Count) ParseShard(string spec)
    {
        var parts = spec.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var k) || !int.TryParse(parts[1], out var n)
            || n < 1 || k < 1 || k > n)
        {
            throw new InvalidOperationException($"'shard' expects K/N with 1 <= K <= N (got \"{spec}\").");
        }

        return (k - 1, n);
    }
}
