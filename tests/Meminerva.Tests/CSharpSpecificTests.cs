using Meminerva.Core.Model;
using Meminerva.Indexing;
using Meminerva.Tests.Fixtures;
using System.Linq;
using Xunit;

namespace Meminerva.Tests;

/// <summary>
/// Facts that only exist because the indexed language is C#: the synthesized entry point of a file
/// with top-level statements, and where an edge's source goes when the code that makes the call is
/// not itself an indexed symbol.
/// </summary>
public class CSharpSpecificTests
{
    /// <summary>
    /// One file exercising every shape whose enclosing symbol used to have no node: top-level
    /// statements, a lambda, a local function inside them, and a property getter.
    /// </summary>
    private const string TopLevelProgram = """
        var service = new Service();
        service.Run(1);
        service.Handler = () => service.Run(2);
        Helper(3);
        static void Helper(int n) { new Service().Run(n); }

        public sealed class Service
        {
            public System.Action? Handler { get; set; }
            public int Value => Compute();
            private static int Compute() => 7;
            public void Run(int value) => Handler?.Invoke();
        }
        """;

    private static CodeGraph Index() =>
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.CreateConsole(TopLevelProgram), "TopLevelSample");

    private static GraphNode Node(CodeGraph graph, string name, NodeKind kind) =>
        graph.Nodes.Values.Single(n => n.Name == name && n.Kind == kind);

    [Fact]
    public void Top_level_statements_expose_their_entry_point()
    {
        var graph = Index();

        var entry = graph.Nodes.Values.Single(n => n.Metadata.GetValueOrDefault("syntheticName") == "<Main>$");

        // Named for a reader, not for the compiler, and flagged so the summarizer can say what it is.
        Assert.Equal("Main", entry.Name);
        Assert.Equal(NodeKind.Member, entry.Kind);
        Assert.Equal("True", entry.Metadata["topLevelStatements"]);
        Assert.Equal("True", entry.Metadata["synthetic"]);

        // The type that holds the whole program is no longer memberless.
        var program = Node(graph, "Program", NodeKind.Type);
        Assert.Equal("True", program.Metadata["topLevelStatements"]);
        Assert.Contains(graph.Outgoing(program.Id, EdgeKind.Contains), e => e.TargetId == entry.Id);
    }

    [Fact]
    public void Calls_made_at_the_top_level_are_attributed_to_the_entry_point()
    {
        var graph = Index();
        var entry = graph.Nodes.Values.Single(n => n.Metadata.GetValueOrDefault("syntheticName") == "<Main>$");
        var run = Node(graph, "Run", NodeKind.Member);

        Assert.Contains(graph.Outgoing(entry.Id, EdgeKind.Calls), e => e.TargetId == run.Id);
    }

    [Fact]
    public void A_lambda_and_a_local_function_attribute_to_what_contains_them()
    {
        var graph = Index();
        var entry = graph.Nodes.Values.Single(n => n.Metadata.GetValueOrDefault("syntheticName") == "<Main>$");

        // Both the lambda (`() => service.Run(2)`) and Helper's body call Run; neither the lambda nor
        // the local function is an indexed symbol, so both have to resolve upwards to the top level.
        var callers = graph.Incoming(Node(graph, "Run", NodeKind.Member).Id, EdgeKind.Calls)
            .Select(e => e.SourceId).Distinct().ToList();

        Assert.Contains(entry.Id, callers);
        Assert.All(callers, id => Assert.NotNull(graph.Node(id)));
    }

    [Fact]
    public void A_property_getter_attributes_to_the_property()
    {
        var graph = Index();
        var value = Node(graph, "Value", NodeKind.Member);

        // `public int Value => Compute();` - the getter accessor is not indexed, the property is.
        var compute = Node(graph, "Compute", NodeKind.Member);
        var from   = graph.Outgoing(value.Id, EdgeKind.Calls).Select(e => e.TargetId).ToList();
        var into   = graph.Incoming(compute.Id, EdgeKind.Calls).Select(e => e.SourceId).ToList();
        Assert.True(from.Contains(compute.Id),
            $"outgoing from {value.Id} = [{string.Join(" | ", from)}]; incoming to {compute.Id} = [{string.Join(" | ", into)}]");
    }

    private static CodeGraph IndexNullable(string member, bool enabled = true) =>
        new RoslynCodeIndexer().IndexCompilation(
            TestCompilation.CreateNullable($"public sealed class Cart {{ {member} }}", enabled), "NullableSample");

    [Theory]
    [InlineData("Find", "public string? Find() => null;", "Annotated")]
    [InlineData("Find", "public string Find() => \"\";", "NotAnnotated")]
    [InlineData("Nick", "public string? Nick { get; set; }", "Annotated")]
    [InlineData("Tags", "public string[] Tags = System.Array.Empty<string>();", "NotAnnotated")]
    [InlineData("Changed", "public event System.Action? Changed;", "Annotated")]
    public void A_member_declares_the_nullability_of_what_it_returns_or_holds(string name, string member, string expected)
    {
        var graph = IndexNullable(member);

        Assert.Equal(expected, Node(graph, name, NodeKind.Member).Metadata["nullableReturn"]);
    }

    [Fact]
    public void Without_the_nullable_context_the_project_records_that()
    {
        var graph = IndexNullable("public string Find() => \"\";", enabled: false);

        // Roslyn says NotAnnotated either way, so the member alone cannot separate "declared non-null"
        // from "this project never opted in" - which is exactly why the project records the context the
        // compiler actually used.
        // None is not "non-null": it says the compiler was oblivious, so an absent "?" promised nothing.
        Assert.Equal("Disable", graph.NodesOfKind(NodeKind.Project).Single().Metadata["nullableContext"]);
        Assert.Equal("None", Node(graph, "Find", NodeKind.Member).Metadata["nullableReturn"]);
    }

    [Fact]
    public void A_parameter_carries_its_own_nullability()
    {
        var graph = IndexNullable("public void Add(string? note, string id) { }");
        var add = Node(graph, "Add", NodeKind.Member);

        var parameters = graph.Outgoing(add.Id, EdgeKind.HasParameter)
            .Select(e => graph.Node(e.TargetId)!)
            .ToDictionary(n => n.Name, n => n.Metadata["nullable"]);

        Assert.Equal("Annotated", parameters["note"]);
        Assert.Equal("NotAnnotated", parameters["id"]);
    }

    [Fact]
    public void The_project_records_the_nullable_context_the_compiler_used()
    {
        var graph = IndexNullable("public string Find() => \"\";");

        Assert.Equal("Enable", graph.NodesOfKind(NodeKind.Project).Single().Metadata["nullableContext"]);
    }

    [Fact]
    public void Changing_an_annotation_invalidates_the_summary()
    {
        // The bug: "string" and "string?" both resolve to T:System.String, so the node id, the edge set
        // and the body were identical and a stored summary survived a change to the member's contract.
        var before = Node(IndexNullable("public string Find() => null;"), "Find", NodeKind.Member);
        var after = Node(IndexNullable("public string? Find() => null;"), "Find", NodeKind.Member);

        Assert.NotEqual(before.SourceHash, after.SourceHash);
    }

    private static CodeGraph IndexDocumented(string source) =>
        new RoslynCodeIndexer().IndexCompilation(TestCompilation.CreateDocumented(source), "DocSample");

    [Fact]
    public void A_see_cref_becomes_an_edge_the_compiler_resolved()
    {
        var graph = IndexDocumented("""
            public sealed class Ledger
            {
                /// <summary>Charges the customer. See <see cref="Refund"/>.</summary>
                public void Charge() { }

                public void Refund() { }
            }
            """);

        var charge = Node(graph, "Charge", NodeKind.Member);
        var refund = Node(graph, "Refund", NodeKind.Member);
        var edge = graph.Outgoing(charge.Id, EdgeKind.References).Single(e => e.TargetId == refund.Id);

        // The author stated the link, the compiler resolved it. No LLM and no heuristic is involved.
        Assert.Equal(Provenance.Human, edge.Provenance);
        Assert.Contains("see", edge.Evidence);
    }

    [Fact]
    public void A_cref_left_no_hole_in_the_prose()
    {
        var graph = IndexDocumented("""
            /// <summary>Wraps a <see cref="Ledger"/> for a transaction.</summary>
            public sealed class Session
            {
            }

            public sealed class Ledger
            {
            }
            """);

        // Stripping tags alone turned this into "Wraps a  for a transaction", which is what the
        // summarizer would then have been reading.
        Assert.Contains("Wraps a Ledger for a transaction", Node(graph, "Session", NodeKind.Type).Documentation);
    }

    [Fact]
    public void A_type_doc_comment_contributes_edges_too()
    {
        // Types carry doc comments as readily as members do, and a cref on one is the same resolved fact.
        var graph = IndexDocumented("""
            /// <summary>Wraps a <see cref="Ledger"/> for the duration of a transaction.</summary>
            public sealed class Session
            {
            }

            public sealed class Ledger
            {
            }
            """);

        var session = Node(graph, "Session", NodeKind.Type);
        var ledger = Node(graph, "Ledger", NodeKind.Type);

        Assert.Contains(graph.Outgoing(session.Id, EdgeKind.References), e => e.TargetId == ledger.Id && e.Provenance == Provenance.Human);
    }

    [Fact]
    public void An_exception_tag_records_the_throw_contract()
    {
        var graph = IndexDocumented("""
            public sealed class Ledger
            {
                /// <exception cref="System.InvalidOperationException">when already closed.</exception>
                public void Close() { }
            }
            """);

        var close = Node(graph, "Close", NodeKind.Member);

        // C# carries no symbol for "what can this throw" - it exists only in the doc comment. The fact is
        // recorded even though System.InvalidOperationException is outside the graph and gets no edge.
        Assert.Equal("InvalidOperationException", close.Metadata["throws"]);
        Assert.DoesNotContain(graph.Outgoing(close.Id, EdgeKind.References), e => e.Provenance == Provenance.Human);
    }

    [Fact]
    public void Inheritdoc_resolves_to_the_member_it_overrides()
    {
        var graph = IndexDocumented("""
            public abstract class Payment
            {
                /// <summary>Takes the money. Idempotent for the same reference.</summary>
                public abstract void Take();
            }

            public sealed class Card : Payment
            {
                /// <inheritdoc/>
                public override void Take() { }
            }
            """);

        var cardTake = graph.Nodes.Values.Single(n => n.Id == "M:Card.Take");

        Assert.Equal("M:Payment.Take", cardTake.Metadata["inheritdocFrom"]);
        Assert.Contains("Idempotent", cardTake.Metadata["inheritedDoc"]);
    }

    [Fact]
    public void Inheritdoc_resolves_for_an_interface_implementation()
    {
        // The common shape in real C#: no override at all, just an interface member somewhere else.
        var graph = IndexDocumented("""
            public interface IClock
            {
                /// <summary>Returns the current instant, in UTC.</summary>
                System.DateTime Now();
            }

            public sealed class Clock : IClock
            {
                /// <inheritdoc/>
                public System.DateTime Now() => System.DateTime.UtcNow;
            }
            """);

        var impl = graph.Nodes.Values.Single(n => n.Id == "M:Clock.Now");

        Assert.Equal("M:IClock.Now", impl.Metadata["inheritdocFrom"]);
        Assert.Contains("UTC", impl.Metadata["inheritedDoc"]);
    }

    [Fact]
    public void No_edge_source_is_missing_from_the_graph()
    {
        // The invariant the entry-point fix restores: an edge from an id with no node is unusable by
        // every query the layer offers, whatever the query asks. 40% of the edges on this repository
        // were in that state.
        var graph = Index();

        var orphans = graph.Edges
            .Where(e => graph.Node(e.SourceId) is null)
            .Select(e => e.SourceId).Distinct().ToList();

        Assert.Empty(orphans);
    }

    [Fact]
    public void A_call_to_an_extension_method_lands_on_the_declaration_not_on_a_phantom_id()
    {
        // `text.WordCount()` binds to a *reduced* extension method. Roslyn reports a reduced method's
        // documentation id WITHOUT its parameter list while the declaration reports one WITH it, so keying a
        // call edge on the call-site symbol produced an id that no node carries - unqueryable by callers,
        // callees or between. On one real solution that silently hid 76 extension-method calls.
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create("ExtSample", """
            namespace Ext;

            public static class Strings
            {
                public static int WordCount(this string text) => text.Split(' ').Length;
            }

            public class Caller
            {
                public int Count(string s) => s.WordCount();
            }
            """), "ExtSample");

        var wordCount = graph.Nodes.Values.First(n => n.Name == "WordCount");
        var callers = graph.Edges
            .Where(e => e.Kind == EdgeKind.Calls && e.TargetId == wordCount.Id)
            .Select(e => graph.Node(e.SourceId)?.Name)
            .ToList();

        Assert.Contains("Count", callers);

        // And nothing should be pointing at a parameter-less phantom of the same method.
        Assert.DoesNotContain(graph.Edges, e => e.TargetId == "M:Ext.Strings.WordCount");
    }

    [Fact]
    public void A_call_to_a_compiler_generated_constructor_legitimately_has_no_node()
    {
        // `new Wallet()` on a struct that declares only `Wallet(Money)` binds to the compiler-generated
        // parameterless constructor. Its documentation id is `M:Ns.Type.#ctor` - no parameter list - which is a
        // DIFFERENT symbol from the declared `#ctor(Args)`, and legitimately not a node, exactly like a
        // framework member.
        //
        // This is the trap in treating "an edge target with no node" as a defect: here it is correct, whereas
        // for a reduced extension method the same *symptom* was a real bug. Two causes, one shape - diagnose
        // the cause before "fixing" the symptom, or a heuristic that flags the first will rewrite the second.
        var graph = new RoslynCodeIndexer().IndexCompilation(TestCompilation.Create("StructSample", """
            namespace S;

            public struct Money
            {
                public decimal Amount;
            }

            public struct Wallet
            {
                public Wallet(Money balance) => Balance = balance;

                public Money Balance;
            }

            public class Caller
            {
                public Wallet Make() => new Wallet();
            }
            """), "StructSample");

        // The declared constructor is a node...
        Assert.NotNull(graph.Node("M:S.Wallet.#ctor(S.Money)"));

        // ...while the call made without arguments targets the implicit one, which is not - and that is right.
        var implicitCalls = graph.Edges
            .Where(e => e.Kind == EdgeKind.Calls && e.TargetId == "M:S.Wallet.#ctor")
            .ToList();
        Assert.NotEmpty(implicitCalls);
        Assert.Null(graph.Node("M:S.Wallet.#ctor"));
        Assert.Contains(implicitCalls, e => graph.Node(e.SourceId)?.Name == "Make");
    }
}

