namespace Meminerva.Core.Utilities;

/// <summary>Synthetic id helpers for symbols Roslyn gives no documentation id for.</summary>
public static class SymbolIds
{
    public static string Assembly(string name) => $"A:{name}";
    public static string Project(string name) => $"P:{name}";
    public static string Namespace(string fullName) => $"N:{fullName}";
    public static string Parameter(string parentId, string name, int ordinal) => $"{parentId}#p:{ordinal}:{name}";
    public static string Concept(string name) => $"C:{name.ToLowerInvariant()}";
}
