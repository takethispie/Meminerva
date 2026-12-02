using Meminerva.Core.Configuration;

namespace Meminerva.Tests;

/// <summary>
/// A config file's job is to make a long command line unnecessary without making it unpredictable. Two things
/// matter more than the happy path: a misspelt key must be an error rather than a silently ignored setting, and
/// the shard arithmetic must be refused by name when it is impossible.
/// </summary>
public class RunConfigurationTests
{
    private static string Write(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"meminerva-config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Every_setting_the_command_line_has_can_come_from_a_file()
    {
        var path = Write("""
            {
              // comments and trailing commas are allowed, because people write config files by hand
              "out": "G:/dev/meminerva-genelife",
              "only": "Genelife.Api*",
              "shard": "2/4",
              "incremental": true,
              "force": false,
              "llm": true,
              "sqlite": true,
              "limit": 250,
              "concurrency": 8,
              "maxHops": 3,
              "edges": ["calls", "references"],
              "promptVersion": "v4",
              "inputPrice": 0.0507,
              "outputPrice": 0.2028,
              "embeddingPrice": 0.0,
              "outputTokensPerCall": 340,
            }
            """);
        try
        {
            var config = RunConfiguration.Load(path);

            Assert.Equal("G:/dev/meminerva-genelife", config.Out);
            Assert.Equal("Genelife.Api*", config.Only);
            Assert.Equal("2/4", config.Shard);
            Assert.True(config.Incremental);
            Assert.False(config.Force);
            Assert.True(config.Llm);
            Assert.True(config.Sqlite);
            Assert.Equal(250, config.Limit);
            Assert.Equal(8, config.Concurrency);
            Assert.Equal(3, config.MaxHops);
            Assert.Equal(new[] { "calls", "references" }, config.Edges);
            Assert.Equal("v4", config.PromptVersion);
            Assert.Equal(0.0507, config.InputPrice);
            Assert.Equal(0.2028, config.OutputPrice);
            Assert.Equal(0.0, config.EmbeddingPrice);
            Assert.Equal(340, config.OutputTokensPerCall);
            Assert.EndsWith(".json", config.LoadedFrom);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Provider_settings_can_come_from_the_file_but_keys_cannot()
    {
        var path = Write("""
            {
              "provider": {
                "baseUrl": "http://127.0.0.1:1234/v1",
                "chatModel": "qwen2.5-coder-16b",
                "embeddingBaseUrl": "http://127.0.0.1:11434/v1",
                "embeddingModel": "nomic-embed-text",
                "embeddingDimensions": 768,
                "allowNoKey": true,
              }
            }
            """);
        try
        {
            var provider = RunConfiguration.Load(path).Provider;

            Assert.NotNull(provider);
            Assert.Equal("http://127.0.0.1:1234/v1", provider!.BaseUrl);
            Assert.Equal("qwen2.5-coder-16b", provider.ChatModel);
            Assert.Equal("http://127.0.0.1:11434/v1", provider.EmbeddingBaseUrl);
            Assert.Equal("nomic-embed-text", provider.EmbeddingModel);
            Assert.Equal(768, provider.EmbeddingDimensions);
            Assert.True(provider.AllowNoKey);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("{ \"provider\": { \"apiKey\": \"sk-oops\" } }", "MEMINERVA_API_KEY")]
    [InlineData("{ \"provider\": { \"chatmodl\": \"x\" } }", "chatmodl")]   // a typo, not a spelling
    [InlineData("{ \"provider\": \"http://x\" }", "must be an object")]
    public void A_bad_provider_section_is_refused_and_says_where_keys_belong(string json, string expected)
    {
        var path = Write(json);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RunConfiguration.Load(path));
            Assert.Contains(expected, ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Unstated_settings_stay_null_so_a_flag_can_win()
    {
        var path = Write("{ \"out\": \"build/index\" }");
        try
        {
            var config = RunConfiguration.Load(path);

            Assert.Equal("build/index", config.Out);
            // Null, not a default: "not stated here" is what lets the command line take precedence without any
            // flag having to know whether it was passed.
            Assert.Null(config.Only);
            Assert.Null(config.Shard);
            Assert.Null(config.Incremental);
            Assert.Null(config.Limit);
            Assert.Null(config.Edges);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_misspelt_key_is_an_error_naming_the_key()
    {
        // Silently ignoring it would run with whatever the default is while the file looks deliberate - the exact
        // class of plausible-wrong-answer this project exists to avoid.
        var path = Write("{ \"out\": \"x\", \"concurency\": 4 }");
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RunConfiguration.Load(path));
            Assert.Contains("concurency", ex.Message);
            Assert.Contains("concurrency", ex.Message);   // lists what is accepted
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("{ \"limit\": \"many\" }", "whole number")]
    [InlineData("{ \"llm\": \"yes\" }", "true or false")]
    [InlineData("{ \"out\": 3 }", "must be a string")]
    [InlineData("{ \"edges\": \"calls\" }", "array")]
    [InlineData("{ \"edges\": [1] }", "must be a string")]
    [InlineData("[1,2,3]", "top level")]
    [InlineData("{ \"limit\": }", "not valid JSON")]
    public void A_wrong_shape_is_reported_with_the_reason(string json, string expected)
    {
        var path = Write(json);
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RunConfiguration.Load(path));
            Assert.Contains(expected, ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_missing_file_says_where_it_looked()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.json");
        var ex = Assert.Throws<InvalidOperationException>(() => RunConfiguration.Load(missing));
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public void An_explicit_path_wins_over_the_conventional_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"meminerva-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var conventional = Path.Combine(dir, RunConfiguration.FileName);
        File.WriteAllText(conventional, "{}");
        var named = Path.Combine(dir, "prod.json");
        File.WriteAllText(named, "{}");
        try
        {
            Assert.Equal(named, RunConfiguration.Locate(named, dir));
            Assert.Equal(conventional, RunConfiguration.Locate(null, dir));   // <out>/meminerva.json
            Assert.Null(RunConfiguration.Locate(null, Path.Combine(dir, "elsewhere")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("1/4", 0, 4)]
    [InlineData("4/4", 3, 4)]
    [InlineData("1/1", 0, 1)]
    public void A_valid_shard_parses(string spec, int index, int count)
    {
        Assert.Equal((index, count), RunConfiguration.ParseShard(spec));
    }

    [Theory]
    [InlineData("5/4")]
    [InlineData("0/4")]
    [InlineData("1/0")]
    [InlineData("2")]
    [InlineData("a/b")]
    public void An_impossible_shard_is_refused_by_name(string spec)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RunConfiguration.ParseShard(spec));
        Assert.Contains("K/N", ex.Message);
    }
}
