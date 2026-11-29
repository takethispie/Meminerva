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
    public void A_bare_name_resolves_to_its_symbol()
    {
        var resolved = Engine.ResolveSymbol("PlaceOrder");

        Assert.True(resolved.IsResolved);
        Assert.Equal("M:Shop.Orders.OrderService.PlaceOrder(System.Decimal)", resolved.Node!.Id);
    }

    [Fact]
    public void A_name_qualified_by_its_type_resolves()
    {
        var resolved = Engine.ResolveSymbol("OrderService.PlaceOrder");

        Assert.True(resolved.IsResolved);
        Assert.Equal("PlaceOrder", resolved.Node!.Name);
    }

    [Fact]
    public void An_exact_id_still_resolves()
    {
        var id = Find("PlaceOrder").Id;

        Assert.Equal(id, Engine.ResolveSymbol(id).Node!.Id);
    }

    [Fact]
    public void An_ambiguous_name_comes_back_as_candidates_never_as_a_guess()
    {
        // The fixture declares Notify on both the interface and its implementation, which is ordinary C#.
        var resolved = Engine.ResolveSymbol("Notify");

        Assert.False(resolved.IsResolved);
        Assert.True(resolved.IsAmbiguous);
        Assert.Equal(2, resolved.Candidates.Count);
        Assert.Contains(resolved.Candidates, c => c.Id.StartsWith("M:Shop.Orders.INotifier.Notify", StringComparison.Ordinal));
        Assert.Contains(resolved.Candidates, c => c.Id.StartsWith("M:Shop.Orders.EmailNotifier.Notify", StringComparison.Ordinal));
        // The message has to be actionable on its own - the caller fixes it without another round trip.
        Assert.Contains("INotifier.Notify", resolved.CandidateList());
    }

    [Fact]
    public void An_unknown_name_is_reported_as_not_found_not_as_ambiguous()
    {
        var resolved = Engine.ResolveSymbol("NoSuchSymbolAnywhere");

        Assert.True(resolved.IsNotFound);
        Assert.False(resolved.IsAmbiguous);
        Assert.Empty(resolved.CandidateList());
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
