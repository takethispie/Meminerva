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
        // A call site binds to a *reduced* extension method - the form `text.WordCount()` resolves to - and
        // Roslyn reports that form's documentation id WITHOUT its parameter list, while the declaration
        // reports one WITH it. Keying an edge on the call-site symbol therefore produced an id that no node
        // carries, so extension-method calls were invisible to callers, callees and any path query: 76 of
        // them on one real solution, including every `http.User.GetPlayerId()` in an API layer. Identity
        // belongs to the declaration, whichever form the compiler happened to hand us.
        if (symbol is IMethodSymbol { ReducedFrom: { } declaration }) symbol = declaration;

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
