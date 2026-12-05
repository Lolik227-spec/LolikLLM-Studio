using System.Text;
using System.Text.Json;
using LolikStudio.Models;
using Microsoft.Data.Sqlite;

namespace LolikStudio.Services.Context;

/// <summary>
/// Additive SQLite store for project memory, compaction state/history, operation log and
/// tool-output references. The schema is versioned with <c>PRAGMA user_version</c> and every
/// statement is <c>IF NOT EXISTS</c>, so opening an older studio.db is safe.
/// </summary>
public sealed class ProjectMemoryStore
{
    public const int SchemaVersion = 1;

    private static readonly string[] SchemaStatements =
    {
        """
        CREATE TABLE IF NOT EXISTS projects(
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL DEFAULT '',
            root_path TEXT NOT NULL DEFAULT '',
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS project_memory(
            project_id TEXT NOT NULL,
            section TEXT NOT NULL,
            content TEXT NOT NULL DEFAULT '',
            revision INTEGER NOT NULL DEFAULT 1,
            updated_at TEXT NOT NULL,
            source_refs_json TEXT NOT NULL DEFAULT '[]',
            PRIMARY KEY(project_id, section)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS context_ops(
            id TEXT PRIMARY KEY,
            chat_id TEXT NOT NULL,
            kind TEXT NOT NULL DEFAULT 'manual',
            created_at TEXT NOT NULL,
            tokens_before INTEGER NOT NULL DEFAULT 0,
            tokens_after INTEGER NOT NULL DEFAULT 0,
            freed INTEGER NOT NULL DEFAULT 0,
            summary TEXT NOT NULL DEFAULT '',
            model TEXT NULL,
            undoable INTEGER NOT NULL DEFAULT 1
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_context_ops_chat ON context_ops(chat_id, created_at)",
        """
        CREATE TABLE IF NOT EXISTS context_state(
            chat_id TEXT PRIMARY KEY,
            summary TEXT NOT NULL DEFAULT '',
            covered_from_seq INTEGER NOT NULL DEFAULT 0,
            covered_to_seq INTEGER NOT NULL DEFAULT 0,
            summary_tokens INTEGER NOT NULL DEFAULT 0,
            last_compact_at TEXT NULL,
            last_used_tokens INTEGER NOT NULL DEFAULT 0,
            revision INTEGER NOT NULL DEFAULT 1
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS context_state_history(
            chat_id TEXT NOT NULL,
            revision INTEGER NOT NULL,
            summary TEXT NOT NULL DEFAULT '',
            covered_from_seq INTEGER NOT NULL DEFAULT 0,
            covered_to_seq INTEGER NOT NULL DEFAULT 0,
            summary_tokens INTEGER NOT NULL DEFAULT 0,
            last_compact_at TEXT NULL,
            last_used_tokens INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            PRIMARY KEY(chat_id, revision)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS tool_outputs(
            id TEXT PRIMARY KEY,
            chat_id TEXT NOT NULL,
            message_id TEXT NULL,
            raw_path TEXT NOT NULL,
            original_chars INTEGER NOT NULL DEFAULT 0,
            compressed_chars INTEGER NOT NULL DEFAULT 0,
            sha256 TEXT NOT NULL DEFAULT '',
            created_at TEXT NOT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_tool_outputs_chat ON tool_outputs(chat_id)",
        """
        CREATE TABLE IF NOT EXISTS context_messages_index(
            chat_id TEXT NOT NULL,
            message_id TEXT NOT NULL,
            seq INTEGER NOT NULL DEFAULT 0,
            role TEXT NOT NULL DEFAULT '',
            content TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(chat_id, message_id)
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_context_messages_chat ON context_messages_index(chat_id, seq)"
    };

    private readonly IContextConnectionFactory _connections;

    public ProjectMemoryStore(IContextConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    /// <summary>Creates every additive table and bumps user_version. Safe to call repeatedly.</summary>
    public static void EnsureSchema(SqliteConnection connection)
    {
        int version;
        using (var v = connection.CreateCommand())
        {
            v.CommandText = "PRAGMA user_version";
            version = Convert.ToInt32(v.ExecuteScalar() ?? 0);
        }

        foreach (var sql in SchemaStatements)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        if (version < SchemaVersion)
        {
            using var bump = connection.CreateCommand();
            bump.CommandText = $"PRAGMA user_version = {SchemaVersion}";
            bump.ExecuteNonQuery();
        }
    }

    public static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        EnsureSchema(connection);
        await Task.CompletedTask;
    }

    public async Task EnsureProjectAsync(
        string projectId,
        string name,
        string? rootPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId)) throw new ArgumentException("projectId is required", nameof(projectId));
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        EnsureSchema(con);
        var now = DateTime.UtcNow.ToString("O");
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO projects(id,name,root_path,created_at,updated_at)
            VALUES($id,$name,$root,$created,$updated)
            ON CONFLICT(id) DO UPDATE SET
                name=excluded.name,
                root_path=excluded.root_path,
                updated_at=excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$id", projectId);
        cmd.Parameters.AddWithValue("$name", name ?? "");
        cmd.Parameters.AddWithValue("$root", rootPath ?? "");
        cmd.Parameters.AddWithValue("$created", now);
        cmd.Parameters.AddWithValue("$updated", now);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ProjectMemorySection>> GetSectionsAsync(
        string projectId,
        CancellationToken ct = default)
    {
        var rows = new Dictionary<string, ProjectMemorySection>(StringComparer.Ordinal);
        await using (var con = await ContextDb.OpenAsync(_connections, ct))
        {
            EnsureSchema(con);
            await using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT section,content,revision,updated_at,source_refs_json FROM project_memory WHERE project_id=$p";
            cmd.Parameters.AddWithValue("$p", projectId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var section = r.GetString(0);
                rows[section] = new ProjectMemorySection
                {
                    ProjectId = projectId,
                    Section = section,
                    Content = r.GetString(1),
                    Revision = r.GetInt32(2),
                    UpdatedAt = ParseDate(r.IsDBNull(3) ? null : r.GetString(3)),
                    SourceRefs = ParseRefs(r.IsDBNull(4) ? null : r.GetString(4))
                };
            }
        }

        var ordered = new List<ProjectMemorySection>(ContextSections.All.Count + rows.Count);
        foreach (var known in ContextSections.All)
        {
            ordered.Add(rows.TryGetValue(known, out var row)
                ? row
                : new ProjectMemorySection
                {
                    ProjectId = projectId,
                    Section = known,
                    Content = "",
                    Revision = 0,
                    UpdatedAt = default
                });
        }
        foreach (var pair in rows.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!ContextSections.IsKnown(pair.Key)) ordered.Add(pair.Value);
        }
        return ordered;
    }

    public async Task<ProjectMemorySection> PutSectionAsync(
        string projectId,
        string section,
        string content,
        IEnumerable<string>? sourceRefs = null,
        CancellationToken ct = default)
    {
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        EnsureSchema(con);
        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync(ct);
        var result = await PutSectionCoreAsync(con, tx, projectId, section, content, sourceRefs, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<IReadOnlyList<ProjectMemorySection>> PutSectionsAsync(
        string projectId,
        IReadOnlyDictionary<string, string> sections,
        IEnumerable<string>? sourceRefs = null,
        CancellationToken ct = default)
    {
        var results = new List<ProjectMemorySection>();
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        EnsureSchema(con);
        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync(ct);
        foreach (var pair in sections.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) continue;
            results.Add(await PutSectionCoreAsync(con, tx, projectId, pair.Key, pair.Value ?? "", sourceRefs, ct));
        }
        await tx.CommitAsync(ct);
        return results;
    }

    private static async Task<ProjectMemorySection> PutSectionCoreAsync(
        SqliteConnection con,
        SqliteTransaction tx,
        string projectId,
        string section,
        string content,
        IEnumerable<string>? sourceRefs,
        CancellationToken ct)
    {
        var canonical = ContextSections.Normalize(section);
        var capped = CapSection(content);
        var refs = sourceRefs?.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.Ordinal).ToList()
                   ?? new List<string>();

        int revision;
        await using (var read = con.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT revision FROM project_memory WHERE project_id=$p AND section=$s";
            read.Parameters.AddWithValue("$p", projectId);
            read.Parameters.AddWithValue("$s", canonical);
            var existing = await read.ExecuteScalarAsync(ct);
            revision = existing is null or DBNull ? 1 : Convert.ToInt32(existing) + 1;
        }

        var now = DateTime.UtcNow;
        await using (var cmd = con.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO project_memory(project_id,section,content,revision,updated_at,source_refs_json)
                VALUES($p,$s,$c,$r,$u,$refs)
                ON CONFLICT(project_id,section) DO UPDATE SET
                    content=excluded.content,
                    revision=excluded.revision,
                    updated_at=excluded.updated_at,
                    source_refs_json=excluded.source_refs_json
                """;
            cmd.Parameters.AddWithValue("$p", projectId);
            cmd.Parameters.AddWithValue("$s", canonical);
            cmd.Parameters.AddWithValue("$c", capped);
            cmd.Parameters.AddWithValue("$r", revision);
            cmd.Parameters.AddWithValue("$u", now.ToString("O"));
            cmd.Parameters.AddWithValue("$refs", JsonSerializer.Serialize(refs));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        return new ProjectMemorySection
        {
            ProjectId = projectId,
            Section = canonical,
            Content = capped,
            Revision = revision,
            UpdatedAt = now,
            SourceRefs = refs
        };
    }

    /// <summary>
    /// Builds the memory digest injected at the top of the working context. Every non-empty
    /// section is present; sections over their fair share are truncated with an ellipsis.
    /// </summary>
    public async Task<ProjectMemoryDigest> BuildDigestAsync(
        string projectId,
        int maxTokens = 800,
        CancellationToken ct = default)
    {
        var sections = (await GetSectionsAsync(projectId, ct))
            .Where(s => !string.IsNullOrWhiteSpace(s.Content))
            .ToList();
        if (sections.Count == 0)
            return new ProjectMemoryDigest();

        var budget = Math.Max(200, maxTokens);
        var budgetChars = budget * 3; // calibrated: ~3.6 chars/token, leaves headroom for headers
        var headerChars = sections.Sum(s => s.Section.Length + 4);
        var available = Math.Max(0, budgetChars - headerChars);
        var perSection = Math.Max(80, available / sections.Count);

        var sb = new StringBuilder();
        foreach (var section in sections)
        {
            var text = section.Content ?? "";
            if (text.Length > perSection)
            {
                var take = Math.Max(1, perSection - 1);
                text = text[..take].TrimEnd() + "\u2026";
            }
            sb.Append("## ").Append(section.Section).Append('\n')
              .Append(text).Append('\n');
        }

        var digest = sb.ToString().TrimEnd();
        return new ProjectMemoryDigest
        {
            Text = digest,
            Tokens = TokenEstimator.EstimateTokens(digest),
            Sections = sections.Select(s => s.Section).ToList(),
            Revision = sections.Sum(s => (long)s.Revision)
        };
    }

    /// <summary>
    /// Stable revision of the memory set: the sum of per-section revisions. It changes only
    /// when a section is written, never because of a read or a timestamp.
    /// </summary>
    public async Task<long> GetMemoryRevisionAsync(string projectId, CancellationToken ct = default)
    {
        var sections = await GetSectionsAsync(projectId, ct);
        return sections.Sum(s => (long)s.Revision);
    }

    public static string CapSection(string? content)
    {
        var text = content ?? "";
        if (text.Length <= ContextSections.MaxSectionChars) return text;
        var take = ContextSections.MaxSectionChars - 1;
        return text[..take].TrimEnd() + "\u2026";
    }

    public async Task RecordToolOutputAsync(ToolOutputRecord record, CancellationToken ct = default)
    {
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        EnsureSchema(con);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tool_outputs(id,chat_id,message_id,raw_path,original_chars,compressed_chars,sha256,created_at)
            VALUES($id,$chat,$msg,$path,$orig,$comp,$sha,$created)
            ON CONFLICT(id) DO UPDATE SET
                raw_path=excluded.raw_path,
                original_chars=excluded.original_chars,
                compressed_chars=excluded.compressed_chars
            """;
        cmd.Parameters.AddWithValue("$id", record.Id);
        cmd.Parameters.AddWithValue("$chat", record.ChatId);
        cmd.Parameters.AddWithValue("$msg", (object?)record.MessageId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", record.RawPath);
        cmd.Parameters.AddWithValue("$orig", record.OriginalChars);
        cmd.Parameters.AddWithValue("$comp", record.CompressedChars);
        cmd.Parameters.AddWithValue("$sha", record.Sha256);
        cmd.Parameters.AddWithValue("$created", (record.CreatedAt == default ? DateTime.UtcNow : record.CreatedAt).ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<ContextStateSnapshot?> GetContextStateAsync(
        string chatId,
        CancellationToken ct = default)
    {
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        EnsureSchema(con);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT summary,covered_from_seq,covered_to_seq,summary_tokens,last_compact_at,last_used_tokens,revision
            FROM context_state WHERE chat_id=$c
            """;
        cmd.Parameters.AddWithValue("$c", chatId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new ContextStateSnapshot
        {
            ChatId = chatId,
            Summary = r.GetString(0),
            CoveredFromSeq = r.GetInt64(1),
            CoveredToSeq = r.GetInt64(2),
            SummaryTokens = r.GetInt32(3),
            LastCompactAt = r.IsDBNull(4) ? null : ParseDate(r.GetString(4)),
            LastUsedTokens = r.GetInt32(5),
            Revision = r.GetInt32(6)
        };
    }

    public async Task<IReadOnlyList<ContextOpRecord>> GetOpsAsync(
        string chatId,
        int limit = 20,
        CancellationToken ct = default)
    {
        var list = new List<ContextOpRecord>();
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        EnsureSchema(con);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT id,chat_id,kind,created_at,tokens_before,tokens_after,freed,summary,model,undoable
            FROM context_ops WHERE chat_id=$c ORDER BY created_at DESC LIMIT $n
            """;
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$n", Math.Max(1, limit));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ContextOpRecord
            {
                Id = r.GetString(0),
                ChatId = r.GetString(1),
                Kind = r.GetString(2),
                CreatedAt = ParseDate(r.GetString(3)),
                TokensBefore = r.GetInt32(4),
                TokensAfter = r.GetInt32(5),
                Freed = r.GetInt32(6),
                Summary = r.GetString(7),
                Model = r.IsDBNull(8) ? null : r.GetString(8),
                Undoable = r.GetInt32(9) != 0
            });
        }
        return list;
    }

    private static IReadOnlyList<string> ParseRefs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json);
            return parsed ?? new List<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static DateTime ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return default;
        return DateTime.TryParse(value, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var dt)
            ? dt
            : default;
    }
}
