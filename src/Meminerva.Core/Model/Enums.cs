namespace Meminerva.Core.Model;

/// <summary>Kind of entity represented by a graph node.</summary>
public enum NodeKind
{
    Assembly,
    Project,
    Namespace,
    Type,
    Member,
    Parameter,
    Attribute,
    DomainConcept,
}

/// <summary>C# type flavour for <see cref="NodeKind.Type"/> nodes.</summary>
public enum TypeKind
{
    Class,
    Interface,
    Struct,
    Record,
    Enum,
    Delegate,
    Unknown,
}

/// <summary>Relationship kind for graph edges.</summary>
public enum EdgeKind
{
    /// <summary>Structural containment (project -> namespace -> type -> member).</summary>
    Contains,

    /// <summary>Resolved call / object construction. The core "usage" edge.</summary>
    Calls,

    Inherits,
    Implements,
    Overrides,

    /// <summary>References a type (field/param/return/local).</summary>
    UsesType,
    ReturnsType,
    HasParameter,
    DecoratedWith,

    /// <summary>Summary node describes an owning symbol.</summary>
    Describes,

    /// <summary>Type/member realizes an extracted domain concept.</summary>
    ImplementsConcept,

    /// <summary>Member touches a domain concept.</summary>
    InvokesConcept,

    /// <summary>Domain concept containment / membership.</summary>
    PartOf,

    /// <summary>
    /// A read/write reference to a field, property, event or method group that is NOT a call.
    /// C# property reads and field access are not invocations, so without this edge "usage"
    /// is limited to call sites. Appended last so persisted enum values keep their meaning.
    /// </summary>
    References,
}

/// <summary>Where a fact came from. Keeps compiler truth separable from inference.</summary>
public enum Provenance
{
    /// <summary>Extracted by Roslyn: exact, ground truth.</summary>
    Compiler,

    /// <summary>Derived by a deterministic heuristic.</summary>
    Heuristic,

    /// <summary>Produced by a language model.</summary>
    Llm,

    /// <summary>Authored by a human (e.g. XML doc comment tagging).</summary>
    Human,
}

/// <summary>Abstraction level of a generated summary.</summary>
public enum SummaryLayer
{
    /// <summary>Signature-level facts: parameters, return, modifiers.</summary>
    Technical,

    /// <summary>How it is implemented: callees, algorithm, dependencies.</summary>
    Implementation,

    /// <summary>Business meaning / capability, derived from the neighborhood.</summary>
    Domain,

    /// <summary>Cross-cutting role (handler, repository, orchestration, ...).</summary>
    Role,

    /// <summary>Synthesized from children (type -> members, namespace -> types).</summary>
    Rollup,
}
