using System.Text.Json;
using Meminerva.Core.Model;
using Microsoft.Data.Sqlite;

namespace Meminerva.Storage;

/// <summary>
/// Answers a question from the SQLite index without building the graph in memory. This exists because the cost
/// of a one-shot CLI query is almost entirely <em>loading</em> the graph (494 ms of a 517 ms run on a 60 MB
/// index, against 12 ms of actual traversal), so a question that is one indexed join should not pay for a
/// corpus it never reads.
///
/// The traversal mirrors <c>MemoryQueryEngine.Traverse</c> exactly - breadth-first over <c>Calls</c> edges,
/// depth levels, each node once - and the parity test asserts the two agree rather than trusting the rewrite.
/// </summary>
public sealed class SqliteGraphQuery
{
    private const string NodeColumns =
        "id,kind,name,full_name,signature,ns,assembly,declaring_type_id,documentation,source_hash,source_file,line,metadata";

    public SqliteGraphQuery(string filePath) => FilePath = filePath;

    public string FilePath { get; }

    public static string PathFor(string artifactDirectory) => Path.Combine(artifactDirectory, "graph.sqlite");

    public static SqliteGraphQuery? TryOpen(string artifactDirectory)
    {
        var path = PathFor(artifactDirectory);
        return File.Exists(path) ? new SqliteGraphQuery(path) : null;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        connection.Open();

        // Readers only need the timeout: journal_mode cannot be set on a read-only connection, and WAL is a
        // property of the file that the writer already established.
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    /// <summary>Who calls this, or what this calls - the same BFS the in-memory engine performs.</summary>
    public IReadOnlyList<GraphNode> Callers(string symbolId, int depth = 1) => Walk(symbolId, incoming: true, depth);

    public IReadOnlyList<GraphNode> Callees(string symbolId, int depth = 1) => Walk(symbolId, incoming: false, depth);

    private List<GraphNode> Walk(string symbolId, bool incoming, int depth)
    {
        var (from, to) = incoming ? ("target_id", "source_id") : ("source_id", "target_id");

        // UNION (not UNION ALL) de-duplicates as the walk proceeds, which is the visited set in the engine.
        var sql = $"""
            WITH RECURSIVE walk(id, distance) AS (
                SELECT $origin, 0
                UNION
                SELECT e.{to}, w.distance + 1
                  FROM edges e
                  JOIN walk w ON e.{from} = w.id
                 WHERE e.kind = $calls AND w.distance < $depth
            )
            SELECT {NodeColumns}
              FROM nodes
             WHERE id IN (SELECT id FROM walk WHERE id <> $origin)
             ORDER BY (SELECT MIN(distance) FROM walk w2 WHERE w2.id = nodes.id), id;
            """;

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$origin", symbolId);
        cmd.Parameters.AddWithValue("$depth", Math.Max(1, depth));
        cmd.Parameters.AddWithValue("$calls", (int)EdgeKind.Calls);

        var nodes = new List<GraphNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) nodes.Add(ReadNode(reader));
        return nodes;
    }

    public GraphNode? Node(string id)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {NodeColumns} FROM nodes WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    /// <summary>
    /// The single symbol a reference unambiguously names, or null. This is the whole resolution rule for the
    /// index path: an exact id, an exact name, a display name with its parameter list, or a type-qualified name
    /// that is a prefix of exactly one full name. Anything else - including a name several symbols answer to -
    /// returns null so the in-memory resolver decides, which it does with ranking and with a refusal that lists
    /// the candidates. That keeps one wording, one set of candidates and one contract across both paths,
    /// instead of the index inventing a second opinion about what "Me" means.
    /// </summary>
    public GraphNode? FindUnique(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;

        // Tiers are tried in order and stop at the first that matches anything; a tier matching more than one
        // symbol means the reference is ambiguous, which is the engine's call to make, not this one's.
        // Most specific first. A tier that matches more than one symbol ends the search rather than falling
        // through to a looser one: "several symbols answer to this" is the engine's answer to give, and a
        // looser tier would only widen the ambiguity.
        foreach (var tier in Tiers)
        {
            var matches = Match(reference, tier, limit: 2);
            if (matches.Count == 0) continue;
            return matches.Count == 1 ? matches[0] : null;
        }

        return null;
    }

    private static readonly string[] Tiers = { "exact", "suffix-params", "suffix", "prefix-params", "prefix", "infix-params", "infix" };

    private List<GraphNode> Match(string reference, string tier, int limit)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        var escaped = Escape(reference);

        if (tier == "exact")
        {
            cmd.CommandText = $"SELECT {NodeColumns} FROM nodes WHERE id = $ref OR name = $ref OR full_name = $ref LIMIT $limit;";
            cmd.Parameters.AddWithValue("$ref", reference);
        }
        else
        {
            // The "-params" variants anchor on the opening parenthesis of a parameter list, so that the common
            // "Type.Method" spelling does not also drag in "Type.Members": a reference is usually written without
            // a parameter list, which makes the bare infix pattern far too greedy to trust on its own.
            var withParams = tier.EndsWith("-params", StringComparison.Ordinal);
            var pattern = tier.StartsWith("suffix", StringComparison.Ordinal) ? "%" + escaped
                : tier.StartsWith("prefix", StringComparison.Ordinal) ? escaped + "%"
                : "%" + escaped + "%";
            if (withParams) pattern += "(";

            cmd.CommandText = $"SELECT {NodeColumns} FROM nodes WHERE full_name LIKE $pattern OR name LIKE $pattern LIMIT $limit;";
            cmd.Parameters.AddWithValue("$pattern", pattern);
        }

        cmd.Parameters.AddWithValue("$limit", limit);
        return ReadNodes(cmd);
    }

    /// <summary>
    /// All exact matches, used where the caller wants to see the candidates rather than one answer.
    /// </summary>
    public IReadOnlyList<GraphNode> FindExact(string reference, int limit = 25)
    {
        var exact = Query(reference, limit, suffix: false);
        if (exact.Count > 0) return exact;

        // Listing surfaces show the display form ("PlaceOrder(decimal)"), and stored full names are
        // namespace-qualified, so a name typed back from a listing needs a suffix match. It runs only when the
        // indexed exact lookups found nothing, because a leading wildcard cannot use an index.
        return Query(reference, limit, suffix: true);
    }

    private List<GraphNode> Query(string reference, int limit, bool suffix)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();

        cmd.CommandText = suffix
            ? $"""
                SELECT {NodeColumns} FROM nodes
                 WHERE full_name LIKE $pattern OR name LIKE $pattern
                 ORDER BY length(full_name), id
                 LIMIT $limit;
                """
            : $"""
                SELECT {NodeColumns} FROM nodes
                 WHERE id = $ref OR name = $ref OR full_name = $ref
                 ORDER BY CASE WHEN id = $ref THEN 0 WHEN name = $ref THEN 1 ELSE 2 END, id
                 LIMIT $limit;
                """;

        cmd.Parameters.AddWithValue("$ref", reference);
        cmd.Parameters.AddWithValue("$pattern", "%" + Escape(reference));
        cmd.Parameters.AddWithValue("$limit", limit);

        var nodes = new List<GraphNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) nodes.Add(ReadNode(reader));
        return nodes;
    }

    /// <summary>LIKE treats % and _ as wildcards, and a symbol name can legitimately contain neither, but a
    /// fully qualified name can contain an underscore-free suffix - escape anyway so the pattern is literal.</summary>
    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>Summaries for one owner, so a result line can carry its text without loading the corpus.</summary>
    public IReadOnlyList<SummaryNode> SummariesOf(string ownerId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT owner_id,layer,text,model,prompt_version,source_hash,generated_at,confidence,cited FROM summaries WHERE owner_id = $owner;";
        cmd.Parameters.AddWithValue("$owner", ownerId);

        var summaries = new List<SummaryNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            summaries.Add(new SummaryNode
            {
                OwnerId = reader.GetString(0),
                Layer = (SummaryLayer)reader.GetInt32(1),
                Text = reader.GetString(2),
                Model = reader.GetString(3),
                PromptVersion = reader.GetString(4),
                SourceHash = reader.GetString(5),
                GeneratedAt = DateTimeOffset.TryParse(reader.GetString(6), out var at) ? at : default,
                Confidence = reader.GetDouble(7),
                CitedSymbols = JsonSerializer.Deserialize<List<string>>(reader.GetString(8)) ?? new(),
            });
        }

        return summaries;
    }

    /// <summary>
    /// Every node on some path from one symbol to another, plus the edges among them - the same answer
    /// <c>MemoryQueryEngine.GetSubgraphBetween</c> gives: a node lies on a path iff it is reachable from the
    /// start AND can reach the end, so the answer is one forward walk intersected with one backward walk.
    /// A node reachable from the start that cannot reach the end is on no path and must not appear, which is
    /// why the intersection is taken rather than the forward set.
    /// </summary>
    public PathSubgraph Between(string fromId, string toId, IReadOnlyList<EdgeKind>? kinds = null, int maxHops = 0)
    {
        var walked = kinds is { Count: > 0 } ? kinds : new[] { EdgeKind.Calls };
        var kindParameters = string.Join(",", walked.Select((_, i) => $"$k{i}"));

        var walks = $"""
            WITH RECURSIVE
            fwd(id, distance) AS (
                SELECT $from, 0
                UNION
                SELECT e.target_id, f.distance + 1 FROM edges e JOIN fwd f ON e.source_id = f.id
                 WHERE e.kind IN ({kindParameters}) AND ($maxHops = 0 OR f.distance < $maxHops)
            ),
            bwd(id, distance) AS (
                SELECT $to, 0
                UNION
                SELECT e.source_id, b.distance + 1 FROM edges e JOIN bwd b ON e.target_id = b.id
                 WHERE e.kind IN ({kindParameters}) AND ($maxHops = 0 OR b.distance < $maxHops)
            ),
            on_path(id) AS (SELECT id FROM fwd INTERSECT SELECT id FROM bwd)
            """;

        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();

        using var connection = Open();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"{walks} SELECT {NodeColumns} FROM nodes WHERE id IN (SELECT id FROM on_path) ORDER BY full_name, id;";
            AddBetweenParameters(cmd, fromId, toId, walked, maxHops);
            nodes = ReadNodes(cmd);
        }

        // No path: an empty subgraph, not one holding just the endpoints - a subgraph of the two ends is
        // indistinguishable from a zero-length path.
        if (nodes.Count == 0) return new PathSubgraph { FromId = fromId, ToId = toId, Kinds = walked };

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                {walks}
                SELECT e.source_id, e.target_id, e.kind, e.provenance, e.confidence, e.evidence
                  FROM edges e
                 WHERE e.kind IN ({kindParameters})
                   AND e.source_id IN (SELECT id FROM on_path)
                   AND e.target_id IN (SELECT id FROM on_path)
                 ORDER BY e.source_id, e.target_id;
                """;
            AddBetweenParameters(cmd, fromId, toId, walked, maxHops);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                edges.Add(new GraphEdge
                {
                    SourceId = reader.GetString(0),
                    TargetId = reader.GetString(1),
                    Kind = (EdgeKind)reader.GetInt32(2),
                    Provenance = (Provenance)reader.GetInt32(3),
                    Confidence = reader.GetDouble(4),
                    Evidence = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }
        }

        return new PathSubgraph { FromId = fromId, ToId = toId, Kinds = walked, Nodes = nodes, Edges = edges };
    }

    private static void AddBetweenParameters(
        SqliteCommand cmd, string fromId, string toId, IReadOnlyList<EdgeKind> walked, int maxHops)
    {
        cmd.Parameters.AddWithValue("$from", fromId);
        cmd.Parameters.AddWithValue("$to", toId);
        cmd.Parameters.AddWithValue("$maxHops", maxHops);
        for (var i = 0; i < walked.Count; i++) cmd.Parameters.AddWithValue($"$k{i}", (int)walked[i]);
    }

    /// <summary>
    /// The structural context around a symbol, bucket for bucket the same as <c>NeighborhoodBuilder.Build</c>:
    /// callers and callees over call edges, base types, siblings, namespace peers, and reference edges in both
    /// directions. A bucket that were silently missing would read as "this symbol has no siblings" rather than
    /// "this store did not look".
    /// </summary>
    public NeighborhoodContext Neighborhood(string symbolId, int hops = 1, int maxPerBucket = 25)
    {
        var target = Node(symbolId) ?? new GraphNode { Id = symbolId };
        var context = new NeighborhoodContext
        {
            Target = target,
            SourceExcerpt = target.GetExcerpt(),
            Documentation = target.Documentation,
        };

        if (target.DeclaringTypeId is not null) context.DeclaringType = Node(target.DeclaringTypeId);

        context.Callers = Callers(target.Id, hops).Take(maxPerBucket).ToList();
        context.Callees = Callees(target.Id, hops).Take(maxPerBucket).ToList();
        context.BaseTypes = Neighbours("target_id", target.Id, (int)EdgeKind.Inherits, (int)EdgeKind.Implements)
            .Take(maxPerBucket).ToList();
        context.References = Neighbours("target_id", target.Id, (int)EdgeKind.References).Take(maxPerBucket).ToList();
        context.ReferencedBy = Neighbours("source_id", target.Id, (int)EdgeKind.References).Take(maxPerBucket).ToList();

        if (target.DeclaringTypeId is not null)
        {
            context.Siblings = Neighbours("target_id", target.DeclaringTypeId, (int)EdgeKind.Contains)
                .Where(n => n.Id != target.Id)
                .Take(maxPerBucket)
                .ToList();
        }

        if (target.Namespace is not null)
        {
            context.NamespacePeers = NeighboursByNamespace(target.Namespace, target.Id, maxPerBucket);
        }

        return context;
    }

    /// <summary>Nodes joined by an edge of one of the given kinds, with <paramref name="column"/> as the end we
    /// start from. Ordered by id so two runs agree.</summary>
    private List<GraphNode> Neighbours(string column, string id, params int[] kinds)
    {
        var other = column == "target_id" ? "source_id" : "target_id";
        var kindList = string.Join(",", kinds);
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {NodeColumns} FROM nodes
             WHERE id IN (SELECT DISTINCT {column} FROM edges WHERE {other} = $id AND kind IN ({kindList}))
             ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        return ReadNodes(cmd);
    }

    private List<GraphNode> NeighboursByNamespace(string ns, string excludeId, int limit)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {NodeColumns} FROM nodes WHERE ns = $ns AND kind = $type AND id <> $id ORDER BY id LIMIT $limit;";
        cmd.Parameters.AddWithValue("$ns", ns);
        cmd.Parameters.AddWithValue("$type", (int)NodeKind.Type);
        cmd.Parameters.AddWithValue("$id", excludeId);
        cmd.Parameters.AddWithValue("$limit", limit);
        return ReadNodes(cmd);
    }

    /// <summary>
    /// The ranking <c>MemoryQueryEngine.FindSymbol</c> applies, expressed in SQL so a fuzzy lookup need not load
    /// the graph: exact name 1.0, exact full name 0.95, full name contains 0.8, name contains 0.6, id contains
    /// 0.5, documentation contains 0.3, with parameters and namespaces discounted. SQLite's LIKE is
    /// case-insensitive for ASCII, which covers the names people type.
    /// </summary>
    public IReadOnlyList<SymbolSearchResult> FindSymbol(string query, int limit = 10)
    {
        var q = query.Trim();
        if (q.Length == 0) return Array.Empty<SymbolSearchResult>();

        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {NodeColumns}, score FROM (
                SELECT id, kind, name, full_name, signature, ns, assembly, declaring_type_id, documentation,
                       source_hash, source_file, line, metadata,
                       (CASE
                           WHEN name = $q COLLATE NOCASE THEN 1.0
                           WHEN full_name = $q COLLATE NOCASE THEN 0.95
                           WHEN full_name LIKE $contains THEN 0.8
                           WHEN name LIKE $contains THEN 0.6
                           WHEN id LIKE $contains THEN 0.5
                           WHEN documentation LIKE $contains THEN 0.3
                           ELSE 0 END)
                       * CASE kind WHEN $parameter THEN 0.4 WHEN $namespace THEN 0.7 ELSE 1 END AS score
                  FROM nodes)
             WHERE score > 0
             ORDER BY score DESC, full_name, id
             LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", q);
        cmd.Parameters.AddWithValue("$contains", "%" + Escape(q) + "%");
        cmd.Parameters.AddWithValue("$parameter", (int)NodeKind.Parameter);
        cmd.Parameters.AddWithValue("$namespace", (int)NodeKind.Namespace);
        cmd.Parameters.AddWithValue("$limit", limit);

        var hits = new List<SymbolSearchResult>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) hits.Add(new SymbolSearchResult { Node = ReadNode(reader), Score = reader.GetDouble(13) });
        return hits;
    }

    private static List<GraphNode> ReadNodes(SqliteCommand cmd)
    {
        var nodes = new List<GraphNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) nodes.Add(ReadNode(reader));
        return nodes;
    }

    private static GraphNode ReadNode(SqliteDataReader reader)
    {
        var node = new GraphNode
        {
            Id = reader.GetString(0),
            Kind = (NodeKind)reader.GetInt32(1),
            Name = reader.GetString(2),
            FullName = reader.GetString(3),
            Signature = reader.IsDBNull(4) ? null : reader.GetString(4),
            Namespace = reader.IsDBNull(5) ? null : reader.GetString(5),
            AssemblyName = reader.IsDBNull(6) ? null : reader.GetString(6),
            DeclaringTypeId = reader.IsDBNull(7) ? null : reader.GetString(7),
            Documentation = reader.IsDBNull(8) ? null : reader.GetString(8),
            SourceHash = reader.IsDBNull(9) ? null : reader.GetString(9),
            SourceFile = reader.IsDBNull(10) ? null : reader.GetString(10),
            Line = reader.GetInt32(11),
        };
        node.Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(12)) ?? new();
        return node;
    }
}
