using System.Text.Json.Serialization;

namespace Meminerva.Core.Model;

/// <summary>
/// A generated description of a symbol at a specific abstraction layer.
/// Carries the provenance needed to invalidate it when code changes.
/// </summary>
public sealed class SummaryNode
{
    public string OwnerId { get; set; } = "";
    public SummaryLayer Layer { get; set; }
    public string Text { get; set; } = "";

    /// <summary>Which summarizer produced this (e.g. "deterministic" or "llm:gpt-4o").</summary>
    public string Model { get; set; } = "";

    /// <summary>Prompt/producer version; bump to force selective regeneration.</summary>
    public string PromptVersion { get; set; } = "";

    /// <summary>Owner's SourceHash at generation time. Mismatch => stale.</summary>
    public string SourceHash { get; set; } = "";

    public DateTimeOffset GeneratedAt { get; set; }

    public double Confidence { get; set; } = 0.5;

    /// <summary>Symbol ids cited as evidence for the claims in <see cref="Text"/>.</summary>
    public List<string> CitedSymbols { get; set; } = new();

    [JsonIgnore]
    public string Key => $"{OwnerId}::{Layer}";

    public override string ToString() => $"[{Layer}] {Text}";
}
