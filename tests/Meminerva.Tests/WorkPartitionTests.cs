using Meminerva.Core.Model;

namespace Meminerva.Tests;

/// <summary>
/// A partition is only useful if three properties hold at once: the shards tile the work exactly (no symbol
/// lost, none done twice), the sizes are predictable before any money is spent, and two processes reading the
/// same graph agree on who owns what. Each is a separate way for a fleet to quietly do the wrong thing.
/// </summary>
public class WorkPartitionTests
{
    /// <summary>
    /// A realistic node: the documentation id carries an "M:" prefix and fully qualified types in its parameter
    /// list, none of which a human or a model would type, so selection must never depend on the raw id alone.
    /// </summary>
    private static GraphNode Node(string ns, string name) => new()
    {
        Id = $"M:{ns}.{name}(System.Int32)",
        Kind = NodeKind.Member,
        Name = name,
        FullName = $"{ns}.{name}(int)",
    };

    private static List<GraphNode> Sample() =>
        Enumerable.Range(0, 23).Select(i => Node($"Shop.Orders.Svc{i % 5}", $"Method{i}")).ToList();

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    public void Shards_tile_the_work_exactly_once(int count)
    {
        var all = Sample();
        var ids = new List<string>();
        var sizes = new List<int>();

        for (var k = 0; k < count; k++)
        {
            var slice = new WorkPartition { ShardIndex = k, ShardCount = count }.Select(all);
            sizes.Add(slice.Count);
            ids.AddRange(slice.Select(n => n.Id));
        }

        Assert.Equal(all.Count, ids.Count);                                      // nothing lost
        Assert.Equal(all.Count, ids.Distinct().Count());                          // nothing done twice
        Assert.Equal(all.Select(n => n.Id).OrderBy(x => x), ids.OrderBy(x => x)); // and it is the same work
        Assert.True(sizes.Max() - sizes.Min() <= 1, $"unbalanced shards: {string.Join(',', sizes)}");
    }

    [Fact]
    public void Ownership_survives_a_different_enumeration_order()
    {
        // Two workers deserialize one graph into dictionaries that enumerate differently. Ordering by id is what
        // makes them agree; ordering by enumeration order would hand the same symbol to two of them.
        var forward = Sample();
        var backward = Enumerable.Reverse(forward).ToList();

        for (var k = 0; k < 3; k++)
        {
            var a = new WorkPartition { ShardIndex = k, ShardCount = 3 }.Select(forward).Select(n => n.Id);
            var b = new WorkPartition { ShardIndex = k, ShardCount = 3 }.Select(backward).Select(n => n.Id);
            Assert.Equal(a, b);
        }
    }

    [Fact]
    public void Only_filters_before_it_splits()
    {
        var all = Sample();
        Assert.Empty(new WorkPartition { Only = "Genelife.Api.*" }.Select(all));  // matches nothing, not everything

        var mixed = new List<GraphNode>
        {
            Node("Genelife.Api.Endpoints", "Me"),
            Node("Genelife.Api.Auth", "GetPlayerId"),
            Node("Genelife.Api.Economy", "Pay"),
            Node("Genelife.Domain", "Wallet"),
        };
        var kept = new WorkPartition { Only = "Genelife.Api.*" }.Select(mixed);
        Assert.Equal(3, kept.Count);
        Assert.DoesNotContain(kept, n => n.FullName.StartsWith("Genelife.Domain"));
    }

    [Theory]
    [InlineData("Genelife.Api.*", "Genelife.Api.Endpoints.Me(int)", true)]
    [InlineData("Genelife.Api.*", "Genelife.Domain.Wallet(int)", false)]
    [InlineData("*Wallet*", "Genelife.Domain.Wallet(int)", true)]
    [InlineData("*GetPlayer?d*", "Genelife.Api.Auth.GetPlayerId(int)", true)]
    [InlineData("Genelife.Api", "Genelife.Api.Endpoints.Me(int)", false)]  // no implicit trailing wildcard
    [InlineData("Genelife.Api.*", "genelife.api.endpoints.me(int)", true)] // case-insensitive
    [InlineData("", "anything", true)]
    [InlineData("*", "anything", true)]
    public void Glob_matches_the_way_a_command_line_wildcard_should(string pattern, string text, bool expected) =>
        Assert.Equal(expected, WorkPartition.Glob(pattern, text));

    [Fact]
    public void A_bare_name_selects_by_name_not_by_documentation_id()
    {
        // "Wallet" is the natural thing for a human (or a model) to type, and the id it lives under begins
        // "M:Genelife.Domain." - so selection has to consult the bare name too, or every pattern needs a prefix.
        var all = Sample().Append(Node("Genelife.Domain", "Wallet")).ToList();

        var byName = new WorkPartition { Only = "Wallet" }.Select(all);
        Assert.Single(byName);
        Assert.StartsWith("Genelife.Domain.Wallet", byName[0].FullName);

        // The same symbol is reachable by namespace prefix, again without the M: prefix.
        Assert.Single(new WorkPartition { Only = "Genelife.Domain.*" }.Select(all));
    }

    [Fact]
    public void An_impossible_shard_is_rejected_rather_than_silently_emptied()
    {
        Assert.False(new WorkPartition { ShardIndex = 4, ShardCount = 4 }.IsValid);
        Assert.False(new WorkPartition { ShardIndex = -1, ShardCount = 4 }.IsValid);
        Assert.False(new WorkPartition { ShardIndex = 0, ShardCount = 0 }.IsValid);
        Assert.True(new WorkPartition { ShardIndex = 3, ShardCount = 4 }.IsValid);
    }

    [Fact]
    public void Doing_everything_costs_nothing_extra()
    {
        Assert.True(WorkPartition.All.TakesEverything);
        Assert.True(new WorkPartition { ShardCount = 1, Only = null }.TakesEverything);
        Assert.False(new WorkPartition { Only = "Wallet" }.TakesEverything);
        Assert.False(new WorkPartition { ShardCount = 2 }.TakesEverything);

        // A single shard must not drop or duplicate anything. It does sort by id, which is the point: the order
        // is then a property of the graph rather than of the dictionary that happened to enumerate it.
        var all = Sample();
        Assert.Equal(
            all.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal),
            new WorkPartition().Select(all).Select(n => n.Id));
    }
}
