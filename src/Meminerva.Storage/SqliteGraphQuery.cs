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
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = FilePath, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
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
             WHERE id IN (SELECT id FROM walk WHERE id <> $origin);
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
    /// Resolve a reference the way the engine's resolver does for the easy case: an exact id, or an exact bare
    /// name, or a name qualified by its declaring type. Everything else is deliberately left to the in-memory
    /// path, which ranks fuzzy candidates - this one only says yes when the answer is unambiguous, so it can
    /// never turn "several symbols are called Me" into a guess.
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
