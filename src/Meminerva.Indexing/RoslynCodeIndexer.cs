using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Meminerva.Core.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;

namespace Meminerva.Indexing;

/// <summary>
/// Builds a <see cref="CodeGraph"/> from C# using Roslyn. Structure is compiler-exact;
/// nothing here is inferred by an LLM.
/// </summary>
public sealed class RoslynCodeIndexer : ICodeIndexer
{
    private static readonly Regex XmlTag = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>A self-closing &lt;see cref="..."/&gt;, which carries a name but no inner text.</summary>
    private static readonly Regex CrefTag = new(@"<(?:see|seealso)\s+cref=""([^""]+)""\s*/>", RegexOptions.Compiled);

    /// <summary>Index a .sln / .csproj on disk, or a directory containing exactly one of them.</summary>
    public async Task<CodeGraph> IndexAsync(string solutionOrProjectPath, IndexingOptions? options = null, CancellationToken ct = default)
    {
        MSBuildBootstrap.EnsureRegistered();
        var resolved = ResolveTarget(solutionOrProjectPath);
        return await IndexWithMSBuildAsync(resolved, options ?? new IndexingOptions(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts a .sln / .csproj, or a directory holding exactly one of them, so "index this
    /// folder" does the obvious thing instead of failing with a confusing extension error.
    /// </summary>
    public static string ResolveTarget(string path)
    {
        if (!Directory.Exists(path)) return path;

        var full = Path.GetFullPath(path);
        var solutions = Directory.EnumerateFiles(full, "*.sln", SearchOption.TopDirectoryOnly).ToList();
        if (solutions.Count == 1) return solutions[0];

        var projects = Directory.EnumerateFiles(full, "*.csproj", SearchOption.TopDirectoryOnly).ToList();
        if (projects.Count == 1) return projects[0];

        // .slnx (the .NET 10 default) cannot be opened by MSBuildWorkspace - say so explicitly.
        if (solutions.Count == 0 && projects.Count == 0
            && Directory.EnumerateFiles(full, "*.slnx", SearchOption.TopDirectoryOnly).Any())
        {
            throw new FileNotFoundException(
                $"'{full}' contains only a .slnx, which MSBuildWorkspace cannot open. " +
                "Create a classic solution with: dotnet new sln --format sln");
        }

        throw new FileNotFoundException(
            $"'{full}' contains {solutions.Count} solution(s) and {projects.Count} project(s) at the top level; pass one explicitly.");
    }

    // Kept separate + NoInlining so MSBuild types are not touched before registration.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<CodeGraph> IndexWithMSBuildAsync(string path, IndexingOptions options, CancellationToken ct)
    {
        var graph = new CodeGraph { Root = Path.GetFullPath(path) };
        using var workspace = MSBuildWorkspace.Create(WorkspaceProperties());

        // Without this, a project that fails to load is silently skipped and the graph simply
        // comes back smaller - the worst failure mode, because nothing looks wrong.
        workspace.RegisterWorkspaceFailedHandler(e =>
            graph.Diagnostics.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}"));

        var solution = await OpenAsync(workspace, path, ct).ConfigureAwait(false);

        foreach (var project in solution.Projects.Where(p => WorkPartition.Glob(options?.Projects, p.Name)))
        {
            ct.ThrowIfCancellationRequested();
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null)
            {
                graph.Diagnostics.Add($"Skipped project '{project.Name}': MSBuild produced no compilation.");
                continue;
            }

            IndexCompilationCore(graph, compilation, project.Name, options);
        }

        DiscloseProjectFilter(graph, solution, options);

        // Workspace failures repeat once per document in the failing project.
        graph.Diagnostics = graph.Diagnostics.Distinct().ToList();
        graph.RebuildIndexes();
        return graph;
    }

    /// <summary>
    /// A filtered index is a partial index, and partial indexes have to say so. A graph that silently covers
    /// three of nine projects makes "0 callers" and "no path" look like facts about the code rather than facts
    /// about the index - the plausible-wrong-answer failure this layer exists to prevent.
    /// </summary>
    private static void DiscloseProjectFilter(CodeGraph graph, Solution solution, IndexingOptions? options)
    {
        if (string.IsNullOrWhiteSpace(options?.Projects)) return;

        var total = solution.Projects.Count();
        var kept = solution.Projects.Count(p => WorkPartition.Glob(options.Projects, p.Name));
        graph.Diagnostics.Add(
            $"PARTIAL INDEX: --only \"{options.Projects}\" selected {kept} of {total} projects. Symbols outside " +
            "the filter are absent, so their callers, callees and paths read as missing rather than unknown.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<Solution> OpenAsync(MSBuildWorkspace workspace, string path, CancellationToken ct)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".sln" or ".slnx")
            return await workspace.OpenSolutionAsync(path, cancellationToken: ct).ConfigureAwait(false);

        var project = await workspace.OpenProjectAsync(path, cancellationToken: ct).ConfigureAwait(false);
        return project.Solution;
    }

    /// <summary>
    /// Re-index only <paramref name="changedFiles"/>, seeded from a previous graph. Untouched files
    /// keep their nodes, edges and summaries; changed files are dropped and re-extracted. Mutates
    /// and returns <paramref name="previous"/>.
    /// </summary>
    public async Task<CodeGraph> IndexIncrementalAsync(
        string solutionOrProjectPath,
        CodeGraph previous,
        IReadOnlyCollection<string> changedFiles,
        IndexingOptions? options = null,
        CancellationToken ct = default)
    {
        MSBuildBootstrap.EnsureRegistered();
        var resolved = ResolveTarget(solutionOrProjectPath);
        return await IndexIncrementalWithMSBuildAsync(resolved, previous, changedFiles, options ?? new IndexingOptions(), ct)
            .ConfigureAwait(false);
    }

    // Kept separate + NoInlining so MSBuild types are not touched before registration.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<CodeGraph> IndexIncrementalWithMSBuildAsync(
        string path, CodeGraph graph, IReadOnlyCollection<string> changedFiles, IndexingOptions options, CancellationToken ct)
    {
        var changed = ToPathSet(changedFiles)!;
        graph.Root = Path.GetFullPath(path);
        var symbolsBefore = IdsInFiles(graph, changed);
        DropChangedFileState(graph, changed);

        using var workspace = MSBuildWorkspace.Create(WorkspaceProperties());
        workspace.RegisterWorkspaceFailedHandler(e =>
            graph.Diagnostics.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}"));

        var solution = await OpenAsync(workspace, path, ct).ConfigureAwait(false);

        foreach (var project in solution.Projects.Where(p => WorkPartition.Glob(options?.Projects, p.Name)))
        {
            ct.ThrowIfCancellationRequested();
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null)
            {
                graph.Diagnostics.Add($"Skipped project '{project.Name}': MSBuild produced no compilation.");
                continue;
            }

            IndexCompilationCore(graph, compilation, project.Name, options, changed);
        }

        // A renamed or deleted symbol leaves incoming edges from untouched files pointing at an id
        // that no longer exists. Say so rather than present an incremental graph as exact.
        var vanished = symbolsBefore.Except(IdsInFiles(graph, changed)).Count();
        if (vanished > 0)
        {
            graph.Diagnostics.Add(
                $"Incremental index: {vanished} symbol(s) in changed files no longer exist; incoming " +
                "edges from untouched files may be stale. Run a full index for an exact graph.");
        }

        graph.Diagnostics = graph.Diagnostics.Distinct().ToList();
        graph.RebuildIndexes();
        return graph;
    }

    /// <summary>
    /// Index an in-memory compilation. This is the shared engine and the seam tests use
    /// (no MSBuild, fast and deterministic). Pass <paramref name="changedFiles"/> with a
    /// <paramref name="seed"/> to re-extract only part of the tree.
    /// </summary>
    public CodeGraph IndexCompilation(
        Compilation compilation,
        string rootName = "compilation",
        IndexingOptions? options = null,
        IReadOnlyCollection<string>? changedFiles = null,
        CodeGraph? seed = null)
    {
        var graph = seed ?? new CodeGraph { Root = rootName };
        graph.Root = rootName;

        var changed = ToPathSet(changedFiles);
        if (changed is not null) DropChangedFileState(graph, changed);

        IndexCompilationCore(graph, compilation, rootName, options ?? new IndexingOptions(), changed);
        graph.RebuildIndexes();
        return graph;
    }

    /// <summary>Absolute, forward-slashed form, so manifest paths and Roslyn paths compare equal.</summary>
    public static string NormalizePath(string path) => Path.GetFullPath(path).Replace('\\', '/');

    private static IReadOnlySet<string>? ToPathSet(IReadOnlyCollection<string>? files) =>
        files is null ? null : new HashSet<string>(files.Select(NormalizePath), StringComparer.OrdinalIgnoreCase);

    /// <summary>Ids of the type/member/parameter nodes declared in the given files.</summary>
    private static HashSet<string> IdsInFiles(CodeGraph graph, IReadOnlySet<string> files) =>
        graph.Nodes.Values
            .Where(n => n.Kind is NodeKind.Type or NodeKind.Member or NodeKind.Parameter)
            .Where(n => !string.IsNullOrEmpty(n.SourceFile) && files.Contains(NormalizePath(n.SourceFile!)))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Removes the nodes (and their summaries) declared in changed files, plus every edge those
    /// files <em>own</em>, so they can be re-extracted from scratch.
    /// </summary>
    /// <remarks>
    /// Edges are dropped by SOURCE, never by target. An edge from an untouched file into a changed
    /// one is still derived from unchanged source and remains valid while the target symbol keeps
    /// its id; dropping it by target loses it permanently, because the untouched file is never
    /// re-walked. (Measured: dropping by target lost every incoming edge to the changed file.)
    /// </remarks>
    private static void DropChangedFileState(CodeGraph graph, IReadOnlySet<string> changed)
    {
        var doomed = IdsInFiles(graph, changed);
        if (doomed.Count == 0) return;

        foreach (var id in doomed)
        {
            graph.Nodes.Remove(id);
            foreach (var key in graph.Summaries.Values.Where(s => s.OwnerId == id).Select(s => s.Key).ToList())
                graph.Summaries.Remove(key);
        }

        graph.Edges.RemoveAll(e => doomed.Contains(e.SourceId));
        graph.RebuildIndexes();
    }

    private static bool InChangedFiles(ISymbol symbol, IReadOnlySet<string>? changed)
    {
        if (changed is null) return true;
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource) continue;
            var path = location.SourceTree?.FilePath;
            if (!string.IsNullOrEmpty(path) && changed.Contains(NormalizePath(path))) return true;
        }
        return false;
    }

    private static void IndexCompilationCore(CodeGraph graph, Compilation compilation, string projectName, IndexingOptions options, IReadOnlySet<string>? changed = null)
    {
        var assemblyId = SymbolIds.Assembly(projectName);
        var projectId = SymbolIds.Project(projectName);
        graph.AddNode(new GraphNode { Id = assemblyId, Kind = NodeKind.Assembly, Name = projectName, FullName = compilation.AssemblyName ?? projectName });
        graph.AddNode(new GraphNode
        {
            Id = projectId,
            Kind = NodeKind.Project,
            Name = projectName,
            FullName = compilation.AssemblyName ?? projectName,
            AssemblyName = compilation.AssemblyName,
            // Taken from the compilation rather than parsed out of the .csproj: this is the context the
            // compiler used, including anything an MSBuild property set along the way.
            Metadata = { ["nullableContext"] = compilation.Options.NullableContextOptions.ToString() },
        });
        graph.AddEdge(new GraphEdge { SourceId = assemblyId, TargetId = projectId, Kind = EdgeKind.Contains });

        var global = compilation.Assembly.GlobalNamespace;
        foreach (var ns in global.GetNamespaceMembers())
            VisitNamespace(graph, ns, projectId, options, changed);
        foreach (var type in global.GetTypeMembers())
            VisitType(graph, type, projectId, options, changed);

        // Reference pass: resolve call sites with the semantic model. Incrementally, only changed
        // trees are re-walked - untouched files keep the edges extracted for them previously.
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (changed is not null
                && (string.IsNullOrEmpty(tree.FilePath) || !changed.Contains(NormalizePath(tree.FilePath))))
            {
                continue;
            }

            var model = compilation.GetSemanticModel(tree);
            var walker = new ReferenceWalker(graph, model);
            walker.Visit(tree.GetRoot());
        }

        FinalizeHashes(graph);
    }

    private static void VisitNamespace(CodeGraph graph, INamespaceSymbol ns, string parentId, IndexingOptions options, IReadOnlySet<string>? changed = null)
    {
        if (ns.IsGlobalNamespace) return;
        var id = SymbolIds.Namespace(ns.ToDisplayString());
        graph.AddNode(new GraphNode { Id = id, Kind = NodeKind.Namespace, Name = ns.Name, FullName = ns.ToDisplayString() });
        graph.AddEdge(new GraphEdge { SourceId = parentId, TargetId = id, Kind = EdgeKind.Contains });

        foreach (var nested in ns.GetNamespaceMembers())
            VisitNamespace(graph, nested, id, options, changed);
        foreach (var type in ns.GetTypeMembers())
            VisitType(graph, type, id, options, changed);
    }

    private static void VisitType(CodeGraph graph, INamedTypeSymbol type, string parentId, IndexingOptions options, IReadOnlySet<string>? changed = null)
    {
        if (type.IsImplicitlyDeclared) return;
        // Covers every declaring file, so a partial type is re-extracted if any part changed.
        if (!InChangedFiles(type, changed)) return;

        var id = SymbolIdFactory.For(type);
        var node = new GraphNode
        {
            Id = id,
            Kind = NodeKind.Type,
            Name = type.Name,
            FullName = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            Namespace = type.ContainingNamespace?.IsGlobalNamespace == true ? null : type.ContainingNamespace?.ToDisplayString(),
            AssemblyName = type.ContainingAssembly?.Name,
            SourceFile = FirstFile(type),
            Line = FirstLine(type),
            Documentation = TrimmedDoc(type.GetDocumentationCommentXml()),
        };
        node.Metadata["typeKind"] = type.TypeKind.ToString();
        node.Metadata["isAbstract"] = type.IsAbstract.ToString();
        node.Metadata["isStatic"] = type.IsStatic.ToString();
        node.Metadata["isSealed"] = type.IsSealed.ToString();
        node.Metadata["arity"] = type.Arity.ToString();
        if (type.GetMembers().Any(IsTopLevelEntryPoint))
            node.Metadata["topLevelStatements"] = "True";

        graph.AddNode(node);
        graph.AddEdge(new GraphEdge { SourceId = parentId, TargetId = id, Kind = EdgeKind.Contains });

        if (type.BaseType is { SpecialType: not SpecialType.System_Object } baseType && !baseType.IsImplicitlyDeclared)
            graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(baseType), Kind = EdgeKind.Inherits });

        foreach (var iface in type.Interfaces)
            graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(iface), Kind = EdgeKind.Implements });

        foreach (var attr in type.GetAttributes())
            AddAttributeEdge(graph, id, attr);

        AddDocFacts(graph, node, type, options);

        foreach (var member in type.GetMembers())
            VisitMember(graph, member, id, options, changed);

        foreach (var nested in type.GetTypeMembers())
            VisitType(graph, nested, id, options, changed);
    }

    private static void VisitMember(CodeGraph graph, ISymbol member, string typeId, IndexingOptions options, IReadOnlySet<string>? changed = null)
    {
        // The synthesized entry point of a file with top-level statements is implicitly declared,
        // private AND named "<Main>$", so every filter below would drop it. Dropping it left the type
        // holding a program's entire wiring with zero members - and every call made at the top level as
        // an edge from an id with no node, which no query can follow.
        var isEntryPoint = IsTopLevelEntryPoint(member);

        if (member.IsImplicitlyDeclared) return;
        if (member is INamedTypeSymbol) return;
        if (member is IMethodSymbol
            {
                MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet
                    or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.DelegateInvoke
            }) return;
        if (member.Kind is not (SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event)) return;
        if (!options.IncludePrivateMembers && member.DeclaredAccessibility == Accessibility.Private) return;
        if (member.Name.StartsWith("<") && !isEntryPoint) return; // compiler-generated backing members
        if (!InChangedFiles(member, changed)) return;

        var id = SymbolIdFactory.For(member);
        var node = new GraphNode
        {
            Id = id,
            Kind = NodeKind.Member,
            Name = isEntryPoint ? "Main" : member.Name,
            FullName = member.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            Signature = Signature(member),
            Namespace = member.ContainingNamespace?.IsGlobalNamespace == true ? null : member.ContainingNamespace?.ToDisplayString(),
            AssemblyName = member.ContainingAssembly?.Name,
            DeclaringTypeId = typeId,
            SourceFile = FirstFile(member),
            Line = FirstLine(member),
            Documentation = TrimmedDoc(member.GetDocumentationCommentXml()),
        };
        node.Metadata["memberKind"] = member.Kind.ToString();
        node.Metadata["accessibility"] = member.DeclaredAccessibility.ToString();
        if (isEntryPoint)
        {
            node.Metadata["topLevelStatements"] = "True";
            node.Metadata["synthetic"] = "True";
            node.Metadata["syntheticName"] = member.Name;
        }
        if (member is IMethodSymbol { ReturnsVoid: false } or IPropertySymbol or IFieldSymbol or IEventSymbol)
            node.Metadata["nullableReturn"] = Nullability(member);
        if (member is IMethodSymbol m)
        {
            node.Metadata["isStatic"] = m.IsStatic.ToString();
            node.Metadata["isAsync"] = m.IsAsync.ToString();
            node.Metadata["isAbstract"] = m.IsAbstract.ToString();
            node.Metadata["isVirtual"] = m.IsVirtual.ToString();
            node.Metadata["isOverride"] = m.IsOverride.ToString();
            node.Metadata["returnsVoid"] = m.ReturnsVoid.ToString();
        }

        if (member is IFieldSymbol fieldSymbol)
        {
            // Lets the summarizer tell real state from compile-time constants: referencing
            // NodeKind.Member is not "touching state".
            node.Metadata["isConst"] = fieldSymbol.IsConst.ToString();
            node.Metadata["isEnumMember"] = (fieldSymbol.ContainingType?.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum).ToString();
        }

        var excerpt = SourceExcerpt(member);
        node.Metadata["bodyHash"] = Hashing.Stable(SourceNormalizer.Normalize(excerpt));
        node.Metadata["excerpt"] = SourceNormalizer.Truncate(excerpt, options.ExcerptLength);

        graph.AddNode(node);
        graph.AddEdge(new GraphEdge { SourceId = typeId, TargetId = id, Kind = EdgeKind.Contains });

        switch (member)
        {
            case IMethodSymbol method:
                if (method.ReturnType.SpecialType != SpecialType.System_Void)
                    graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(method.ReturnType), Kind = EdgeKind.ReturnsType });
                foreach (var p in method.Parameters)
                {
                    var pid = SymbolIds.Parameter(id, p.Name, p.Ordinal);
                    graph.AddNode(new GraphNode
                    {
                        Id = pid,
                        Kind = NodeKind.Parameter,
                        Name = p.Name,
                        FullName = $"{method.Name}({p.Type.ToDisplayString()})",
                        Signature = p.Type.ToDisplayString(),
                        DeclaringTypeId = typeId,
                        SourceFile = FirstFile(method),
                        Line = FirstLine(method),
                        Metadata = { ["nullable"] = p.Type.NullableAnnotation.ToString() },
                    });
                    graph.AddEdge(new GraphEdge { SourceId = id, TargetId = pid, Kind = EdgeKind.HasParameter });
                    graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(p.Type), Kind = EdgeKind.UsesType });
                }
                if (method.OverriddenMethod is not null)
                    graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(method.OverriddenMethod), Kind = EdgeKind.Overrides });
                break;
            case IFieldSymbol field:
                graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(field.Type), Kind = EdgeKind.UsesType });
                break;
            case IPropertySymbol prop:
                graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(prop.Type), Kind = EdgeKind.UsesType });
                break;
            case IEventSymbol ev:
                graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(ev.Type), Kind = EdgeKind.UsesType });
                break;
        }

        foreach (var attr in member.GetAttributes())
            AddAttributeEdge(graph, id, attr);

        AddDocFacts(graph, node, member, options);
    }

    /// <summary>
    /// The facts an author wrote in the XML doc comment, which the compiler also understands. Roslyn
    /// hands the XML back with crefs already written as node ids, so they attach to the graph directly:
    /// this is the only source of edges with Provenance.Human.
    /// </summary>
    private static void AddDocFacts(CodeGraph graph, GraphNode node, ISymbol documented, IndexingOptions options)
    {
        string? xml;
        try { xml = documented.GetDocumentationCommentXml(); }
        catch (Exception) { return; }
        if (string.IsNullOrWhiteSpace(xml)) return;

        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException ex)
        {
            // Never silent: a doc comment the parser rejects is a fact this graph does not have, and a
            // graph that hides it looks complete when it is not.
            graph.Diagnostics.Add($"doc comment not parsed for {node.Id}: {ex.Message}");
            return;
        }

        var exceptions = new List<string>();
        foreach (var element in doc.Descendants())
        {
            var tag = element.Name.LocalName;
            if (tag is not ("see" or "seealso" or "exception" or "inheritdoc")) continue;

            var cref = (string?)element.Attribute("cref");
            // "!:" is what the compiler emits for a cref it could not resolve. An unresolved reference
            // is not a fact, so it is dropped rather than recorded as a dangling id.
            if (string.IsNullOrWhiteSpace(cref) || cref.StartsWith("!:", StringComparison.Ordinal)) continue;

            graph.AddEdge(new GraphEdge
            {
                SourceId = node.Id,
                TargetId = cref,
                Kind = EdgeKind.References,
                Provenance = Provenance.Human,
                Evidence = $"doc <{tag}>",
            });
            if (tag == "exception") exceptions.Add(ShortName(cref));
        }

        if (exceptions.Count > 0)
            node.Metadata["throws"] = string.Join(", ", exceptions.Distinct());

        if (!doc.Descendants().Any(e => e.Name.LocalName == "inheritdoc")) return;

        var donor = InheritedDocDonor(documented);
        var donorXml = donor?.GetDocumentationCommentXml();
        if (donor is null || string.IsNullOrWhiteSpace(donorXml)) return;

        // The text lives on another member. Handing the summarizer the literal "<inheritdoc/>" leaves it
        // to guess what the member promises, which is the one thing this layer must never do.
        var donorId = SymbolIdFactory.For(donor);
        node.Metadata["inheritdocFrom"] = donorId;
        node.Metadata["inheritedDoc"] = SourceNormalizer.Truncate(TrimmedDoc(donorXml) ?? "", options.ExcerptLength);
        graph.AddEdge(new GraphEdge
        {
            SourceId = node.Id,
            TargetId = donorId,
            Kind = EdgeKind.References,
            Provenance = Provenance.Human,
            Evidence = "doc <inheritdoc>",
        });
    }

    /// <summary>
    /// The member an &lt;inheritdoc/&gt; takes its text from: what this one overrides, or the interface
    /// member it implements. Checked only when a comment actually asks for it.
    /// </summary>
    private static ISymbol? InheritedDocDonor(ISymbol member)
    {
        switch (member)
        {
            case IMethodSymbol { OverriddenMethod: { } overridden }: return overridden;
            case IPropertySymbol { OverriddenProperty: { } property }: return property;
            case IEventSymbol { OverriddenEvent: { } @event }: return @event;
        }

        var containing = member.ContainingType;
        if (containing is null) return null;
        foreach (var iface in containing.AllInterfaces)
            foreach (var candidate in iface.GetMembers())
                if (SymbolEqualityComparer.Default.Equals(containing.FindImplementationForInterfaceMember(candidate), member))
                    return candidate;
        return null;
    }

    private static string ShortName(string docId)
    {
        var text = docId.Length > 2 && docId[1] == ':' ? docId[2..] : docId;
        var cut = text.LastIndexOf('.');
        return cut >= 0 && cut < text.Length - 1 ? text[(cut + 1)..] : text;
    }

    private static void AddAttributeEdge(CodeGraph graph, string sourceId, AttributeData attr)
    {
        if (attr.AttributeClass is null) return;
        graph.AddEdge(new GraphEdge
        {
            SourceId = sourceId,
            TargetId = SymbolIdFactory.For(attr.AttributeClass),
            Kind = EdgeKind.DecoratedWith,
        });
    }

    /// <summary>
    /// Recompute content hashes after the graph is fully built, folding in the call
    /// neighborhood so that a change to a caller/callee invalidates the summary too.
    /// </summary>
    private static void FinalizeHashes(CodeGraph graph)
    {
        // A doc cref can name something outside the graph (a framework type), and the walk records only
        // indexed targets for references. Doing that check here rather than while the nodes are still
        // being built matters: a cref pointing at a member declared later in the same file would
        // otherwise look external and be dropped.
        if (graph.Edges.RemoveAll(e => e.Provenance == Provenance.Human && graph.Node(e.TargetId) is null) > 0)
            graph.RebuildIndexes();

        foreach (var node in graph.NodesOfKind(NodeKind.Member).ToList())
        {
            var bodyHash = node.GetMeta("bodyHash") ?? "";
            // Fold in both call edges and plain references: a property/field usage change is a
            // neighborhood change, and stale summaries are worse than regenerated ones.
            var inRefs = graph.Incoming(node.Id, EdgeKind.Calls).Concat(graph.Incoming(node.Id, EdgeKind.References))
                .Select(e => e.SourceId).Distinct().OrderBy(x => x);
            var outRefs = graph.Outgoing(node.Id, EdgeKind.Calls).Concat(graph.Outgoing(node.Id, EdgeKind.References))
                .Select(e => e.TargetId).Distinct().OrderBy(x => x);
            // Nullability is not in the node id: "string" and "string?" both resolve to T:System.String,
            // so the id, the edge set and the body were all identical and a summary survived a change to
            // what the member accepts or returns. Fold the annotations in.
            var nullable = string.Join(",", graph.Outgoing(node.Id, EdgeKind.HasParameter)
                .Select(e => graph.Node(e.TargetId)?.GetMeta("nullable") ?? ""));
            node.SourceHash = Hashing.Stable(
                $"{bodyHash}|in:{string.Join(",", inRefs)}|out:{string.Join(",", outRefs)}|null:{node.GetMeta("nullableReturn")}({nullable})");
        }

        foreach (var type in graph.NodesOfKind(NodeKind.Type).ToList())
        {
            var memberHashes = graph.Outgoing(type.Id, EdgeKind.Contains)
                .Select(e => graph.Node(e.TargetId))
                .Where(n => n is { Kind: NodeKind.Member })
                .Select(n => n!.SourceHash)
                .OrderBy(x => x);
            type.SourceHash = Hashing.Stable("type|" + string.Join(",", memberHashes));
        }
    }

    /// <summary>
    /// The synthesized entry point Roslyn creates for a file with top-level statements. It is the only
    /// member that is implicitly declared, private and named "&lt;Main&gt;$" all at once, so the name
    /// identifies it by itself.
    /// </summary>
    private static bool IsTopLevelEntryPoint(ISymbol symbol) => symbol is IMethodSymbol { Name: "<Main>$" };

    /// <summary>
    /// The C# nullability annotation of what a member hands back or holds: "Annotated" for a "?",
    /// "NotAnnotated" for its absence, and "None" when the nullable context is off and the compiler is
    /// oblivious. The three are worth keeping apart: only the compiler can tell "declared non-null"
    /// from "this project never opted in", and a reader that conflates them reads an absent "?" as a
    /// promise that was never made.
    /// </summary>
    private static string Nullability(ISymbol member) => member switch
    {
        IMethodSymbol m => m.ReturnNullableAnnotation.ToString(),
        IPropertySymbol p => p.Type.NullableAnnotation.ToString(),
        IFieldSymbol f => f.Type.NullableAnnotation.ToString(),
        IEventSymbol e => e.Type.NullableAnnotation.ToString(),
        _ => NullableAnnotation.None.ToString(),
    };

    /// <summary>
    /// MSBuild global properties for the workspace.
    /// </summary>
    /// <remarks>
    /// NuGet audit findings (NU1901-NU1904: a dependency with a known vulnerability) come back from the
    /// design-time build as a project-load <em>failure</em>, so the whole project is dropped - apart
    /// from a diagnostic, silently. On one real solution that was six projects, including its API
    /// layer, and the graph merely looked thin. An index of symbols is not the place to enforce a
    /// dependency policy.
    /// <para>
    /// Measured against that solution rather than guessed: <c>NuGetAudit=false</c> does <em>not</em>
    /// stop it (the check is not the restore-time audit), and <c>WarningsNotAsErrors</c> does not
    /// either. <c>MSBuildWarningsAsMessages</c> does - and unlike <c>NoWarn</c>, which <em>replaces</em>
    /// a project's own suppression list, it leaves that list alone while demoting only these codes.
    /// </para>
    /// </remarks>
    private static Dictionary<string, string> WorkspaceProperties() => new()
    {
        ["MSBuildWarningsAsMessages"] = "NU1901;NU1902;NU1903;NU1904",
    };

    private static string? FirstFile(ISymbol symbol) =>
        symbol.Locations.Where(l => l.IsInSource).Select(l => l.SourceTree?.FilePath).FirstOrDefault();

    private static int FirstLine(ISymbol symbol)
    {
        var loc = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        return loc is null ? 0 : loc.GetLineSpan().StartLinePosition.Line + 1;
    }

    private static string SourceExcerpt(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().ToString() ?? "";

    private static string? Signature(ISymbol symbol) => symbol switch
    {
        IMethodSymbol m => m.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
        IPropertySymbol p => p.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
        IFieldSymbol f => f.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
        IEventSymbol e => e.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
        _ => symbol.ToDisplayString(),
    };

    private static string? TrimmedDoc(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;

        // A self-closing <see cref="T:X.Y"/> has no text of its own, so stripping tags alone leaves a hole
        // in the sentence: the indexer's own class doc read "Builds a  from C# using Roslyn". The name it
        // points at is the word the author wrote, and it is the part a reader or a summarizer needs back.
        var named = CrefTag.Replace(xml, m => ShortName(m.Groups[1].Value));
        var stripped = XmlTag.Replace(named, " ");
        stripped = Whitespace.Replace(stripped, " ").Trim();
        return string.IsNullOrWhiteSpace(stripped) ? null : stripped;
    }

    /// <summary>Resolves call/construction sites into Calls edges via the semantic model.</summary>
    private sealed class ReferenceWalker : CSharpSyntaxWalker
    {
        private readonly CodeGraph _graph;
        private readonly SemanticModel _model;

        public ReferenceWalker(CodeGraph graph, SemanticModel model)
        {
            _graph = graph;
            _model = model;
        }

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            AddCallEdge(node);
            base.VisitInvocationExpression(node);
        }

        public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            AddCallEdge(node);
            base.VisitObjectCreationExpression(node);
        }

        public override void VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
        {
            AddCallEdge(node);
            base.VisitImplicitObjectCreationExpression(node);
        }

        public override void VisitIdentifierName(IdentifierNameSyntax node)
        {
            // The Name half of `x.Foo` is handled by VisitMemberAccessExpression, and the callee
            // of `Foo(...)` is already recorded as a Calls edge - neither is a plain reference.
            if (node.Parent is MemberAccessExpressionSyntax access && access.Name == node)
            {
                base.VisitIdentifierName(node);
                return;
            }
            if (node.Parent is InvocationExpressionSyntax invocation && invocation.Expression == node)
            {
                base.VisitIdentifierName(node);
                return;
            }
            AddReferenceEdge(node);
            base.VisitIdentifierName(node);
        }

        public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            // `x.Foo(...)` is already recorded as a Calls edge by the invocation visitor.
            if (node.Parent is not InvocationExpressionSyntax) AddReferenceEdge(node);
            base.VisitMemberAccessExpression(node);
        }

        /// <summary>
        /// The nearest enclosing symbol that is actually in the graph. A call inside a lambda, a local
        /// function or a property accessor is attributed to whatever contains it, and top-level
        /// statements to the synthesized entry point. Resolving to the immediate enclosing symbol
        /// instead produced edges whose source id had no node - 40% of them on this repository - and no
        /// query, however it was written, could ever follow those.
        /// </summary>
        private ISymbol? EnclosingIndexedSymbol(int position)
        {
            for (var symbol = _model.GetEnclosingSymbol(position); symbol is not null; symbol = EnclosingParent(symbol))
            {
                if (_graph.Node(SymbolIdFactory.For(symbol)) is not null) return symbol;
            }
            return null;
        }

        /// <summary>
        /// The next symbol up from an enclosing one. Normally that is ContainingSymbol, but a property
        /// accessor is the exception: Roslyn places it under its TYPE, not under its property, so a
        /// call inside a getter would attribute to the whole class. AssociatedSymbol is the way back
        /// to the property the accessor belongs to.
        /// </summary>
        private static ISymbol? EnclosingParent(ISymbol symbol) =>
            symbol is IMethodSymbol { AssociatedSymbol: { } owner } ? owner : symbol.ContainingSymbol;

        /// <summary>
        /// Records a non-call reference (field/property/event read or write, method group).
        /// Only indexed targets are recorded, so the graph never fills up with framework members;
        /// the graph-level dedupe collapses repeated uses into one edge per (source, target).
        /// </summary>
        private void AddReferenceEdge(SyntaxNode node)
        {
            var enclosing = EnclosingIndexedSymbol(node.SpanStart);
            if (enclosing is null) return;

            var target = _model.GetSymbolInfo(node).Symbol;
            if (target is null) return;
            if (target is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }) return;
            if (target.Kind is not (SymbolKind.Field or SymbolKind.Property or SymbolKind.Event or SymbolKind.Method)) return;
            if (SymbolEqualityComparer.Default.Equals(enclosing, target)) return;

            var sourceId = SymbolIdFactory.For(enclosing);
            var targetId = SymbolIdFactory.For(target);
            if (string.IsNullOrEmpty(sourceId) || sourceId == targetId) return;

            // Skip symbols outside the indexed set (framework members, parameters, locals).
            if (_graph.Node(targetId) is null) return;

            var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            _graph.AddEdge(new GraphEdge
            {
                SourceId = sourceId,
                TargetId = targetId,
                Kind = EdgeKind.References,
                Provenance = Provenance.Compiler,
                Evidence = $"line {line}",
            });
        }

        private void AddCallEdge(SyntaxNode node)
        {
            var enclosing = EnclosingIndexedSymbol(node.SpanStart);
            if (enclosing is null) return;

            var info = _model.GetSymbolInfo(node);
            var target = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            if (target is null) return;
            if (target is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }) return;

            var sourceId = SymbolIdFactory.For(enclosing);
            var targetId = SymbolIdFactory.For(target);
            if (string.IsNullOrEmpty(sourceId) || sourceId == targetId) return;

            var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            _graph.AddEdge(new GraphEdge
            {
                SourceId = sourceId,
                TargetId = targetId,
                Kind = EdgeKind.Calls,
                Provenance = Provenance.Compiler,
                Evidence = $"line {line}",
            });
        }
    }
}
