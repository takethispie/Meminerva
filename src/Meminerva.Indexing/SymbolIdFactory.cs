using Meminerva.Core.Utilities;
using Microsoft.CodeAnalysis;

namespace Meminerva.Indexing;

/// <summary>
/// Produces stable node ids. Prefers the Roslyn documentation-comment id because it
/// encodes the signature and survives recompilation (unlike file/line).
/// </summary>
internal static class SymbolIdFactory
{
    public static string For(ISymbol symbol)
    {
        var docId = symbol.GetDocumentationCommentId();
        if (!string.IsNullOrEmpty(docId)) return docId;

        return symbol.Kind switch
        {
            SymbolKind.Namespace => SymbolIds.Namespace(symbol.ToDisplayString()),
            SymbolKind.Assembly => SymbolIds.Assembly(symbol.Name),
            SymbolKind.Parameter => SymbolIds.Parameter(For(symbol.ContainingSymbol), symbol.Name, 0),
            _ => "X:" + symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "|" + symbol.Kind,
        };
    }

    public static string For(ITypeSymbol type)
        => type is INamedTypeSymbol named ? For((ISymbol)named) : "X:type:" + type.ToDisplayString();
}
