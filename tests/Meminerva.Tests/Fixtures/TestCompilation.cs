using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Meminerva.Tests.Fixtures;

/// <summary>Builds an in-memory compilation so tests never touch MSBuild.</summary>
public static class TestCompilation
{
    public static CSharpCompilation Create(string assemblyName = "SampleShop", string? source = null) =>
        CSharpCompilation.Create(
            assemblyName,
            new[] { CSharpSyntaxTree.ParseText(source ?? SampleSource.Code) },
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    /// <summary>
    /// A compilation whose XML doc comments are parsed, so crefs and &lt;inheritdoc/&gt; can be resolved.
    /// DocumentationMode is set explicitly: without it the compiler discards the comments and every doc
    /// fact silently disappears.
    /// </summary>
    public static CSharpCompilation CreateDocumented(string source) =>
        CSharpCompilation.Create(
            "DocSample",
            new[]
            {
                CSharpSyntaxTree.ParseText(
                    source, new CSharpParseOptions(documentationMode: DocumentationMode.Parse), path: "Documented.cs"),
            },
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    /// <summary>
    /// A compilation with the nullable context switched on or off, which is what decides whether an
    /// annotation is reported as Annotated or as oblivious (None).
    /// </summary>
    public static CSharpCompilation CreateNullable(string source, bool enabled = true) =>
        CSharpCompilation.Create(
            "NullableSample",
            new[] { CSharpSyntaxTree.ParseText(source, path: "Nullable.cs") },
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(enabled ? NullableContextOptions.Enable : NullableContextOptions.Disable));

    /// <summary>
    /// A console compilation, which is the only output kind that may carry top-level statements, so
    /// the synthesized entry point can be exercised from a test.
    /// </summary>
    public static CSharpCompilation CreateConsole(string source) =>
        CSharpCompilation.Create(
            "TopLevelSample",
            new[] { CSharpSyntaxTree.ParseText(source, path: "Program.cs", options: default) },
            References(),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));

    /// <summary>
    /// Compiles several named files, so file-scoped (incremental) indexing can be exercised:
    /// without a path on the syntax tree there is nothing to match against a changed-file set.
    /// </summary>
    public static CSharpCompilation CreateFrom(params (string Path, string Source)[] files) =>
        CSharpCompilation.Create(
            "NamedSample",
            files.Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.Path)),
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static List<MetadataReference> References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();
}
