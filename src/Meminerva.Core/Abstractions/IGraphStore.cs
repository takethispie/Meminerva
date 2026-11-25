using Meminerva.Core.Model;

namespace Meminerva.Core.Abstractions;

/// <summary>Persistence for the code graph.</summary>
public interface IGraphStore
{
    Task SaveAsync(CodeGraph graph, CancellationToken ct = default);
    Task<CodeGraph?> LoadAsync(CancellationToken ct = default);
    Task<bool> ExistsAsync(CancellationToken ct = default);
}
