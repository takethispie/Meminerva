using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Tests.Fixtures;
using Microsoft.CodeAnalysis;

namespace Meminerva.Tests;

public class IndexerTests
{
    private static CodeGraph Index() =>
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");

    private static GraphNode Node(CodeGraph g, string name) =>
        g.Nodes.Values.First(n => n.Name == name && n.Kind is NodeKind.Type or NodeKind.Member);

    [Fact]
    public void Sample_compiles_without_errors()
    {
        var errors = TestCompilation.Create()
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(errors);
    }

    [Fact]
    public void Indexes_namespaces_types_and_members()
    {
        var graph = Index();

        Assert.Contains(graph.NodesOfKind(NodeKind.Namespace), n => n.FullName == "Shop.Orders");
        Assert.Contains(graph.NodesOfKind(NodeKind.Type), n => n.Name == "OrderService");
        Assert.Contains(graph.NodesOfKind(NodeKind.Type), n => n.Name == "IPaymentGateway");
        Assert.Contains(graph.NodesOfKind(NodeKind.Member), n => n.Name == "PlaceOrder");
        Assert.Contains(graph.NodesOfKind(NodeKind.Parameter), n => n.Name == "total");
    }

    [Fact]
    public void Members_use_stable_documentation_ids()
    {
        var graph = Index();
        var placeOrder = Node(graph, "PlaceOrder");

        Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", placeOrder.Id);
        Assert.False(string.IsNullOrWhiteSpace(placeOrder.SourceHash));
    }

    [Fact]
    public void Resolves_call_edges_via_semantic_model()
    {
        var graph = Index();
        var placeOrder = Node(graph, "PlaceOrder");

        var calleeNames = graph.Outgoing(placeOrder.Id, EdgeKind.Calls)
            .Select(e => graph.Node(e.TargetId)?.Name)
            .Where(n => n is not null)
            .ToList();

        Assert.Contains("Charge", calleeNames);
        Assert.Contains("Notify", calleeNames);
    }

    [Fact]
    public void Captures_interface_implementation()
    {
        var graph = Index();
        var orderService = Node(graph, "OrderService");
        var gateway = Node(graph, "IPaymentGateway");

        Assert.Contains(graph.Outgoing(orderService.Id, EdgeKind.Implements), e => e.TargetId == gateway.Id);
    }

    [Fact]
    public void Captures_callers_edge()
    {
        var graph = Index();
        var charge = graph.NodesOfKind(NodeKind.Member).First(n => n.Id == "M:Shop.Orders.OrderService.Charge(System.Decimal)");
        var placeOrder = Node(graph, "PlaceOrder");

        Assert.Contains(graph.Incoming(charge.Id, EdgeKind.Calls), e => e.SourceId == placeOrder.Id);
    }

    [Fact]
    public void Source_hash_is_stable_across_runs()
    {
        var first = Node(Index(), "PlaceOrder").SourceHash;
        var second = Node(Index(), "PlaceOrder").SourceHash;

        Assert.Equal(first, second);
    }

    [Fact]
    public void Captures_documentation()
    {
        var graph = Index();
        Assert.Contains("Coordinates placing customer orders", Node(graph, "OrderService").Documentation);
    }

    [Fact]
    public void Captures_non_call_references_to_fields_and_properties()
    {
        var graph = Index();
        const string fieldId = "F:Shop.Orders.OrderService._notifier";

        Assert.NotNull(graph.Node(fieldId));

        // Reading/writing a field is not an invocation, so it is a References edge, not Calls.
        var referencing = graph.Incoming(fieldId, EdgeKind.References).Select(e => e.SourceId).ToList();
        Assert.Contains("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", referencing);
        Assert.DoesNotContain(graph.Incoming(fieldId, EdgeKind.Calls), e => e.SourceId.Contains("PlaceOrder"));
    }

    [Fact]
    public void References_never_dangle_to_unindexed_symbols()
    {
        var graph = Index();

        // Usage is restricted to symbols in the index, so the graph stays clean.
        var dangling = graph.Edges
            .Where(e => e.Kind == EdgeKind.References && graph.Node(e.TargetId) is null)
            .ToList();
        Assert.Empty(dangling);
    }


    [Fact]
    public void ResolveTarget_accepts_a_directory_with_a_single_project()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"meminerva-target-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Only.csproj"), "<Project />");

            var resolved = RoslynCodeIndexer.ResolveTarget(dir);

            Assert.EndsWith("Only.csproj", resolved);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ResolveTarget_prefers_a_solution_and_rejects_ambiguity()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"meminerva-target-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "A.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(dir, "B.csproj"), "<Project />");

            // Two projects, no solution: ambiguous, so it must refuse rather than guess.
            Assert.Throws<FileNotFoundException>(() => RoslynCodeIndexer.ResolveTarget(dir));

            File.WriteAllText(Path.Combine(dir, "The.sln"), "");
            Assert.EndsWith("The.sln", RoslynCodeIndexer.ResolveTarget(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ResolveTarget_passes_through_an_explicit_file()
    {
        Assert.Equal("thing.sln", RoslynCodeIndexer.ResolveTarget("thing.sln"));
    }

}
