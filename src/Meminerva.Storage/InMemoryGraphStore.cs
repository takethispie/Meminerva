using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;

namespace Meminerva.Storage;

/// <summary>Non-persistent store, handy for tests and one-shot runs.</summary>
public sealed class InMemoryGraphStore : IGraphStore
{
    private CodeGraph? _graph;

    public Task SaveAsync(CodeGraph graph, CancellationToken ct = default)
    {
        _graph = graph;
        return Task.CompletedTask;
    }

    public Task<CodeGraph?> LoadAsync(CancellationToken ct = default) => Task.FromResult(_graph);

    public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(_graph is not null);
}
