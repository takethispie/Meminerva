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

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO summaries VALUES ($owner,$layer,$text,$model,$pv,$hash,$at,$conf,$cited);";
            var owner = cmd.Parameters.Add("$owner", SqliteType.Text);
            var layer = cmd.Parameters.Add("$layer", SqliteType.Integer);
            var text = cmd.Parameters.Add("$text", SqliteType.Text);
            var model = cmd.Parameters.Add("$model", SqliteType.Text);
            var pv = cmd.Parameters.Add("$pv", SqliteType.Text);
            var hash = cmd.Parameters.Add("$hash", SqliteType.Text);
            var at = cmd.Parameters.Add("$at", SqliteType.Text);
            var conf = cmd.Parameters.Add("$conf", SqliteType.Real);
            var cited = cmd.Parameters.Add("$cited", SqliteType.Text);
            cmd.Prepare();

            foreach (var summary in summaries)
            {
                owner.Value = summary.OwnerId;
                layer.Value = (int)summary.Layer;
                text.Value = summary.Text;
                model.Value = summary.Model;
                pv.Value = summary.PromptVersion;
                hash.Value = summary.SourceHash;
                at.Value = summary.GeneratedAt.ToString("O");
                conf.Value = summary.Confidence;
                cited.Value = JsonSerializer.Serialize(summary.CitedSymbols);
                await cmd.ExecuteNonQueryAsync(ct);
            }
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

        // One command per table, prepared once, with only the parameter values rebound per row. Building a
        // command (and re-parsing the SQL) 120k times was the entire cost of this save - measured at ~2.4 s for a
        // 60 MB graph, against a few hundred milliseconds once the statement is prepared.
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO nodes VALUES ($id,$kind,$name,$full,$sig,$ns,$asm,$decl,$doc,$hash,$file,$line,$meta);";
            var id = cmd.Parameters.Add("$id", SqliteType.Text);
            var kind = cmd.Parameters.Add("$kind", SqliteType.Integer);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var full = cmd.Parameters.Add("$full", SqliteType.Text);
            var sig = cmd.Parameters.Add("$sig", SqliteType.Text);
            var ns = cmd.Parameters.Add("$ns", SqliteType.Text);
            var asm = cmd.Parameters.Add("$asm", SqliteType.Text);
            var decl = cmd.Parameters.Add("$decl", SqliteType.Text);
            var doc = cmd.Parameters.Add("$doc", SqliteType.Text);
            var hash = cmd.Parameters.Add("$hash", SqliteType.Text);
            var file = cmd.Parameters.Add("$file", SqliteType.Text);
            var line = cmd.Parameters.Add("$line", SqliteType.Integer);
            var meta = cmd.Parameters.Add("$meta", SqliteType.Text);
            cmd.Prepare();

            foreach (var node in graph.Nodes.Values)
            {
                id.Value = node.Id;
                kind.Value = (int)node.Kind;
                name.Value = node.Name;
                full.Value = node.FullName;
                sig.Value = (object?)node.Signature ?? DBNull.Value;
                ns.Value = (object?)node.Namespace ?? DBNull.Value;
                asm.Value = (object?)node.AssemblyName ?? DBNull.Value;
                decl.Value = (object?)node.DeclaringTypeId ?? DBNull.Value;
                doc.Value = (object?)node.Documentation ?? DBNull.Value;
                hash.Value = (object?)node.SourceHash ?? DBNull.Value;
                file.Value = (object?)node.SourceFile ?? DBNull.Value;
                line.Value = node.Line;
                meta.Value = JsonSerializer.Serialize(node.Metadata);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR IGNORE INTO edges VALUES ($src,$dst,$kind,$prov,$conf,$ev);";
            var src = cmd.Parameters.Add("$src", SqliteType.Text);
            var dst = cmd.Parameters.Add("$dst", SqliteType.Text);
            var kind = cmd.Parameters.Add("$kind", SqliteType.Integer);
            var prov = cmd.Parameters.Add("$prov", SqliteType.Integer);
            var conf = cmd.Parameters.Add("$conf", SqliteType.Real);
            var ev = cmd.Parameters.Add("$ev", SqliteType.Text);
            cmd.Prepare();

            foreach (var edge in graph.Edges)
            {
                src.Value = edge.SourceId;
                dst.Value = edge.TargetId;
                kind.Value = (int)edge.Kind;
                prov.Value = (int)edge.Provenance;
                conf.Value = edge.Confidence;
                ev.Value = (object?)edge.Evidence ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO summaries VALUES ($owner,$layer,$text,$model,$pv,$hash,$at,$conf,$cited);";
            var owner = cmd.Parameters.Add("$owner", SqliteType.Text);
            var layer = cmd.Parameters.Add("$layer", SqliteType.Integer);
            var text = cmd.Parameters.Add("$text", SqliteType.Text);
            var model = cmd.Parameters.Add("$model", SqliteType.Text);
            var pv = cmd.Parameters.Add("$pv", SqliteType.Text);
            var hash = cmd.Parameters.Add("$hash", SqliteType.Text);
            var at = cmd.Parameters.Add("$at", SqliteType.Text);
            var conf = cmd.Parameters.Add("$conf", SqliteType.Real);
            var cited = cmd.Parameters.Add("$cited", SqliteType.Text);
            cmd.Prepare();

            foreach (var summary in graph.Summaries.Values)
            {
                owner.Value = summary.OwnerId;
                layer.Value = (int)summary.Layer;
                text.Value = summary.Text;
                model.Value = summary.Model;
                pv.Value = summary.PromptVersion;
                hash.Value = summary.SourceHash;
                at.Value = summary.GeneratedAt.ToString("O");
                conf.Value = summary.Confidence;
                cited.Value = JsonSerializer.Serialize(summary.CitedSymbols);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO concepts VALUES ($id,$name,$def,$aliases);";
            var id = cmd.Parameters.Add("$id", SqliteType.Text);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var def = cmd.Parameters.Add("$def", SqliteType.Text);
            var aliases = cmd.Parameters.Add("$aliases", SqliteType.Text);
            cmd.Prepare();

            foreach (var concept in graph.Concepts.Values)
            {
                id.Value = concept.Id;
                name.Value = concept.Name;
                def.Value = concept.Definition;
                aliases.Value = JsonSerializer.Serialize(concept.Aliases);
                await cmd.ExecuteNonQueryAsync(ct);
            }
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
