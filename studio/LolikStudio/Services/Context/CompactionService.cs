using System.Globalization;
using System.Text;
using LolikStudio.Models;
using Microsoft.Data.Sqlite;

namespace LolikStudio.Services.Context;

/// <summary>The currently loaded local model, called through the studio's generation queue.</summary>
public interface ILocalCompleter
{
    Task<string> CompleteAsync(string system, string user, int maxTokens, CancellationToken ct);
}

/// <summary>
/// Prompt text for map-reduce compaction. The backend intentionally duplicates these strings
/// in <c>server/LolikBackend/Context/ContextCompactor.cs</c> — the two assemblies must not
/// reference each other.
/// </summary>
public static class CompactionPrompts
{
    public const string System = """
        You are Lolik's context compactor. You turn a conversation into a compact, durable project memory for another assistant that will continue the work.
        Rules:
        - Write in the same language as the conversation.
        - Be factual, specific and terse. Keep exact file paths, commands, versions, class/function/variable names, error text and numbers.
        - Never invent facts. If something is unknown, omit it.
        - Return ONLY the section blocks below, in this exact order. Use the headers verbatim, each on its own line, with 1-6 short bullet points under each.
        - Keep the running summary unless the new chunk corrects it. Only rewrite sections that change.

        Project Overview
        Architecture
        User Requirements
        Technical Decisions
        Current Tasks
        Completed Tasks
        Known Bugs
        Important Files
        Test Results
        Performance Results
        Pending Questions
        Recent Important Messages
        Current Project State
        Changed Files
        Identifiers
        """;

    public static string BuildChunkPrompt(string? runningSummary, string chunkText, int index, int count)
    {
        var running = string.IsNullOrWhiteSpace(runningSummary) ? "(empty)" : runningSummary;
        return $"""
            Update the running project memory with this conversation chunk.
            Keep existing facts unless the chunk corrects them. Rewrite only sections that change.
            Return the complete updated section block (all headers in the canonical order).

            ## Running summary
            {running}

            ## New chunk {index + 1}/{count}
            {chunkText}
            """;
    }

    public static string SerializeSections(IReadOnlyDictionary<string, string> sections)
    {
        var sb = new StringBuilder();
        foreach (var name in ContextSections.All)
        {
            if (!sections.TryGetValue(name, out var content) || string.IsNullOrWhiteSpace(content)) continue;
            sb.Append("## ").Append(name).Append('\n').Append(content.Trim()).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    public static Dictionary<string, string> ParseSections(string? text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return result;

        var lines = text.Replace("\r\n", "\n").Split('\n');
        string? current = null;
        var buffer = new StringBuilder();

        void Flush()
        {
            if (current == null) return;
            var content = buffer.ToString().Trim();
            if (content.Length > 0)
                result[current] = ProjectMemoryStore.CapSection(content);
            buffer.Clear();
        }

        foreach (var line in lines)
        {
            var cleaned = ContextSections.CleanHeading(line);
            if (ContextSections.IsKnown(cleaned))
            {
                Flush();
                current = ContextSections.Normalize(cleaned);
            }
            else if (current != null)
            {
                buffer.Append(line).Append('\n');
            }
        }
        Flush();

        if (result.Count == 0)
        {
            var raw = text.Trim();
            if (raw.Length > 0)
                result["Current Project State"] = ProjectMemoryStore.CapSection(raw);
        }
        return result;
    }

    public static void MergeSections(
        IDictionary<string, string> running,
        IReadOnlyDictionary<string, string> incoming)
    {
        foreach (var name in ContextSections.All)
        {
            if (!incoming.TryGetValue(name, out var content) || string.IsNullOrWhiteSpace(content)) continue;
            running[name] = ProjectMemoryStore.CapSection(content);
        }
    }
}

public sealed class MessageChunk
{
    public IReadOnlyList<ContextMessage> Messages { get; init; } = Array.Empty<ContextMessage>();
    public int Tokens { get; init; }
    public string Text { get; init; } = "";
}

/// <summary>
/// Manual/auto compaction. Preview never writes; Apply persists <c>context_ops</c>,
/// <c>context_state</c> (+ history for undo) and project memory sections; Undo restores only
/// the previous <c>context_state</c> revision. Original messages are never modified.
/// </summary>
public sealed class CompactionService
{
    public const int DefaultKeepRecent = 6;
    public const int DefaultChunkTokens = 12000;
    public const int DefaultMaxSummaryTokens = 1200;
    public const double DefaultPrefillTps = 1000;

    private readonly ILocalCompleter _completer;
    private readonly ProjectMemoryStore _memory;
    private readonly IContextConnectionFactory _connections;

    public CompactionService(ILocalCompleter completer, IContextConnectionFactory connections)
    {
        _completer = completer ?? throw new ArgumentNullException(nameof(completer));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _memory = new ProjectMemoryStore(_connections);
    }

    public async Task<CompactPlan> PreviewAsync(CompactRequest request, CancellationToken ct = default)
    {
        if (request.Busy)
            throw new InvalidOperationException("Compaction is refused while a generation is streaming.");

        var ordered = request.Messages
            .OrderBy(m => m.Seq)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();

        var state = request.State ?? await _memory.GetContextStateAsync(request.ChatId, ct);
        var currentCovered = state?.CoveredToSeq ?? request.CurrentCoveredToSeq ?? 0;
        var keepRecent = Math.Max(0, request.KeepRecent);
        var end = SelectCoverableEnd(ordered, keepRecent);

        var start = 0;
        if (currentCovered > 0)
        {
            while (start < ordered.Count && ordered[start].Seq <= currentCovered) start++;
        }

        var covered = end > start
            ? ordered.GetRange(start, end - start)
            : new List<ContextMessage>();

        var compressor = new ToolOutputCompressor();
        var tokensBefore = EstimateWorking(ordered, compressor);

        var running = state is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : CompactionPrompts.ParseSections(state.Summary);

        var chunks = BuildChunks(covered, request.ChunkTokens <= 0 ? DefaultChunkTokens : request.ChunkTokens,
            m => WorkingContent(m, compressor));

        if (covered.Count == 0)
        {
            var existingSummary = state?.Summary ?? CompactionPrompts.SerializeSections(running);
            return BuildPlan(request, ordered, covered, running, existingSummary, tokensBefore,
                tokensBefore, chunks.Count, end, start, noOpReason: "nothing-new-to-compact");
        }

        var chunkIndex = 0;
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            var user = CompactionPrompts.BuildChunkPrompt(
                CompactionPrompts.SerializeSections(running), chunk.Text, chunkIndex, chunks.Count);
            var response = await _completer.CompleteAsync(
                CompactionPrompts.System, user, request.MaxSummaryTokens <= 0 ? DefaultMaxSummaryTokens : request.MaxSummaryTokens, ct);
            CompactionPrompts.MergeSections(running, CompactionPrompts.ParseSections(response));
            chunkIndex++;
        }

        var summary = CompactionPrompts.SerializeSections(running);
        var summaryTokens = TokenEstimator.EstimateTokens(summary);

        var coveredTo = covered[^1].Seq;
        var after = ordered.Where(m => m.Seq > coveredTo).ToList();
        var tokensAfter = summaryTokens + EstimateWorking(after, compressor);

        return BuildPlan(request, ordered, covered, running, summary, tokensBefore,
            tokensAfter, chunks.Count, end, start, noOpReason: null);
    }

    public async Task<CompactApplyResult> ApplyAsync(CompactPlan plan, CancellationToken ct = default)
    {
        if (plan.Busy)
            throw new InvalidOperationException("Compaction is refused while a generation is streaming.");

        await using var con = await ContextDb.OpenAsync(_connections, ct);
        ProjectMemoryStore.EnsureSchema(con);
        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync(ct);

        var current = await ReadStateAsync(con, tx, plan.ChatId, ct);
        if (current != null && current.CoveredToSeq >= plan.CoveredToSeq)
        {
            await tx.CommitAsync(ct);
            return new CompactApplyResult { Applied = false, AlreadyApplied = true, State = current };
        }

        var now = DateTime.UtcNow;
        var newRevision = (current?.Revision ?? 0) + 1;

        if (current != null)
        {
            await ArchiveStateAsync(con, tx, current, now, ct);
        }
        else
        {
            // Baseline revision 0 so the very first compaction can be undone back to "no state".
            await ArchiveStateAsync(con, tx, new ContextStateSnapshot
            {
                ChatId = plan.ChatId,
                Summary = "",
                CoveredFromSeq = 0,
                CoveredToSeq = 0,
                SummaryTokens = 0,
                LastCompactAt = null,
                LastUsedTokens = 0,
                Revision = 0
            }, now, ct);
        }

        var opId = Guid.NewGuid().ToString("N");
        await using (var op = con.CreateCommand())
        {
            op.Transaction = tx;
            op.CommandText = """
                INSERT INTO context_ops(id,chat_id,kind,created_at,tokens_before,tokens_after,freed,summary,model,undoable)
                VALUES($id,$chat,$kind,$created,$before,$after,$freed,$summary,$model,1)
                """;
            op.Parameters.AddWithValue("$id", opId);
            op.Parameters.AddWithValue("$chat", plan.ChatId);
            op.Parameters.AddWithValue("$kind", plan.Auto ? "auto" : "manual");
            op.Parameters.AddWithValue("$created", now.ToString("O"));
            op.Parameters.AddWithValue("$before", plan.TokensBefore);
            op.Parameters.AddWithValue("$after", plan.TokensAfter);
            op.Parameters.AddWithValue("$freed", plan.Freed);
            op.Parameters.AddWithValue("$summary", plan.Summary ?? "");
            op.Parameters.AddWithValue("$model", (object?)plan.ModelName ?? DBNull.Value);
            await op.ExecuteNonQueryAsync(ct);
        }

        await WriteStateAsync(con, tx, plan.ChatId, plan.Summary ?? "", plan.CoveredFromSeq, plan.CoveredToSeq,
            plan.SummaryTokens, now, plan.TokensAfter, newRevision, ct);

        await UpsertMemorySectionsAsync(con, tx, plan, now, ct);
        await tx.CommitAsync(ct);

        var state = new ContextStateSnapshot
        {
            ChatId = plan.ChatId,
            Summary = plan.Summary ?? "",
            CoveredFromSeq = plan.CoveredFromSeq,
            CoveredToSeq = plan.CoveredToSeq,
            SummaryTokens = plan.SummaryTokens,
            LastCompactAt = now,
            LastUsedTokens = plan.TokensAfter,
            Revision = newRevision
        };
        return new CompactApplyResult { Applied = true, OpId = opId, State = state };
    }

    public async Task<CompactUndoResult> UndoAsync(string chatId, CancellationToken ct = default)
    {
        await using var con = await ContextDb.OpenAsync(_connections, ct);
        ProjectMemoryStore.EnsureSchema(con);
        await using var tx = (SqliteTransaction)await con.BeginTransactionAsync(ct);

        ContextStateSnapshot? previous = null;
        await using (var read = con.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT revision,summary,covered_from_seq,covered_to_seq,summary_tokens,last_compact_at,last_used_tokens
                FROM context_state_history WHERE chat_id=$c ORDER BY revision DESC LIMIT 1
                """;
            read.Parameters.AddWithValue("$c", chatId);
            await using var r = await read.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                previous = new ContextStateSnapshot
                {
                    ChatId = chatId,
                    Revision = r.GetInt32(0),
                    Summary = r.GetString(1),
                    CoveredFromSeq = r.GetInt64(2),
                    CoveredToSeq = r.GetInt64(3),
                    SummaryTokens = r.GetInt32(4),
                    LastCompactAt = r.IsDBNull(5) ? null : ParseDate(r.GetString(5)),
                    LastUsedTokens = r.GetInt32(6)
                };
            }
        }

        if (previous == null)
        {
            await tx.CommitAsync(ct);
            return new CompactUndoResult { Restored = false };
        }

        var current = await ReadStateAsync(con, tx, chatId, ct);
        var revision = Math.Max(current?.Revision ?? 0, previous.Revision) + 1;
        var now = DateTime.UtcNow;
        // Stamp the undo itself so the cooldown is not bypassed right after restoring.
        await WriteStateAsync(con, tx, chatId, previous.Summary, previous.CoveredFromSeq,
            previous.CoveredToSeq, previous.SummaryTokens, now,
            previous.LastUsedTokens, revision, ct);

        await using (var del = con.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM context_state_history WHERE chat_id=$c AND revision=$r";
            del.Parameters.AddWithValue("$c", chatId);
            del.Parameters.AddWithValue("$r", previous.Revision);
            await del.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);

        return new CompactUndoResult
        {
            Restored = true,
            State = new ContextStateSnapshot
            {
                ChatId = chatId,
                Summary = previous.Summary,
                CoveredFromSeq = previous.CoveredFromSeq,
                CoveredToSeq = previous.CoveredToSeq,
                SummaryTokens = previous.SummaryTokens,
                LastCompactAt = now,
                LastUsedTokens = previous.LastUsedTokens,
                Revision = revision
            }
        };
    }

    // ---- pure helpers (also used by self-tests) -------------------------------------------

    /// <summary>
    /// Returns the exclusive end index of the coverable range: everything except the last
    /// <paramref name="keepRecent"/> messages, never splitting a tool call/result pair and never
    /// covering an unresolved tool call.
    /// </summary>
    public static int SelectCoverableEnd(IReadOnlyList<ContextMessage> ordered, int keepRecent)
    {
        var count = ordered.Count;
        var end = Math.Max(0, count - Math.Max(0, keepRecent));
        if (end <= 0) return 0;

        var callIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var resultIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            foreach (var id in ordered[i].ToolCallIds)
                if (!callIndex.ContainsKey(id)) callIndex[id] = i;
            if (!string.IsNullOrEmpty(ordered[i].ToolResultOfId) &&
                !resultIndex.ContainsKey(ordered[i].ToolResultOfId!))
                resultIndex[ordered[i].ToolResultOfId!] = i;
        }

        var changed = true;
        while (changed && end > 0)
        {
            changed = false;
            for (var i = 0; i < end; i++)
            {
                var m = ordered[i];
                if (m.HasUnresolvedToolCall)
                {
                    end = i;
                    changed = true;
                    break;
                }

                var shrink = false;
                foreach (var id in m.ToolCallIds)
                {
                    if (!resultIndex.TryGetValue(id, out var ridx) || ridx >= end)
                    {
                        shrink = true;
                        break;
                    }
                }
                if (shrink)
                {
                    end = i;
                    changed = true;
                    break;
                }

                if (!string.IsNullOrEmpty(m.ToolResultOfId))
                {
                    if (!callIndex.TryGetValue(m.ToolResultOfId!, out var cidx) || cidx >= end)
                    {
                        end = i;
                        changed = true;
                        break;
                    }
                }
            }
        }
        return Math.Max(0, end);
    }

    /// <summary>
    /// Chunks messages so no message is split across chunks. A single oversized message forms
    /// its own chunk (tool outputs are normally compressed first).
    /// </summary>
    public static IReadOnlyList<MessageChunk> BuildChunks(
        IReadOnlyList<ContextMessage> messages,
        int chunkTokens,
        Func<ContextMessage, string>? contentSelector = null)
    {
        var limit = Math.Max(256, chunkTokens);
        var result = new List<MessageChunk>();
        var current = new List<ContextMessage>();
        var text = new StringBuilder();
        var tokens = 0;

        void Flush()
        {
            if (current.Count == 0) return;
            result.Add(new MessageChunk
            {
                Messages = current.ToList(),
                Tokens = tokens,
                Text = text.ToString()
            });
            current.Clear();
            text.Clear();
            tokens = 0;
        }

        foreach (var message in messages)
        {
            var content = contentSelector?.Invoke(message) ?? message.Content;
            var messageTokens = TokenEstimator.EstimateWithOverhead(content);

            if (current.Count > 0 && tokens + messageTokens > limit)
                Flush();

            current.Add(message);
            text.Append('[').Append(message.Role).Append("] ").Append(content).Append('\n');
            tokens += messageTokens;

            if (tokens > limit)
                Flush();
        }
        Flush();
        return result;
    }

    private CompactPlan BuildPlan(
        CompactRequest request,
        IReadOnlyList<ContextMessage> ordered,
        IReadOnlyList<ContextMessage> covered,
        Dictionary<string, string> sections,
        string summary,
        int tokensBefore,
        int tokensAfter,
        int chunkCount,
        int end,
        int start,
        string? noOpReason)
    {
        var freed = Math.Max(0, tokensBefore - tokensAfter);
        var summaryTokens = TokenEstimator.EstimateTokens(summary);
        var prefill = request.PrefillTps <= 0 ? DefaultPrefillTps : request.PrefillTps;
        var rePrefill = Math.Round(tokensAfter / prefill, 2);
        var projectId = string.IsNullOrWhiteSpace(request.ProjectId) ? request.ChatId : request.ProjectId;
        var readOnlySections = new Dictionary<string, string>(sections, StringComparer.Ordinal);

        var preview = BuildPreviewText(request, summary, sections, covered, tokensBefore, tokensAfter,
            freed, rePrefill, prefill, chunkCount);

        return new CompactPlan
        {
            ChatId = request.ChatId,
            ProjectId = projectId,
            ModelName = request.ModelName,
            Auto = request.Auto,
            Busy = request.Busy,
            CoveredFromSeq = covered.Count > 0 ? covered[0].Seq : 0,
            CoveredToSeq = covered.Count > 0 ? covered[^1].Seq : 0,
            CoveredMessages = covered.Count,
            KeptMessages = Math.Max(0, ordered.Count - covered.Count),
            TokensBefore = tokensBefore,
            TokensAfter = tokensAfter,
            Freed = freed,
            SummaryTokens = summaryTokens,
            ChunkCount = chunkCount,
            Summary = summary,
            Sections = readOnlySections,
            RePrefillEstimateSeconds = rePrefill,
            Preview = preview,
            IsNoOp = noOpReason != null,
            NoOpReason = noOpReason
        };
    }

    private static string BuildPreviewText(
        CompactRequest request,
        string summary,
        IReadOnlyDictionary<string, string> sections,
        IReadOnlyList<ContextMessage> covered,
        int before,
        int after,
        int freed,
        double rePrefill,
        double prefill,
        int chunks)
    {
        var pct = before > 0 ? Math.Round((1.0 - after / (double)before) * 100.0, 1) : 0;
        var from = covered.Count > 0 ? covered[0].Seq : 0;
        var to = covered.Count > 0 ? covered[^1].Seq : 0;

        var sb = new StringBuilder();
        sb.AppendLine("Lolik context compaction preview");
        sb.Append("chat: ").AppendLine(request.ChatId);
        if (!string.IsNullOrWhiteSpace(request.ModelName))
            sb.Append("model: ").AppendLine(request.ModelName);
        sb.Append("cover: ").Append(covered.Count).Append(" messages (seq ").Append(from)
          .Append("..").Append(to).Append("); keep last ").Append(request.KeepRecent).AppendLine();
        sb.Append("tokens: ").Append(before.ToString("N0", CultureInfo.InvariantCulture))
          .Append(" -> ").Append(after.ToString("N0", CultureInfo.InvariantCulture))
          .Append(" (~").Append(freed.ToString("N0", CultureInfo.InvariantCulture))
          .Append(" freed, ").Append(pct.ToString("0.0", CultureInfo.InvariantCulture)).AppendLine("% smaller)");
        sb.Append("re-prefill: ~").Append(rePrefill.ToString("0.0", CultureInfo.InvariantCulture))
          .Append("s at ").Append(prefill.ToString("0", CultureInfo.InvariantCulture))
          .AppendLine(" t/s (the prefix changes, so the hybrid GDN model re-prefills the whole context)");
        sb.Append("chunks: ").AppendLine(chunks.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("sections:");
        foreach (var name in ContextSections.All)
        {
            if (!sections.TryGetValue(name, out var content) || string.IsNullOrWhiteSpace(content)) continue;
            var oneLine = content.Replace('\n', ' ').Trim();
            if (oneLine.Length > 90) oneLine = oneLine[..90] + "\u2026";
            sb.Append("  - ").Append(name).Append(": ").AppendLine(oneLine);
        }
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine();
            sb.AppendLine("summary:");
            sb.AppendLine(summary);
        }
        return sb.ToString().TrimEnd();
    }

    private static int EstimateWorking(IEnumerable<ContextMessage> messages, ToolOutputCompressor compressor)
    {
        var total = 0;
        foreach (var m in messages)
            total += TokenEstimator.EstimateWithOverhead(WorkingContent(m, compressor));
        return total;
    }

    private static string WorkingContent(ContextMessage message, ToolOutputCompressor compressor)
    {
        if (!ToolMessageHelpers.IsToolLike(message)) return message.Content;
        if (message.Content.Length <= ToolOutputCompressor.DefaultThresholdChars) return message.Content;
        var compressed = compressor.Compress(message.Content);
        return compressed.Applied ? compressed.CompressedText : message.Content;
    }

    private static async Task<ContextStateSnapshot?> ReadStateAsync(
        SqliteConnection con,
        SqliteTransaction tx,
        string chatId,
        CancellationToken ct)
    {
        await using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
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

    private static async Task ArchiveStateAsync(
        SqliteConnection con,
        SqliteTransaction tx,
        ContextStateSnapshot state,
        DateTime createdAt,
        CancellationToken ct)
    {
        await using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO context_state_history(
                chat_id,revision,summary,covered_from_seq,covered_to_seq,summary_tokens,last_compact_at,last_used_tokens,created_at)
            VALUES($c,$r,$s,$from,$to,$st,$at,$used,$created)
            """;
        cmd.Parameters.AddWithValue("$c", state.ChatId);
        cmd.Parameters.AddWithValue("$r", state.Revision);
        cmd.Parameters.AddWithValue("$s", state.Summary ?? "");
        cmd.Parameters.AddWithValue("$from", state.CoveredFromSeq);
        cmd.Parameters.AddWithValue("$to", state.CoveredToSeq);
        cmd.Parameters.AddWithValue("$st", state.SummaryTokens);
        cmd.Parameters.AddWithValue("$at", (object?)(state.LastCompactAt?.ToString("O")) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$used", state.LastUsedTokens);
        cmd.Parameters.AddWithValue("$created", createdAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task WriteStateAsync(
        SqliteConnection con,
        SqliteTransaction tx,
        string chatId,
        string summary,
        long from,
        long to,
        int summaryTokens,
        DateTime? lastCompactAt,
        int lastUsedTokens,
        int revision,
        CancellationToken ct)
    {
        await using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO context_state(chat_id,summary,covered_from_seq,covered_to_seq,summary_tokens,last_compact_at,last_used_tokens,revision)
            VALUES($c,$s,$from,$to,$st,$at,$used,$rev)
            ON CONFLICT(chat_id) DO UPDATE SET
                summary=excluded.summary,
                covered_from_seq=excluded.covered_from_seq,
                covered_to_seq=excluded.covered_to_seq,
                summary_tokens=excluded.summary_tokens,
                last_compact_at=excluded.last_compact_at,
                last_used_tokens=excluded.last_used_tokens,
                revision=excluded.revision
            """;
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$s", summary ?? "");
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$st", summaryTokens);
        cmd.Parameters.AddWithValue("$at", (object?)(lastCompactAt?.ToString("O")) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$used", lastUsedTokens);
        cmd.Parameters.AddWithValue("$rev", revision);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertMemorySectionsAsync(
        SqliteConnection con,
        SqliteTransaction tx,
        CompactPlan plan,
        DateTime now,
        CancellationToken ct)
    {
        if (plan.Sections.Count == 0) return;

        var projectId = string.IsNullOrWhiteSpace(plan.ProjectId) ? plan.ChatId : plan.ProjectId;
        await using (var project = con.CreateCommand())
        {
            project.Transaction = tx;
            project.CommandText = """
                INSERT INTO projects(id,name,root_path,created_at,updated_at)
                VALUES($id,$name,'',$now,$now)
                ON CONFLICT(id) DO UPDATE SET updated_at=excluded.updated_at
                """;
            project.Parameters.AddWithValue("$id", projectId);
            project.Parameters.AddWithValue("$name", plan.ChatId);
            project.Parameters.AddWithValue("$now", now.ToString("O"));
            await project.ExecuteNonQueryAsync(ct);
        }

        var refs = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            "chat:" + plan.ChatId,
            $"seq:{plan.CoveredFromSeq}-{plan.CoveredToSeq}"
        });

        foreach (var name in ContextSections.All)
        {
            if (!plan.Sections.TryGetValue(name, out var content) || string.IsNullOrWhiteSpace(content)) continue;
            var capped = ProjectMemoryStore.CapSection(content);

            int revision;
            await using (var read = con.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT revision FROM project_memory WHERE project_id=$p AND section=$s";
                read.Parameters.AddWithValue("$p", projectId);
                read.Parameters.AddWithValue("$s", name);
                var existing = await read.ExecuteScalarAsync(ct);
                revision = existing is null or DBNull ? 1 : Convert.ToInt32(existing) + 1;
            }

            await using var cmd = con.CreateCommand();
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
            cmd.Parameters.AddWithValue("$s", name);
            cmd.Parameters.AddWithValue("$c", capped);
            cmd.Parameters.AddWithValue("$r", revision);
            cmd.Parameters.AddWithValue("$u", now.ToString("O"));
            cmd.Parameters.AddWithValue("$refs", refs);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static DateTime ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return default;
        return DateTime.TryParse(value, null,
            DateTimeStyles.RoundtripKind, out var dt) ? dt : default;
    }
}
