namespace Meminerva.Core.Model;

/// <summary>
/// Who does which part of the work. Two independent cuts: a glob that keeps a slice of the tree
/// ("Genelife.Api.*", "Wallet"), and a shard number that divides whatever survives into N disjoint pieces.
///
/// The shard is a <em>range</em> over ids sorted ordinally, not a hash bucket. Two workers reading the same
/// graph then get provably disjoint and evenly sized sets, and each can be told what it will cost before
/// anything is paid for. That guarantee holds while every worker reads the same graph, which is the normal
/// case: summarising does not change the structure those ids are derived from.
/// </summary>
public sealed class WorkPartition
{
    /// <summary>Keep nodes whose id, full name or bare name matches this glob. Null keeps everything.</summary>
    public string? Only { get; init; }

    /// <summary>0-based shard number. The CLI takes it 1-based because humans count shards from one.</summary>
    public int ShardIndex { get; init; }

    public int ShardCount { get; init; } = 1;

    public static WorkPartition All { get; } = new();

    public bool TakesEverything => string.IsNullOrWhiteSpace(Only) && ShardCount <= 1;

    public bool IsValid => ShardCount >= 1 && ShardIndex >= 0 && ShardIndex < ShardCount;

    /// <summary>
    /// Does this node pass the <c>--only</c> glob? Matched against the id (so a namespace prefix like
    /// "Genelife.Api.*" works), the full name and the bare name (so "Wallet" works without knowing where
    /// it lives).
    /// </summary>
    public bool Accepts(GraphNode node) =>
        string.IsNullOrWhiteSpace(Only)
        || Glob(Only, node.Id)
        || Glob(Only, node.FullName)
        || Glob(Only, node.Name);

    /// <summary>
    /// This shard's share: filter, order by id, then take the contiguous range it owns. Ordering by id rather
    /// than by dictionary order is what makes the partition reproducible across processes and machines -
    /// which is the entire point of telling three workers "you are shard 2 of 3".
    /// </summary>
    public List<GraphNode> Select(IEnumerable<GraphNode> nodes)
    {
        var filtered = nodes.Where(Accepts).ToList();
        if (filtered.Count == 0) return filtered;

        var ordered = filtered.OrderBy(n => n.Id, StringComparer.Ordinal).ToList();
        if (ShardCount <= 1) return ordered;

        // Integer boundaries so the slices tile exactly and never overlap: shard k owns [k*N/C, (k+1)*N/C).
        long total = ordered.Count, count = ShardCount;
        var start = (int)(ShardIndex * total / count);
        var end = (int)((ShardIndex + 1) * total / count);
        return ordered.GetRange(start, Math.Max(0, end - start));
    }

    /// <summary>
    /// Case-insensitive glob with <c>*</c> and <c>?</c>. Hand-rolled rather than translated to a regex: the
    /// pattern comes from a command line, and escaping it for a regex buys nothing for a two-wildcard
    /// language.
    /// </summary>
    public static bool Glob(string? pattern, string? text)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        if (text is null) return false;
        if (pattern == "*") return true;

        int p = 0, t = 0, star = -1, resume = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length
                && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                resume = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++resume;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
