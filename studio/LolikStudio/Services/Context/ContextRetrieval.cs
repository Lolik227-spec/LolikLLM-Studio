using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LolikStudio.Models;
using Microsoft.Data.Sqlite;

namespace LolikStudio.Services.Context;

// (Retrieval models live in LolikStudio.Models.ContextModels.)

/// <summary>
/// Local, dependency-free retrieval: FTS5/BM25 over chat messages (with a LIKE fallback when
/// FTS5 is unavailable) plus an in-memory BM25 index over attached text files. Per-chat
/// isolation is enforced in SQL; no embeddings and no network calls are used.
/// </summary>
public sealed class ContextRetrieval
{
    private const int FileChunkTokens = 400;
    private const int SnippetRadius = 200;
    private const double K1 = 1.2;
    private const double B = 0.75;

    private static readonly Regex Word = new(@"[\p{L}\p{N}_]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IContextConnectionFactory _connections;
    private readonly bool _forceLike;
    private bool? _ftsAvailable;

    private readonly object _fileGate = new();
    private readonly List<FileChunk> _files = new();

    public ContextRetrieval(IContextConnectionFactory connections, bool forceLike = false)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _forceLike = forceLike;
    }

    public bool FtsAvailable => _ftsAvailable ?? false;

    public async Task<bool> IndexMessagesAsync(
        string chatId,
        IReadOnlyList<ContextMessage> messages,
        CancellationToken ct = default)
    {
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        ProjectMemoryStore.EnsureSchema(con);
        var fts = await EnsureFtsAsync(con, ct);

        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync(ct);

        await using (var del = con.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM context_messages_index WHERE chat_id=$c";
            del.Parameters.AddWithValue("$c", chatId);
            await del.ExecuteNonQueryAsync(ct);
        }
        if (fts)
        {
            await using var del = con.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM context_fts WHERE chat_id=$c";
            del.Parameters.AddWithValue("$c", chatId);
            await del.ExecuteNonQueryAsync(ct);
        }

        foreach (var message in messages)
        {
            if (string.IsNullOrEmpty(message.Content)) continue;

            await using (var insert = con.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO context_messages_index(chat_id,message_id,seq,role,content)
                    VALUES($c,$m,$s,$r,$t)
                    ON CONFLICT(chat_id,message_id) DO UPDATE SET
                        seq=excluded.seq, role=excluded.role, content=excluded.content
                    """;
                insert.Parameters.AddWithValue("$c", chatId);
                insert.Parameters.AddWithValue("$m", message.Id);
                insert.Parameters.AddWithValue("$s", message.Seq);
                insert.Parameters.AddWithValue("$r", message.Role);
                insert.Parameters.AddWithValue("$t", message.Content);
                await insert.ExecuteNonQueryAsync(ct);
            }

            if (fts)
            {
                await using var insert = con.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText =
                    "INSERT INTO context_fts(content,chat_id,message_id,seq,role) VALUES($t,$c,$m,$s,$r)";
                insert.Parameters.AddWithValue("$t", message.Content);
                insert.Parameters.AddWithValue("$c", chatId);
                insert.Parameters.AddWithValue("$m", message.Id);
                insert.Parameters.AddWithValue("$s", message.Seq);
                insert.Parameters.AddWithValue("$r", message.Role);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
        return fts;
    }

    public async Task<List<RetrievedSnippet>> SearchAsync(
        string chatId,
        string query,
        int topK = 5,
        CancellationToken ct = default)
    {
        var terms = Tokenize(query);
        if (terms.Count == 0 || topK <= 0 || string.IsNullOrWhiteSpace(chatId))
            return new List<RetrievedSnippet>();

        await using var con = await ContextDb.OpenAsync(_connections, ct);
        ProjectMemoryStore.EnsureSchema(con);
        var fts = await EnsureFtsAsync(con, ct);
        return fts
            ? await SearchFtsAsync(con, chatId, terms, topK, ct)
            : await SearchLikeAsync(con, chatId, terms, topK, ct);
    }

    private async Task<List<RetrievedSnippet>> SearchFtsAsync(
        SqliteConnection con,
        string chatId,
        IReadOnlyList<string> terms,
        int topK,
        CancellationToken ct)
    {
        var results = new List<RetrievedSnippet>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var match = string.Join(" OR ", terms.Select(t => "\"" + t.Replace("\"", "\"\"") + "\""));

        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT message_id,seq,content,role,bm25(context_fts) AS rank
            FROM context_fts
            WHERE context_fts MATCH $q AND chat_id=$c
            ORDER BY rank
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$q", match);
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$limit", Math.Max(topK * 4, 20));

        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.GetString(0);
            if (!seen.Add(id)) continue;
            var text = r.GetString(2);
            results.Add(new RetrievedSnippet
            {
                MessageId = id,
                ChatId = chatId,
                Seq = r.GetInt64(1),
                Role = r.GetString(3),
                Score = -r.GetDouble(4),
                Text = Snippet(text, terms)
            });
            if (results.Count >= topK) break;
        }
        return results;
    }

    private async Task<List<RetrievedSnippet>> SearchLikeAsync(
        SqliteConnection con,
        string chatId,
        IReadOnlyList<string> terms,
        int topK,
        CancellationToken ct)
    {
        var candidates = new List<(string Id, long Seq, string Role, string Text)>();
        var sql = new StringBuilder("SELECT message_id,seq,role,content FROM context_messages_index WHERE chat_id=$c AND (");
        for (var i = 0; i < terms.Count; i++)
        {
            if (i > 0) sql.Append(" OR ");
            sql.Append("content LIKE $t").Append(i).Append(" ESCAPE '\\'");
        }
        sql.Append(") ORDER BY seq LIMIT 500");

        await using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = sql.ToString();
            cmd.Parameters.AddWithValue("$c", chatId);
            for (var i = 0; i < terms.Count; i++)
                cmd.Parameters.AddWithValue("$t" + i, "%" + EscapeLike(terms[i]) + "%");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                candidates.Add((r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3)));
        }

        return candidates
            .Select(c => new { c.Id, c.Seq, c.Role, c.Text, Score = ScoreLike(c.Text, terms) })
            .Where(c => c.Score > 0)
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Seq)
            .Take(topK)
            .Select(c => new RetrievedSnippet
            {
                MessageId = c.Id,
                ChatId = chatId,
                Seq = c.Seq,
                Role = c.Role,
                Score = c.Score,
                Text = Snippet(c.Text, terms)
            })
            .ToList();
    }

    // ---- attached text files --------------------------------------------------------------

    public void IndexFile(string name, string text)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(text)) return;
        var chunks = ChunkFile(text);
        lock (_fileGate)
        {
            _files.RemoveAll(f => string.Equals(f.Name, name, StringComparison.Ordinal));
            for (var i = 0; i < chunks.Count; i++)
                _files.Add(new FileChunk(name, i, chunks[i], TokenEstimator.EstimateTokens(chunks[i])));
        }
    }

    public void ClearFileIndex()
    {
        lock (_fileGate) _files.Clear();
    }

    public IReadOnlyList<RetrievedSnippet> SearchFiles(string query, int topK = 3)
    {
        var terms = Tokenize(query);
        if (terms.Count == 0 || topK <= 0) return Array.Empty<RetrievedSnippet>();

        List<FileChunk> snapshot;
        lock (_fileGate) snapshot = _files.ToList();
        if (snapshot.Count == 0) return Array.Empty<RetrievedSnippet>();

        var n = snapshot.Count;
        var avgLen = Math.Max(1.0, snapshot.Average(f => Math.Max(1, f.Tokens)));
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            var count = snapshot.Count(f => Contains(f.Text, term));
            df[term] = count;
        }

        var scored = new List<(FileChunk Chunk, double Score)>();
        foreach (var chunk in snapshot)
        {
            var score = Bm25(chunk.Text, chunk.Tokens, terms, df, n, avgLen);
            if (score > 0) scored.Add((chunk, score));
        }

        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<RetrievedSnippet>();
        foreach (var item in scored
                     .OrderByDescending(s => s.Score)
                     .ThenBy(s => s.Chunk.Name, StringComparer.Ordinal)
                     .ThenBy(s => s.Chunk.Index))
        {
            if (!seenFiles.Add(item.Chunk.Name)) continue;
            result.Add(new RetrievedSnippet
            {
                MessageId = $"file:{item.Chunk.Name}#{item.Chunk.Index}",
                ChatId = "",
                FileName = item.Chunk.Name,
                Seq = item.Chunk.Index,
                Score = item.Score,
                Text = Truncate(item.Chunk.Text, SnippetRadius * 2)
            });
            if (result.Count >= topK) break;
        }
        return result;
    }

    // ---- helpers --------------------------------------------------------------------------

    private async Task<bool> EnsureFtsAsync(SqliteConnection con, CancellationToken ct)
    {
        if (_forceLike)
        {
            _ftsAvailable = false;
            return false;
        }
        if (_ftsAvailable.HasValue) return _ftsAvailable.Value;

        try
        {
            await using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS context_fts
                USING fts5(content, chat_id UNINDEXED, message_id UNINDEXED, seq UNINDEXED, role UNINDEXED, tokenize='unicode61')
                """;
            await cmd.ExecuteNonQueryAsync(ct);
            _ftsAvailable = true;
        }
        catch (SqliteException)
        {
            _ftsAvailable = false;
        }
        catch (Exception)
        {
            _ftsAvailable = false;
        }
        return _ftsAvailable.Value;
    }

    public static List<string> Tokenize(string? query)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Word.Matches(query ?? ""))
        {
            var token = m.Value.ToLowerInvariant();
            if (token.Length < 2) continue;
            if (seen.Add(token)) result.Add(token);
        }
        return result;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static double ScoreLike(string text, IReadOnlyList<string> terms)
    {
        var score = 0.0;
        foreach (var term in terms)
        {
            var count = CountOccurrences(text, term);
            if (count == 0) continue;
            score += count / (1.0 + Math.Log10(1 + text.Length));
        }
        return score;
    }

    private static double Bm25(
        string text,
        int length,
        IReadOnlyList<string> terms,
        IReadOnlyDictionary<string, int> df,
        int n,
        double avgLen)
    {
        var score = 0.0;
        foreach (var term in terms)
        {
            var tf = CountOccurrences(text, term);
            if (tf == 0) continue;
            var docs = df.TryGetValue(term, out var d) ? d : 0;
            var idf = Math.Log(1 + (n - docs + 0.5) / (docs + 0.5));
            score += idf * (tf * (K1 + 1)) / (tf + K1 * (1 - B + B * length / avgLen));
        }
        return score;
    }

    private static int CountOccurrences(string text, string term) =>
        Contains(text, term) ? Regex.Matches(text, Regex.Escape(term), RegexOptions.IgnoreCase).Count : 0;

    private static bool Contains(string text, string term) =>
        text.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static string Snippet(string text, IReadOnlyList<string> terms)
    {
        var idx = -1;
        foreach (var term in terms)
        {
            var found = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (idx < 0 || found < idx)) idx = found;
        }
        if (idx < 0) idx = 0;

        var start = Math.Max(0, idx - SnippetRadius);
        var len = Math.Min(text.Length - start, SnippetRadius * 2);
        var body = text.Substring(start, len);
        var prefix = start > 0 ? "\u2026" : "";
        var suffix = start + len < text.Length ? "\u2026" : "";
        return prefix + body + suffix;
    }

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;
        return text[..max].TrimEnd() + "\u2026";
    }

    private static List<string> ChunkFile(string text)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        var tokens = 0;

        void Flush()
        {
            if (current.Length == 0) return;
            chunks.Add(current.ToString().TrimEnd());
            current.Clear();
            tokens = 0;
        }

        foreach (var rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine;
            var lineTokens = TokenEstimator.EstimateTokens(line);
            if (lineTokens > FileChunkTokens)
            {
                Flush();
                chunks.AddRange(SplitLongLine(line));
                continue;
            }

            if (current.Length > 0 && tokens + lineTokens > FileChunkTokens)
                Flush();

            current.Append(line).Append('\n');
            tokens += lineTokens;
        }
        Flush();
        return chunks;
    }

    private static IEnumerable<string> SplitLongLine(string line)
    {
        var targetChars = FileChunkTokens * 3;
        for (var offset = 0; offset < line.Length; offset += targetChars)
        {
            var len = Math.Min(targetChars, line.Length - offset);
            yield return line.Substring(offset, len);
        }
    }

    private readonly record struct FileChunk(string Name, int Index, string Text, int Tokens);
}
