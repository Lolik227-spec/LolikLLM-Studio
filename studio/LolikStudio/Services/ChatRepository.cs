using System.IO;
using System.Text.Json;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using Microsoft.Data.Sqlite;

namespace LolikStudio.Services;

public interface IChatRepository
{
    string Kind { get; }
    Task<List<ChatSession>> GetChatsAsync(string? search = null, CancellationToken ct = default);
    Task<ChatSession?> GetChatAsync(string id, CancellationToken ct = default);
    Task UpsertChatAsync(ChatSession chat, CancellationToken ct = default);
    Task DeleteChatAsync(string id, CancellationToken ct = default);
    Task<List<StoredMessage>> GetMessagesAsync(string chatId, CancellationToken ct = default);
    Task<StoredMessage> AddMessageAsync(StoredMessage message, CancellationToken ct = default);
    Task UpdateMessageAsync(StoredMessage message, CancellationToken ct = default);
    Task DeleteMessageAsync(string chatId, string messageId, CancellationToken ct = default);
    Task DeleteMessagesAfterAsync(string chatId, long seq, CancellationToken ct = default);
}

public static class ChatRepositoryFactory
{
    public static async Task<IChatRepository> CreateAsync()
    {
        try
        {
            var repo = new SqliteChatRepository();
            await repo.InitializeAsync();
            Log.Info("Chat history storage: SQLite (WAL)");
            return repo;
        }
        catch (Exception ex)
        {
            Log.Error("SQLite unavailable, falling back to JSON chat storage", ex);
            var repo = new JsonChatRepository();
            await repo.InitializeAsync();
            return repo;
        }
    }
}

internal static class DataPaths
{
    public static string Root
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LolikLLM");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string DbPath => Path.Combine(Root, "studio.db");
    public static string JsonPath => Path.Combine(Root, "studio-chats.json");
}

public sealed class SqliteChatRepository : IChatRepository
{
    public string Kind => "SQLite";

    private string ConnectionString =>
        new SqliteConnectionStringBuilder
        {
            DataSource = DataPaths.DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            // Applied to every pooled connection, not only to the initialization one.
            DefaultTimeout = 5
        }.ToString();

    public async Task InitializeAsync()
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync();
        await ExecAsync(con, "PRAGMA journal_mode=WAL;");
        await ExecAsync(con, "PRAGMA synchronous=FULL;");
        await ExecAsync(con, "PRAGMA foreign_keys=ON;");
        await ExecAsync(con, "PRAGMA busy_timeout=5000;");
        await ExecAsync(con, """
            CREATE TABLE IF NOT EXISTS chats(
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                model_id TEXT NULL,
                system_prompt TEXT NULL,
                temperature REAL NOT NULL DEFAULT 0.7,
                top_p REAL NOT NULL DEFAULT 0.95,
                top_k INTEGER NOT NULL DEFAULT 40,
                max_tokens INTEGER NOT NULL DEFAULT 1024,
                context_size INTEGER NOT NULL DEFAULT 65536,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS messages(
                id TEXT PRIMARY KEY,
                chat_id TEXT NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL DEFAULT '',
                reasoning TEXT NOT NULL DEFAULT '',
                model TEXT NULL,
                created_at TEXT NOT NULL,
                tokens INTEGER NULL,
                tps REAL NULL,
                elapsed_ms REAL NULL,
                attachments TEXT NOT NULL DEFAULT '[]'
            );
            CREATE INDEX IF NOT EXISTS ix_messages_chat ON messages(chat_id);
            """);
    }

    private static async Task ExecAsync(SqliteConnection con, string sql, CancellationToken ct = default)
    {
        await using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<ChatSession>> GetChatsAsync(string? search = null, CancellationToken ct = default)
    {
        var list = new List<ChatSession>();
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        if (string.IsNullOrWhiteSpace(search))
        {
            cmd.CommandText = "SELECT * FROM chats ORDER BY updated_at DESC";
        }
        else
        {
            cmd.CommandText = """
                SELECT * FROM chats c
                WHERE c.title LIKE $q OR EXISTS(SELECT 1 FROM messages m WHERE m.chat_id = c.id AND m.content LIKE $q)
                ORDER BY c.updated_at DESC
                """;
            cmd.Parameters.AddWithValue("$q", "%" + search.Trim() + "%");
        }
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadChat(r));
        return list;
    }

    public async Task<ChatSession?> GetChatAsync(string id, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT * FROM chats WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadChat(r) : null;
    }

    private static ChatSession ReadChat(SqliteDataReader r)
    {
        return new ChatSession
        {
            Id = r.GetString(r.GetOrdinal("id")),
            Title = r.GetString(r.GetOrdinal("title")),
            ModelId = r.IsDBNull(r.GetOrdinal("model_id")) ? null : r.GetString(r.GetOrdinal("model_id")),
            SystemPrompt = r.IsDBNull(r.GetOrdinal("system_prompt")) ? "" : r.GetString(r.GetOrdinal("system_prompt")),
            Temperature = r.GetDouble(r.GetOrdinal("temperature")),
            TopP = r.GetDouble(r.GetOrdinal("top_p")),
            TopK = r.GetInt32(r.GetOrdinal("top_k")),
            MaxTokens = r.GetInt32(r.GetOrdinal("max_tokens")),
            ContextSize = r.GetInt32(r.GetOrdinal("context_size")),
            CreatedAt = ParseDate(r.GetString(r.GetOrdinal("created_at"))),
            UpdatedAt = ParseDate(r.GetString(r.GetOrdinal("updated_at")))
        };
    }

    public async Task UpsertChatAsync(ChatSession chat, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO chats(id,title,model_id,system_prompt,temperature,top_p,top_k,max_tokens,context_size,created_at,updated_at)
            VALUES($id,$title,$model,$sys,$temp,$topp,$topk,$max,$ctx,$created,$updated)
            ON CONFLICT(id) DO UPDATE SET
                title=excluded.title, model_id=excluded.model_id, system_prompt=excluded.system_prompt,
                temperature=excluded.temperature, top_p=excluded.top_p, top_k=excluded.top_k,
                max_tokens=excluded.max_tokens, context_size=excluded.context_size, updated_at=excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$id", chat.Id);
        cmd.Parameters.AddWithValue("$title", chat.Title);
        cmd.Parameters.AddWithValue("$model", (object?)chat.ModelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sys", chat.SystemPrompt ?? "");
        cmd.Parameters.AddWithValue("$temp", chat.Temperature);
        cmd.Parameters.AddWithValue("$topp", chat.TopP);
        cmd.Parameters.AddWithValue("$topk", chat.TopK);
        cmd.Parameters.AddWithValue("$max", chat.MaxTokens);
        cmd.Parameters.AddWithValue("$ctx", chat.ContextSize);
        cmd.Parameters.AddWithValue("$created", chat.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", chat.UpdatedAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteChatAsync(string id, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync(ct);
        await using (var cmd = con.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM messages WHERE chat_id=$id; DELETE FROM chats WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<List<StoredMessage>> GetMessagesAsync(string chatId, CancellationToken ct = default)
    {
        var list = new List<StoredMessage>();
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT rowid AS seq, * FROM messages WHERE chat_id=$id ORDER BY rowid";
        cmd.Parameters.AddWithValue("$id", chatId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var attachmentsJson = r.IsDBNull(r.GetOrdinal("attachments")) ? "[]" : r.GetString(r.GetOrdinal("attachments"));
            List<AttachmentData> attachments;
            try { attachments = JsonSerializer.Deserialize<List<AttachmentData>>(attachmentsJson) ?? new(); }
            catch { attachments = new(); }
            list.Add(new StoredMessage
            {
                Seq = r.GetInt64(r.GetOrdinal("seq")),
                Id = r.GetString(r.GetOrdinal("id")),
                ChatId = r.GetString(r.GetOrdinal("chat_id")),
                Role = r.GetString(r.GetOrdinal("role")),
                Content = r.GetString(r.GetOrdinal("content")),
                Reasoning = r.GetString(r.GetOrdinal("reasoning")),
                Model = r.IsDBNull(r.GetOrdinal("model")) ? null : r.GetString(r.GetOrdinal("model")),
                CreatedAt = ParseDate(r.GetString(r.GetOrdinal("created_at"))),
                Tokens = r.IsDBNull(r.GetOrdinal("tokens")) ? null : r.GetInt32(r.GetOrdinal("tokens")),
                Tps = r.IsDBNull(r.GetOrdinal("tps")) ? null : r.GetDouble(r.GetOrdinal("tps")),
                ElapsedMs = r.IsDBNull(r.GetOrdinal("elapsed_ms")) ? null : r.GetDouble(r.GetOrdinal("elapsed_ms")),
                Attachments = attachments
            });
        }
        return list;
    }

    public async Task<StoredMessage> AddMessageAsync(StoredMessage message, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages(id,chat_id,role,content,reasoning,model,created_at,tokens,tps,elapsed_ms,attachments)
            VALUES($id,$chat,$role,$content,$reasoning,$model,$created,$tokens,$tps,$elapsed,$att)
            """;
        AddMessageParams(cmd, message);
        await cmd.ExecuteNonQueryAsync(ct);
        await using (var seqCmd = con.CreateCommand())
        {
            seqCmd.CommandText = "SELECT last_insert_rowid()";
            message.Seq = Convert.ToInt64(await seqCmd.ExecuteScalarAsync(ct));
        }
        return message;
    }

    public async Task UpdateMessageAsync(StoredMessage message, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            UPDATE messages SET content=$content, reasoning=$reasoning, model=$model, tokens=$tokens,
                tps=$tps, elapsed_ms=$elapsed, attachments=$att, role=$role, created_at=$created
                WHERE id=$id AND chat_id=$chat
            """;
        AddMessageParams(cmd, message);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddMessageParams(SqliteCommand cmd, StoredMessage m)
    {
        cmd.Parameters.AddWithValue("$id", m.Id);
        cmd.Parameters.AddWithValue("$chat", m.ChatId);
        cmd.Parameters.AddWithValue("$role", m.Role);
        cmd.Parameters.AddWithValue("$content", m.Content ?? "");
        cmd.Parameters.AddWithValue("$reasoning", m.Reasoning ?? "");
        cmd.Parameters.AddWithValue("$model", (object?)m.Model ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", m.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$tokens", (object?)m.Tokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tps", (object?)m.Tps ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$elapsed", (object?)m.ElapsedMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$att", JsonSerializer.Serialize(m.Attachments ?? new()));
    }

    public async Task DeleteMessageAsync(string chatId, string messageId, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE chat_id=$chat AND id=$id";
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$id", messageId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteMessagesAfterAsync(string chatId, long seq, CancellationToken ct = default)
    {
        await using var con = new SqliteConnection(ConnectionString);
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE chat_id=$chat AND rowid > $seq";
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$seq", seq);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static DateTime ParseDate(string value)
        => DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTime.UtcNow;
}

/// <summary>Fallback storage when SQLite cannot be loaded: single JSON file, atomic replace on every write.</summary>
public sealed class JsonChatRepository : IChatRepository
{
    private sealed class DbRoot
    {
        public List<ChatSession> Chats { get; set; } = new();
        public List<StoredMessage> Messages { get; set; } = new();
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DbRoot? _db;

    public string Kind => "JSON";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(DataPaths.Root);
        await LoadAsync();
    }

    private async Task<DbRoot> LoadAsync()
    {
        if (_db != null) return _db;
        if (File.Exists(DataPaths.JsonPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(DataPaths.JsonPath);
                _db = JsonSerializer.Deserialize<DbRoot>(json) ?? new DbRoot();
            }
            catch (Exception ex)
            {
                Log.Error("Chat JSON was corrupt; preserving it as .corrupt backup", ex);
                try { File.Copy(DataPaths.JsonPath, DataPaths.JsonPath + ".corrupt", overwrite: true); } catch { }
                _db = new DbRoot();
            }
        }
        else _db = new DbRoot();
        return _db;
    }

    private async Task PersistAsync(DbRoot db)
    {
        var tmp = DataPaths.JsonPath + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(db, new JsonSerializerOptions { WriteIndented = false }));
        if (File.Exists(DataPaths.JsonPath)) File.Replace(tmp, DataPaths.JsonPath, null);
        else File.Move(tmp, DataPaths.JsonPath);
    }

    public async Task<List<ChatSession>> GetChatsAsync(string? search = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            IEnumerable<ChatSession> q = db.Chats;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                q = q.Where(c => c.Title.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                                 db.Messages.Any(m => m.ChatId == c.Id && m.Content.Contains(s, StringComparison.OrdinalIgnoreCase)));
            }
            return q.OrderByDescending(c => c.UpdatedAt).ToList();
        }
        finally { _gate.Release(); }
    }

    public async Task<ChatSession?> GetChatAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            return db.Chats.FirstOrDefault(c => c.Id == id);
        }
        finally { _gate.Release(); }
    }

    public async Task UpsertChatAsync(ChatSession chat, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            var idx = db.Chats.FindIndex(c => c.Id == chat.Id);
            if (idx >= 0) db.Chats[idx] = chat; else db.Chats.Add(chat);
            await PersistAsync(db);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteChatAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            db.Chats.RemoveAll(c => c.Id == id);
            db.Messages.RemoveAll(m => m.ChatId == id);
            await PersistAsync(db);
        }
        finally { _gate.Release(); }
    }

    public async Task<List<StoredMessage>> GetMessagesAsync(string chatId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            return db.Messages.Where(m => m.ChatId == chatId).OrderBy(m => m.Seq).ToList();
        }
        finally { _gate.Release(); }
    }

    public async Task<StoredMessage> AddMessageAsync(StoredMessage message, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            message.Seq = (db.Messages.Count == 0 ? 0 : db.Messages.Max(m => m.Seq)) + 1;
            db.Messages.Add(message);
            await PersistAsync(db);
            return message;
        }
        finally { _gate.Release(); }
    }

    public async Task UpdateMessageAsync(StoredMessage message, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            var idx = db.Messages.FindIndex(m => m.Id == message.Id && m.ChatId == message.ChatId);
            if (idx >= 0) db.Messages[idx] = message;
            await PersistAsync(db);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteMessageAsync(string chatId, string messageId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            db.Messages.RemoveAll(m => m.ChatId == chatId && m.Id == messageId);
            await PersistAsync(db);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteMessagesAfterAsync(string chatId, long seq, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var db = await LoadAsync();
            db.Messages.RemoveAll(m => m.ChatId == chatId && m.Seq > seq);
            await PersistAsync(db);
        }
        finally { _gate.Release(); }
    }
}
