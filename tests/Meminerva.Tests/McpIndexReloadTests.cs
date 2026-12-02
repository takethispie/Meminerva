using Meminerva.Core.Model;
using Meminerva.Mcp;
using Meminerva.Storage;

namespace Meminerva.Tests;

/// <summary>
/// A server deployment holds one process for many clients, so the index it loaded at startup outlives several
/// re-indexes. Reloading is therefore not a nicety: without it the server keeps answering confidently about code
/// that has moved, which is worse than being slow.
/// </summary>
public class McpIndexReloadTests
{
    private static CodeGraph Graph(params string[] ids)
    {
        var graph = new CodeGraph { Root = "test" };
        foreach (var id in ids)
            graph.AddNode(new GraphNode { Id = id, Kind = NodeKind.Member, Name = id, FullName = id, SourceHash = "h" });
        graph.RebuildIndexes();
        return graph;
    }

    private static string MakeDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"meminerva-reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Replacing_the_index_on_disk_changes_what_the_server_answers()
    {
        var dir = MakeDirectory();
        try
        {
            var graphPath = Path.Combine(dir, "graph.json");
            await new JsonGraphStore(graphPath).SaveAsync(Graph("A"));
            var index = new MeminervaIndex(dir);

            Assert.Single(index.Graph!.Nodes);

            // A re-index landing while the server runs: different content, so different answers.
            await new JsonGraphStore(graphPath).SaveAsync(Graph("A", "B", "C"));

            Assert.Equal(3, index.Graph!.Nodes.Count);
            Assert.Contains("Loaded 3 nodes", index.Status);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_vanished_index_is_reported_and_a_returning_one_is_picked_up()
    {
        var dir = MakeDirectory();
        try
        {
            var graphPath = Path.Combine(dir, "graph.json");
            await new JsonGraphStore(graphPath).SaveAsync(Graph("A"));
            var index = new MeminervaIndex(dir);
            Assert.True(index.Ready);

            File.Delete(graphPath);
            Assert.False(index.Ready);
            Assert.Contains("No index found", index.Status);

            // Dropping a fresh index in must recover without a restart, because that is what a re-index does.
            await new JsonGraphStore(graphPath).SaveAsync(Graph("A", "B"));
            Assert.True(index.Ready);
            Assert.Equal(2, index.Graph!.Nodes.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Unchanged_files_do_not_trigger_a_reload()
    {
        var dir = MakeDirectory();
        try
        {
            var graphPath = Path.Combine(dir, "graph.json");
            await new JsonGraphStore(graphPath).SaveAsync(Graph("A", "B"));
            var index = new MeminervaIndex(dir);

            var first = index.Graph;
            var second = index.Graph;

            // Same object: a stat that has not moved must not cost a 500 ms reload per tool call.
            Assert.Same(first, second);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
