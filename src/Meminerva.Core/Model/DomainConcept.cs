namespace Meminerva.Core.Model;

/// <summary>A business/domain concept extracted from the code, queryable in its own right.</summary>
public sealed class DomainConcept
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Definition { get; set; } = "";
    public List<string> Aliases { get; set; } = new();

    public override string ToString() => $"{Name} ({Id})";
}
