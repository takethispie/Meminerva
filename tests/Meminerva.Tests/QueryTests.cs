using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Query;
using Meminerva.Tests.Fixtures;

namespace Meminerva.Tests;

public class QueryTests
{
    private static readonly CodeGraph Graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create(), "SampleShop");
    private static readonly MemoryQueryEngine Engine = new(Graph);

    private static GraphNode Find(string name) => Graph.Nodes.Values.First(n => n.Name == name);

    [Fact]
    public void FindSymbol_ranks_exact_name_first()
    {
        var hits = Engine.FindSymbol("PlaceOrder");
        Assert.NotEmpty(hits);
        Assert.Equal("PlaceOrder", hits[0].Node.Name);
    }

    [Fact]
    public void GetCallees_returns_resolved_targets()
    {
        var callees = Engine.GetCallees(Find("PlaceOrder").Id).Select(n => n.Name).ToList();
        Assert.Contains("Charge", callees);
        Assert.Contains("Notify", callees);
    }

    [Fact]
    public void GetCallers_returns_dependents()
    {
        var callers = Engine.GetCallers("M:Shop.Orders.OrderService.Charge(System.Decimal)").Select(n => n.Name).ToList();
        Assert.Contains("PlaceOrder", callers);
    }

    [Fact]
    public void GetImplementations_finds_implementing_type()
    {
        var impls = Engine.GetImplementations(Find("IPaymentGateway").Id).Select(n => n.Name).ToList();
        Assert.Contains("OrderService", impls);
    }

    [Fact]
    public void GetMembers_returns_type_members()
    {
        var members = Engine.GetMembers(Find("OrderService").Id).Select(n => n.Name).ToList();
        Assert.Contains("PlaceOrder", members);
        Assert.Contains("Charge", members);
    }

    [Fact]
    public void GetUsage_returns_call_sites()
    {
        var usage = Engine.GetUsage(Find("Notify").Id).Select(n => n.Name).ToList();
        Assert.Contains("PlaceOrder", usage);
    }

    [Fact]
    public void GetUsage_includes_field_references_not_only_call_sites()
    {
        // Before References edges existed this returned nothing for a field.
        var usage = Engine.GetUsage("F:Shop.Orders.OrderService._notifier").Select(n => n.Name).ToList();

        Assert.Contains("PlaceOrder", usage);
    }

}
