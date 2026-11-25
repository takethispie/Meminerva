using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>Produces a summary for a symbol at a given layer.</summary>
public interface ISummarizer
{
    /// <summary>Identifier recorded on generated summaries (provenance).</summary>
    string Name { get; }

    Task<SummaryResult> SummarizeAsync(SummaryRequest request, CancellationToken ct = default);
}
