using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Query;
using Meminerva.Tests.Fixtures;
using Xunit;

namespace Meminerva.Tests;

/// <summary>
/// The subgraph between two symbols. The fixture is a graph with more than one route, a dead end, a
/// constructor that is reachable but leads nowhere, and a cycle - because those are the cases where an
/// implementation looks right and is wrong: it returns one path instead of all of them, it includes nodes
/// that cannot reach the target, it drags in constructors, or it never terminates.
/// </summary>
public class PathSubgraphTests
{
    private const string Source = """
        namespace Graph;

        public class Start
        {
            public void A()
            {
                new Middle().C();
                new Side().L();
                new Dead().Sink();
            }
        }

        public class Middle
        {
            public void C()
            {
                new End().B();
                new Side().L();
            }
        }

        public class Side
        {
            public void L() { new End().B(); }
        }

        public class End
        {
            public void B() { new Middle().C(); }
        }

        public class Dead
        {
            public void Sink() { }
        }
        """;

    private static readonly CodeGraph Graph =
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create("GraphSample", Source), "GraphSample");

    private static readonly MemoryQueryEngine Engine = new(Graph);

    private static string Id(string name) => Graph.Nodes.Values.First(n => n.Name == name).Id;

    private static List<string> Names(PathSubgraph s) => s.Nodes.Select(n => n.Name).ToList();

    [Fact]
    public void Finds_every_node_on_every_path_not_just_the_first_route()
    {
        var subgraph = Engine.GetSubgraphBetween(Id("A"), Id("B"));
        var names = Names(subgraph);

        // Two routes: A -> C -> B and A -> L -> B.
        Assert.Contains("C", names);
        Assert.Contains("L", names);
        Assert.Contains("A", names);
        Assert.Contains("B", names);
        Assert.Equal(4, subgraph.Nodes.Count);
    }

    [Fact]
    public void Leaves_out_a_node_that_cannot_reach_the_target()
    {
        var names = Names(Engine.GetSubgraphBetween(Id("A"), Id("B")));

        // Sink is reachable from A but reaches nothing, so it lies on no path from A to B.
        Assert.DoesNotContain("Sink", names);
    }

    [Fact]
    public void Leaves_out_reachable_constructors_that_lead_nowhere()
    {
        var names = Names(Engine.GetSubgraphBetween(Id("A"), Id("B")));

        // new Middle() makes A -> Middle..ctor a real edge, but the constructor never reaches B.
        Assert.DoesNotContain(names, n => n.Contains("#ctor", StringComparison.Ordinal));
    }

    [Fact]
    public void Returns_no_nodes_when_nothing_connects_them()
    {
        var subgraph = Engine.GetSubgraphBetween(Id("B"), Id("A"));

        Assert.False(subgraph.HasPath);
        Assert.Empty(subgraph.Nodes);
        // The endpoints are deliberately NOT included: an empty subgraph must not look like a path.
    }

    [Fact]
    public void Terminates_on_a_cycle_and_keeps_the_cycle_edge()
    {
        // B -> C -> L -> B is a cycle; a walk without a visited set would never return.
        var fromB = Engine.GetSubgraphBetween(Id("B"), Id("B"));

        // A symbol's path to itself is the degenerate case of the same rule: it returns every node on a cycle
        // through B, B included - the whole loop, not just B.
        Assert.True(fromB.HasPath);
        Assert.Equal(new[] { "B", "C", "L" }, Names(fromB).OrderBy(n => n, StringComparer.Ordinal));
        Assert.DoesNotContain("A", Names(fromB));

        // And on the A -> B walk the back edge B -> C is part of the subgraph, because both ends are on a path.
        var forward = Engine.GetSubgraphBetween(Id("A"), Id("B"));
        Assert.Contains(forward.Edges, e => Graph.Node(e.SourceId)?.Name == "B" && Graph.Node(e.TargetId)?.Name == "C");

        // The opposite direction has no path at all: nothing in the fixture calls Start.A.
        Assert.False(Engine.GetSubgraphBetween(Id("B"), Id("A")).HasPath);
    }

    [Fact]
    public void Reports_the_role_of_each_node()
    {
        var subgraph = Engine.GetSubgraphBetween(Id("A"), Id("B"));

        Assert.Equal(PathNodeRole.Start, subgraph.RoleOf(Id("A")));
        Assert.Equal(PathNodeRole.End, subgraph.RoleOf(Id("B")));
        Assert.Equal(PathNodeRole.Intermediary, subgraph.RoleOf(Id("C")));
    }

    [Fact]
    public void Walks_only_the_kinds_it_was_given()
    {
        // Walking contains instead of calls cannot leave a method, so there is no path at all.
        var containsOnly = Engine.GetSubgraphBetween(Id("A"), Id("B"), new[] { EdgeKind.Contains });
        Assert.False(containsOnly.HasPath);

        // A type does not call anything, so calls alone cannot leave it either - but adding contains lets the
        // walk step into its members and pick up the call graph from there.
        var fromTypeCallsOnly = Engine.GetSubgraphBetween(Id("Start"), Id("B"));
        Assert.False(fromTypeCallsOnly.HasPath);

        var fromTypeWithContains = Engine.GetSubgraphBetween(Id("Start"), Id("B"), new[] { EdgeKind.Contains, EdgeKind.Calls });
        Assert.True(fromTypeWithContains.HasPath);
        Assert.Contains("C", Names(fromTypeWithContains));
    }

    [Fact]
    public void Honours_the_hop_cap()
    {
        // B sits two calls away from A, so a one-hop cap cannot reach it.
        Assert.False(Engine.GetSubgraphBetween(Id("A"), Id("B"), maxHops: 1).HasPath);
        Assert.True(Engine.GetSubgraphBetween(Id("A"), Id("B"), maxHops: 2).HasPath);
    }
}
