using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
        using var workspace = MSBuildWorkspace.Create();

        // Without this, a project that fails to load is silently skipped and the graph simply
        // comes back smaller - the worst failure mode, because nothing looks wrong.
        workspace.WorkspaceFailed += (_, e) =>
            graph.Diagnostics.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}");

        string ext = Path.GetExtension(path).ToLowerInvariant();
        Solution solution;
        if (ext == ".sln" || ext == ".slnx")
        {
            solution = await workspace.OpenSolutionAsync(path, cancellationToken: ct).ConfigureAwait(false);
        }
        else
        {
            var project = await workspace.OpenProjectAsync(path, cancellationToken: ct).ConfigureAwait(false);
            solution = project.Solution;
        }

        foreach (var project in solution.Projects)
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

        // Workspace failures repeat once per document in the failing project.
        graph.Diagnostics = graph.Diagnostics.Distinct().ToList();
        graph.RebuildIndexes();
        return graph;
    }

    /// <summary>
    /// Index an in-memory compilation. This is the shared engine and the seam tests use
    /// (no MSBuild, fast and deterministic).
    /// </summary>
    public CodeGraph IndexCompilation(Compilation compilation, string rootName = "compilation", IndexingOptions? options = null)
    {
        var graph = new CodeGraph { Root = rootName };
        IndexCompilationCore(graph, compilation, rootName, options ?? new IndexingOptions());
        graph.RebuildIndexes();
        return graph;
    }

    private static void IndexCompilationCore(CodeGraph graph, Compilation compilation, string projectName, IndexingOptions options)
    {
        var assemblyId = SymbolIds.Assembly(projectName);
        var projectId = SymbolIds.Project(projectName);
        graph.AddNode(new GraphNode { Id = assemblyId, Kind = NodeKind.Assembly, Name = projectName, FullName = compilation.AssemblyName ?? projectName });
        graph.AddNode(new GraphNode { Id = projectId, Kind = NodeKind.Project, Name = projectName, FullName = compilation.AssemblyName ?? projectName, AssemblyName = compilation.AssemblyName });
        graph.AddEdge(new GraphEdge { SourceId = assemblyId, TargetId = projectId, Kind = EdgeKind.Contains });

        var global = compilation.Assembly.GlobalNamespace;
        foreach (var ns in global.GetNamespaceMembers())
            VisitNamespace(graph, ns, projectId, options);
        foreach (var type in global.GetTypeMembers())
            VisitType(graph, type, projectId, options);

        // Reference pass: resolve call sites with the semantic model.
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var walker = new ReferenceWalker(graph, model);
            walker.Visit(tree.GetRoot());
        }

        FinalizeHashes(graph);
    }

    private static void VisitNamespace(CodeGraph graph, INamespaceSymbol ns, string parentId, IndexingOptions options)
    {
        if (ns.IsGlobalNamespace) return;
        var id = SymbolIds.Namespace(ns.ToDisplayString());
        graph.AddNode(new GraphNode { Id = id, Kind = NodeKind.Namespace, Name = ns.Name, FullName = ns.ToDisplayString() });
        graph.AddEdge(new GraphEdge { SourceId = parentId, TargetId = id, Kind = EdgeKind.Contains });

        foreach (var nested in ns.GetNamespaceMembers())
            VisitNamespace(graph, nested, id, options);
        foreach (var type in ns.GetTypeMembers())
            VisitType(graph, type, id, options);
    }

    private static void VisitType(CodeGraph graph, INamedTypeSymbol type, string parentId, IndexingOptions options)
    {
        if (type.IsImplicitlyDeclared) return;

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

        graph.AddNode(node);
        graph.AddEdge(new GraphEdge { SourceId = parentId, TargetId = id, Kind = EdgeKind.Contains });

        if (type.BaseType is { SpecialType: not SpecialType.System_Object } baseType && !baseType.IsImplicitlyDeclared)
            graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(baseType), Kind = EdgeKind.Inherits });

        foreach (var iface in type.Interfaces)
            graph.AddEdge(new GraphEdge { SourceId = id, TargetId = SymbolIdFactory.For(iface), Kind = EdgeKind.Implements });

        foreach (var attr in type.GetAttributes())
            AddAttributeEdge(graph, id, attr);

        foreach (var member in type.GetMembers())
            VisitMember(graph, member, id, options);

        foreach (var nested in type.GetTypeMembers())
            VisitType(graph, nested, id, options);
    }

    private static void VisitMember(CodeGraph graph, ISymbol member, string typeId, IndexingOptions options)
    {
        if (member.IsImplicitlyDeclared) return;
        if (member is INamedTypeSymbol) return;
        if (member is IMethodSymbol
            {
                MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet
                    or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.DelegateInvoke
            }) return;
        if (member.Kind is not (SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event)) return;
        if (!options.IncludePrivateMembers && member.DeclaredAccessibility == Accessibility.Private) return;
        if (member.Name.StartsWith("<")) return; // compiler-generated backing members

        var id = SymbolIdFactory.For(member);
        var node = new GraphNode
        {
            Id = id,
            Kind = NodeKind.Member,
            Name = member.Name,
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
        foreach (var node in graph.NodesOfKind(NodeKind.Member).ToList())
        {
            var bodyHash = node.GetMeta("bodyHash") ?? "";
            // Fold in both call edges and plain references: a property/field usage change is a
            // neighborhood change, and stale summaries are worse than regenerated ones.
            var inRefs = graph.Incoming(node.Id, EdgeKind.Calls).Concat(graph.Incoming(node.Id, EdgeKind.References))
                .Select(e => e.SourceId).Distinct().OrderBy(x => x);
            var outRefs = graph.Outgoing(node.Id, EdgeKind.Calls).Concat(graph.Outgoing(node.Id, EdgeKind.References))
                .Select(e => e.TargetId).Distinct().OrderBy(x => x);
            node.SourceHash = Hashing.Stable($"{bodyHash}|in:{string.Join(",", inRefs)}|out:{string.Join(",", outRefs)}");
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
        var stripped = XmlTag.Replace(xml, " ");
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
        /// Records a non-call reference (field/property/event read or write, method group).
        /// Only indexed targets are recorded, so the graph never fills up with framework members;
        /// the graph-level dedupe collapses repeated uses into one edge per (source, target).
        /// </summary>
        private void AddReferenceEdge(SyntaxNode node)
        {
            var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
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
            var enclosing = _model.GetEnclosingSymbol(node.SpanStart);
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
