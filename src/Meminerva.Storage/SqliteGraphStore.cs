using System.Text.Json;
using Meminerva.Core.Abstractions;
using Meminerva.Core.Model;
using Microsoft.Data.Sqlite;

namespace Meminerva.Storage;

/// <summary>
/// A relational graph store: nodes, edges, summaries and concepts in real tables (not a blob),
/// so the graph can be queried and joined by a database. Drop-in for <see cref="JsonGraphStore"/>.
/// </summary>
public sealed class SqliteGraphStore : IGraphStore
{
    private const string Schema = """
CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS nodes (
    id TEXT PRIMARY KEY,
    kind INTEGER NOT NULL,
    name TEXT NOT NULL,
    full_name TEXT NOT NULL,
    signature TEXT,
    ns TEXT,
    assembly TEXT,
    declaring_type_id TEXT,
    documentation TEXT,
    source_hash TEXT,
    source_file TEXT,
    line INTEGER NOT NULL,
    metadata TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS edges (
    source_id TEXT NOT NULL,
    target_id TEXT NOT NULL,
    kind INTEGER NOT NULL,
    provenance INTEGER NOT NULL,
    confidence REAL NOT NULL,
    evidence TEXT,
    PRIMARY KEY (source_id, target_id, kind));
CREATE TABLE IF NOT EXISTS summaries (
    owner_id TEXT NOT NULL,
    layer INTEGER NOT NULL,
    text TEXT NOT NULL,
    model TEXT NOT NULL,
    prompt_version TEXT NOT NULL,
    source_hash TEXT NOT NULL,
    generated_at TEXT NOT NULL,
    confidence REAL NOT NULL,
    cited TEXT NOT NULL,
    PRIMARY KEY (owner_id, layer));
CREATE TABLE IF NOT EXISTS concepts (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    definition TEXT NOT NULL,
    aliases TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS ix_edges_source ON edges (source_id);
CREATE INDEX IF NOT EXISTS ix_edges_target ON edges (target_id);
CREATE INDEX IF NOT EXISTS ix_nodes_file ON nodes (source_file);
""";

    public string FilePath { get; }

    public SqliteGraphStore(string filePath) => FilePath = filePath;

    private SqliteConnection Open()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(FilePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            // Deliberately not pooled: a pooled connection keeps the database file open, so the file can no longer
            // be deleted, replaced or copied by a backup while the process lives. Opening a local SQLite file
            // costs a fraction of a millisecond, which is not worth that.
            Pooling = false,
        }.ToString());
        connection.Open();
        Configure(connection);
        return connection;
    }

    /// <summary>
    /// WAL is the setting that makes one-writer/many-readers work: a checkpoint or a re-index no longer blocks the
    /// agents reading the same file. <c>synchronous=NORMAL</c> trades a per-commit fsync for durability across a
    /// power cut only - the database stays consistent after a process crash, which is the failure this index
    /// actually faces. The graph is derived data, so the fsync is not worth its cost on every checkpoint.
    /// </summary>
    private static void Configure(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// One upsert per summary in a single transaction. This is the case a relational store is good at: a
    /// checkpoint costs what it writes, not what the whole graph weighs.
    /// </summary>
    public async Task AppendSummariesAsync(IReadOnlyCollection<SummaryNode> summaries, CancellationToken ct = default)
    {
        if (summaries.Count == 0) return;

        await using var connection = Open();
        await ExecuteAsync(connection, Schema, ct);
        await using var transaction = connection.BeginTransaction();

        foreach (var summary in summaries)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO summaries VALUES ($owner,$layer,$text,$model,$pv,$hash,$at,$conf,$cited);";
            cmd.Parameters.AddWithValue("$owner", summary.OwnerId);
            cmd.Parameters.AddWithValue("$layer", (int)summary.Layer);
            cmd.Parameters.AddWithValue("$text", summary.Text);
            cmd.Parameters.AddWithValue("$model", summary.Model);
            cmd.Parameters.AddWithValue("$pv", summary.PromptVersion);
            cmd.Parameters.AddWithValue("$hash", summary.SourceHash);
            cmd.Parameters.AddWithValue("$at", summary.GeneratedAt.ToString("O"));
            cmd.Parameters.AddWithValue("$conf", summary.Confidence);
            cmd.Parameters.AddWithValue("$cited", JsonSerializer.Serialize(summary.CitedSymbols));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task SaveAsync(CodeGraph graph, CancellationToken ct = default)
    {
        await using var connection = Open();
        await ExecuteAsync(connection, Schema, ct);

        await using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "nodes", "edges", "summaries", "concepts" })
            await ExecuteAsync(connection, $"DELETE FROM {table};", ct, transaction);

        foreach (var node in graph.Nodes.Values)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO nodes VALUES ($id,$kind,$name,$full,$sig,$ns,$asm,$decl,$doc,$hash,$file,$line,$meta);";
            cmd.Parameters.AddWithValue("$id", node.Id);
            cmd.Parameters.AddWithValue("$kind", (int)node.Kind);
            cmd.Parameters.AddWithValue("$name", node.Name);
            cmd.Parameters.AddWithValue("$full", node.FullName);
            cmd.Parameters.AddWithValue("$sig", (object?)node.Signature ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ns", (object?)node.Namespace ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$asm", (object?)node.AssemblyName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$decl", (object?)node.DeclaringTypeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$doc", (object?)node.Documentation ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hash", (object?)node.SourceHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$file", (object?)node.SourceFile ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$line", node.Line);
            cmd.Parameters.AddWithValue("$meta", JsonSerializer.Serialize(node.Metadata));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var edge in graph.Edges)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR IGNORE INTO edges VALUES ($src,$dst,$kind,$prov,$conf,$ev);";
            cmd.Parameters.AddWithValue("$src", edge.SourceId);
            cmd.Parameters.AddWithValue("$dst", edge.TargetId);
            cmd.Parameters.AddWithValue("$kind", (int)edge.Kind);
            cmd.Parameters.AddWithValue("$prov", (int)edge.Provenance);
            cmd.Parameters.AddWithValue("$conf", edge.Confidence);
            cmd.Parameters.AddWithValue("$ev", (object?)edge.Evidence ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var summary in graph.Summaries.Values)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO summaries VALUES ($owner,$layer,$text,$model,$pv,$hash,$at,$conf,$cited);";
            cmd.Parameters.AddWithValue("$owner", summary.OwnerId);
            cmd.Parameters.AddWithValue("$layer", (int)summary.Layer);
            cmd.Parameters.AddWithValue("$text", summary.Text);
            cmd.Parameters.AddWithValue("$model", summary.Model);
            cmd.Parameters.AddWithValue("$pv", summary.PromptVersion);
            cmd.Parameters.AddWithValue("$hash", summary.SourceHash);
            cmd.Parameters.AddWithValue("$at", summary.GeneratedAt.ToString("O"));
            cmd.Parameters.AddWithValue("$conf", summary.Confidence);
            cmd.Parameters.AddWithValue("$cited", JsonSerializer.Serialize(summary.CitedSymbols));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var concept in graph.Concepts.Values)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO concepts VALUES ($id,$name,$def,$aliases);";
            cmd.Parameters.AddWithValue("$id", concept.Id);
            cmd.Parameters.AddWithValue("$name", concept.Name);
            cmd.Parameters.AddWithValue("$def", concept.Definition);
            cmd.Parameters.AddWithValue("$aliases", JsonSerializer.Serialize(concept.Aliases));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var meta = connection.CreateCommand())
        {
            meta.Transaction = transaction;
            meta.CommandText = "INSERT OR REPLACE INTO meta VALUES ('root',$v),('indexed_at',$t),('diagnostics',$d);";
            meta.Parameters.AddWithValue("$v", graph.Root);
            meta.Parameters.AddWithValue("$t", graph.IndexedAt.ToString("O"));
            meta.Parameters.AddWithValue("$d", JsonSerializer.Serialize(graph.Diagnostics));
            await meta.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<CodeGraph?> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(FilePath)) return null;

        await using var connection = Open();
        await ExecuteAsync(connection, Schema, ct);

        var graph = new CodeGraph();

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var key = reader.GetString(0);
                var value = reader.GetString(1);
                if (key == "root") graph.Root = value;
                else if (key == "indexed_at" && DateTimeOffset.TryParse(value, out var at)) graph.IndexedAt = at;
                else if (key == "diagnostics") graph.Diagnostics = JsonSerializer.Deserialize<List<string>>(value) ?? new();
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT id,kind,name,full_name,signature,ns,assembly,declaring_type_id,documentation,source_hash,source_file,line,metadata FROM nodes;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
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
                graph.Nodes[node.Id] = node;
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT source_id,target_id,kind,provenance,confidence,evidence FROM edges;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                graph.Edges.Add(new GraphEdge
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

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT owner_id,layer,text,model,prompt_version,source_hash,generated_at,confidence,cited FROM summaries;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var summary = new SummaryNode
                {
                    OwnerId = reader.GetString(0),
                    Layer = (SummaryLayer)reader.GetInt32(1),
                    Text = reader.GetString(2),
                    Model = reader.GetString(3),
                    PromptVersion = reader.GetString(4),
                    SourceHash = reader.GetString(5),
                    GeneratedAt = DateTimeOffset.TryParse(reader.GetString(6), out var at) ? at : DateTimeOffset.UtcNow,
                    Confidence = reader.GetDouble(7),
                };
                summary.CitedSymbols = JsonSerializer.Deserialize<List<string>>(reader.GetString(8)) ?? new();
                graph.Summaries[summary.Key] = summary;
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT id,name,definition,aliases FROM concepts;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var concept = new DomainConcept
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    Definition = reader.GetString(2),
                };
                concept.Aliases = JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? new();
                graph.Concepts[concept.Id] = concept;
            }
        }

        graph.RebuildIndexes();
        return graph;
    }

    public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(File.Exists(FilePath));

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken ct, SqliteTransaction? transaction = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
