# Lolik Context Engine — implementation notes

Status: core implemented (studio + backend helpers). This document is the hand-off contract
for the UI/backend wiring. It does not change [CONTEXT_ENGINE.md](CONTEXT_ENGINE.md).

Owned files (all new):

```
studio/LolikStudio/Models/ContextModels.cs
studio/LolikStudio/Services/Context/TokenEstimator.cs
studio/LolikStudio/Services/Context/ContextBudget.cs
studio/LolikStudio/Services/Context/ToolOutputCompressor.cs
studio/LolikStudio/Services/Context/ToolMessageHelpers.cs
studio/LolikStudio/Services/Context/ContextAssembler.cs
studio/LolikStudio/Services/Context/ContextStore.cs
studio/LolikStudio/Services/Context/ProjectMemoryStore.cs
studio/LolikStudio/Services/Context/ContextRetrieval.cs
studio/LolikStudio/Services/Context/CompactionService.cs
studio/LolikStudio/Services/Context/ContextSelfTests.cs      (#if DEBUG)
server/LolikBackend/Context/ContextStats.cs
server/LolikBackend/Context/ContextCompactor.cs
server/LolikBackend/Context/ContextEndpoints.cs
tests/context/run_context_tests.ps1
docs/CONTEXT_ENGINE_IMPL.md
```

No existing file was modified. Chat history rows are never updated or deleted.

## Verification

```powershell
pwsh -File tests/context/run_context_tests.ps1
dotnet build studio\LolikStudio\LolikStudio.csproj -c Debug
dotnet build server\LolikBackend\LolikBackend.csproj -c Debug
```

The script compiles the real context sources into a temporary console host (no WPF build) and
runs `ContextSelfTests.RunAll()`. The harness covers: token-estimate sanity, duplicate collapse,
sensitive-line preservation, compression ratio + raw file, chunking never splitting a message,
section caps/digest fairness, revision monotonicity/idempotency, FTS isolation, FTS5 fallback,
digest determinism, prefix stability, and the budget/overflow decision table.

## Public API — studio

### `TokenEstimator` (`LolikStudio.Services.Context`)

```csharp
static string ApproxLabel;                 // "~"
static string ExactLabel;                  // "exact"
static string Label(bool exact);
static bool LooksLikeCode(string? text);
static int EstimateTokens(string? text);
static int EstimateMessages(IEnumerable<ContextMessage> messages);
static int EstimateMessages(IEnumerable<string> contents);
static int EstimateWithOverhead(string? text);
```

Heuristic: ASCII prose 3.6 chars/token (4,000-char English prose ≈ 1,111 tokens, within 15% of
1,000), code 2.8, Cyrillic 2.7, CJK 0.9 tokens/char, other non-ASCII 3.0. Estimates always carry
`~`; only server `usage`/`timings` values may be labelled `exact`.

### `ContextBudget` (`LolikStudio.Services.Context`)

```csharp
static int ReserveFor(int effectiveContext);                     // max(1024, 8%)
static double RePrefillCostSeconds(int tokens, double prefillTps = 1200);
static ContextBudgetResult Evaluate(ContextBudgetInput input);
```

`ContextBudgetInput`: effective context, used tokens, session tokens, streaming flag, previous
failure, last compact time, user turns since compact, covered_to_seq guard, estimated freed
tokens, estimated tokens after, reused tokens, `PrefillTps` (injectable, default 1200), the user
`AutoCompactEnabled` toggle, and thresholds (0.70 / 0.80 / 0.90).

`ContextBudgetResult` exposes: used/remaining/percent, `ShouldSuggest`, `ShouldPrepare`,
`ShouldApply`, `AutoApplyAllowed`, `ManualAllowed`, `Decision` (`none`/`suggest`/`prepare`/
`auto-apply`), `Reason`, `OverflowGuard`, `OverflowWarning`, `EstimatedRePrefillSeconds`,
`ReusedShare`, `PrefillTps`, and the existing `SkipReason`.

Decision table:

| Condition | `Reason` | `Decision` | Auto? |
|---|---|---|---|
| below 0.90, last reuse ≥ 60% | `prefix_reuse_winning` | `suggest` | no |
| below 0.90, cache not winning | `below_threshold` | `suggest`/`prepare` | no |
| within 10 min or < 6 turns since compact | `cooldown` | `none` | no |
| ≥ 0.90 but freed < 25% or re-prefill > 90 s | `cost_too_high` | `suggest` | no |
| ≥ 0.90, savings/cost OK | `ok` | `auto-apply` | yes |
| overflow (`remaining <= reserve + 1024` or `used >= 95%`) | `overflow_guard` | `auto-apply` | yes* |

\* Hard-overflow override ignores cache/cost/cooldown, but never bypasses streaming,
session < 8k, or the `covered_to_seq` guard. If auto-compact is disabled the result instead
reports `OverflowWarning = true`, `OverflowGuard = false`, and `ManualAllowed = true`; the UI must
show a non-modal warning with a one-click Compact action and must never truncate silently.

Manual Compact is never blocked by cache/cost/cooldown guards — only by streaming/idle.

### `ToolOutputCompressor`

```csharp
ToolOutputCompressor(string? rawDirectory = null);
bool ShouldCompress(string? text);
CompressionResult Compress(string? text);
static string StripAnsi(string text);
static List<string> NormalizeLines(string text);
static List<LineCount> CollapseConsecutive(IReadOnlyList<string> lines);
static bool IsSensitive(string line);
```

Order: strip ANSI/CR progress → collapse consecutive duplicates with `(xN)` → keep every
error/warn/fail/exception/timeout/panic/traceback and `at file:line` line → keep first 30 and
last 60 lines → insert `... (N lines omitted) ...`. Raw text is written to
`%LOCALAPPDATA%\LolikLLM\context\raw\<sha8>.txt`; the compressed block carries that path.

### `ToolMessageHelpers`

`IsToolLike` (role `tool`, or > 4k chars with ≥ 30% marker lines), `MarkerRatio`, and
`CompressForWorkingContext` (returns `null` when the message must pass through). Compression is
applied to the working list only; stored messages are untouched.

### `ContextAssembler`

```csharp
static AssembledContext Build(ContextAssemblyRequest request, ToolOutputCompressor? compressor = null);
static IReadOnlyList<ContextMessage> SelectHistory(IReadOnlyList<ContextMessage>, long? coveredToSeq, int keepRecent);
static string BuildBlock(string title, string content);
```

Order: system prompt → memory digest → retrieved snippets → summary → history after
`covered_to_seq` ∪ last N (default 12) → pending tasks. Identical inputs yield byte-identical
system messages and ordering (no timestamps, ordinal sort). Output includes per-segment tokens
and the `System`/`History`/`Files`/`Tools` breakdown. `AssembledContext.MemoryRevision` and
`PrefixInvalidated` (when `PreviousMemoryRevision` differs) let the UI explain prefix churn.
The digest is always a system block immediately after the system prompt, never a middle message.

### `CompactionService`

```csharp
CompactionService(ILocalCompleter completer, IContextConnectionFactory connections);
Task<CompactPlan> PreviewAsync(CompactRequest request, CancellationToken ct);
Task<CompactApplyResult> ApplyAsync(CompactPlan plan, CancellationToken ct);
Task<CompactUndoResult> UndoAsync(string chatId, CancellationToken ct);
static int SelectCoverableEnd(IReadOnlyList<ContextMessage> ordered, int keepRecent);
static IReadOnlyList<MessageChunk> BuildChunks(IReadOnlyList<ContextMessage>, int chunkTokens, Func<ContextMessage,string>? selector = null);
```

- Refuses when `Busy` (streaming) is true.
- Covers everything except the last `KeepRecent` (default 6) messages; never splits a
  tool-call/result pair and never covers an unresolved tool call.
- Chunks at ≤ 12k estimated tokens; a single oversized message forms its own chunk (tool logs
  are compressed first). No message is ever split.
- Map-reduce updates a running section-structured summary per chunk; each section is capped at
  1,200 chars; unchanged sections keep their previous text.
- `CompactPlan` exposes tokens before/after/freed, summary tokens, sections, chunk count,
  `RePrefillEstimateSeconds` (tokensAfter / prefill t/s, default 1000) and a human preview.
- `ApplyAsync` writes `context_ops` + `context_state` (+ history row) and project-memory
  sections, in one transaction. It is idempotent for the same `covered_to_seq`.
- `UndoAsync` restores only the previous `context_state` content; messages are untouched.

`ILocalCompleter`:

```csharp
Task<string> CompleteAsync(string system, string user, int maxTokens, CancellationToken ct);
```

The UI should implement this over the existing generation queue / local `/v1` call with
`stream = false`; temperature is the completer's concern (the engine asks for 0.15 in the prompt
contract only by convention, not by API).

### `ProjectMemoryStore`

```csharp
ProjectMemoryStore(IContextConnectionFactory connections);
static void EnsureSchema(SqliteConnection connection);            // additive, PRAGMA user_version
Task EnsureProjectAsync(projectId, name, rootPath, ct);
Task<IReadOnlyList<ProjectMemorySection>> GetSectionsAsync(projectId, ct);   // 15 canonical headings
Task<ProjectMemorySection> PutSectionAsync(projectId, section, content, sourceRefs, ct);
Task<IReadOnlyList<ProjectMemorySection>> PutSectionsAsync(projectId, sections, sourceRefs, ct);
Task<ProjectMemoryDigest> BuildDigestAsync(projectId, int maxTokens = 800, ct);
Task<long> GetMemoryRevisionAsync(projectId, ct);
Task RecordToolOutputAsync(ToolOutputRecord, ct);
Task<ContextStateSnapshot?> GetContextStateAsync(chatId, ct);
Task<IReadOnlyList<ContextOpRecord>> GetOpsAsync(chatId, int limit = 20, ct);
static string CapSection(string? content);
```

`BuildDigestAsync` is deterministic for a fixed `(projectId, section revisions, maxTokens)`:
canonical order, no timestamps, fair truncation that never drops a section (appends `…`).
`Revision` is the sum of per-section revisions and changes only when a section is written.

### `ContextRetrieval`

```csharp
ContextRetrieval(IContextConnectionFactory connections, bool forceLike = false);
bool FtsAvailable { get; }
Task<bool> IndexMessagesAsync(chatId, IReadOnlyList<ContextMessage>, ct);
Task<List<RetrievedSnippet>> SearchAsync(chatId, query, int topK = 5, ct);
void IndexFile(string name, string text);      // ~400-token windows, in-memory
IReadOnlyList<RetrievedSnippet> SearchFiles(string query, int topK = 3);
void ClearFileIndex();
```

FTS5 + BM25 per chat (`chat_id` in the SQL predicate), snippets are ±200 chars. If FTS5 is not
available (`forceLike` or a `SqliteException`), search degrades to `LIKE` over
`context_messages_index`. File search uses the same BM25 math in memory with per-file dedup.
No embeddings, no network.

### `ContextSelfTests` (DEBUG only)

`SelfTestReport ContextSelfTests.RunAll(string? workDirectory = null)`; report has `Passed`,
`PassedCount`, `FailedCount`, `ToText()`. The script invokes it.

## Exact compaction prompt

System prompt (also duplicated verbatim in the backend as `ContextCompactionPrompts.System`):

```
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
```

Per-chunk user prompt:

```
Update the running project memory with this conversation chunk.
Keep existing facts unless the chunk corrects them. Rewrite only sections that change.
Return the complete updated section block (all headers in the canonical order).

## Running summary
{running summary or "(empty)"}

## New chunk {n}/{total}
{chunk text}
```

Summary chunk size ≤ 12k estimated tokens; `max_tokens` 1200; section cap 1200 chars.

## Database schema (additive)

`ProjectMemoryStore.EnsureSchema` creates these tables (all `IF NOT EXISTS`) and bumps
`PRAGMA user_version` to 1:

```sql
CREATE TABLE projects(
  id TEXT PRIMARY KEY, name TEXT NOT NULL DEFAULT '', root_path TEXT NOT NULL DEFAULT '',
  created_at TEXT NOT NULL, updated_at TEXT NOT NULL);

CREATE TABLE project_memory(
  project_id TEXT NOT NULL, section TEXT NOT NULL, content TEXT NOT NULL DEFAULT '',
  revision INTEGER NOT NULL DEFAULT 1, updated_at TEXT NOT NULL,
  source_refs_json TEXT NOT NULL DEFAULT '[]', PRIMARY KEY(project_id, section));

CREATE TABLE context_ops(
  id TEXT PRIMARY KEY, chat_id TEXT NOT NULL, kind TEXT NOT NULL DEFAULT 'manual',
  created_at TEXT NOT NULL, tokens_before INTEGER NOT NULL DEFAULT 0,
  tokens_after INTEGER NOT NULL DEFAULT 0, freed INTEGER NOT NULL DEFAULT 0,
  summary TEXT NOT NULL DEFAULT '', model TEXT NULL, undoable INTEGER NOT NULL DEFAULT 1);
CREATE INDEX ix_context_ops_chat ON context_ops(chat_id, created_at);

CREATE TABLE context_state(
  chat_id TEXT PRIMARY KEY, summary TEXT NOT NULL DEFAULT '',
  covered_from_seq INTEGER NOT NULL DEFAULT 0, covered_to_seq INTEGER NOT NULL DEFAULT 0,
  summary_tokens INTEGER NOT NULL DEFAULT 0, last_compact_at TEXT NULL,
  last_used_tokens INTEGER NOT NULL DEFAULT 0, revision INTEGER NOT NULL DEFAULT 1);

-- internal undo stack (never deletes messages)
CREATE TABLE context_state_history(
  chat_id TEXT NOT NULL, revision INTEGER NOT NULL, summary TEXT NOT NULL DEFAULT '',
  covered_from_seq INTEGER NOT NULL DEFAULT 0, covered_to_seq INTEGER NOT NULL DEFAULT 0,
  summary_tokens INTEGER NOT NULL DEFAULT 0, last_compact_at TEXT NULL,
  last_used_tokens INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL,
  PRIMARY KEY(chat_id, revision));

CREATE TABLE tool_outputs(
  id TEXT PRIMARY KEY, chat_id TEXT NOT NULL, message_id TEXT NULL, raw_path TEXT NOT NULL,
  original_chars INTEGER NOT NULL DEFAULT 0, compressed_chars INTEGER NOT NULL DEFAULT 0,
  sha256 TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL);
CREATE INDEX ix_tool_outputs_chat ON tool_outputs(chat_id);

-- LIKE fallback shadow, always maintained
CREATE TABLE context_messages_index(
  chat_id TEXT NOT NULL, message_id TEXT NOT NULL, seq INTEGER NOT NULL DEFAULT 0,
  role TEXT NOT NULL DEFAULT '', content TEXT NOT NULL DEFAULT '',
  PRIMARY KEY(chat_id, message_id));
CREATE INDEX ix_context_messages_chat ON context_messages_index(chat_id, seq);
```

FTS5 is created opportunistically by `ContextRetrieval`:

```sql
CREATE VIRTUAL TABLE IF NOT EXISTS context_fts USING fts5(
  content, chat_id UNINDEXED, message_id UNINDEXED, seq UNINDEXED, role UNINDEXED,
  tokenize='unicode61');
```

## Backend helpers

- `ContextStats` record: `prompt_tokens`, `prefill_tps`, `decode_tps`, `cache_n`,
  `cached_tokens`, `context_size`, `active_mode`, `updated_at`.
- `ContextStatsTracker`: thread-safe ring buffer of the last 50 snapshots; `Record`, `Latest`,
  `Snapshot` (oldest → newest), `Count`, `Clear`.
- `ILlamaChatClient` + `LlamaChatClient(baseUrl, modelId, bearer?, httpClient?)`: POSTs to
  `{base}/v1/chat/completions` with `temperature = 0.15`, `stream = false`.
- `ContextCompactor.SummarizeAsync(chunks, initialSummary, maxSummaryTokens, ct)`.
- `MapContextEndpoints(this WebApplication app, ContextStatsTracker tracker, ContextCompactor? compactor = null)`
  maps `GET /api/context/stats` and, when a compactor is supplied,
  `POST /api/context/compact/preview` (`{chunks, summary, maxTokens}`).

One-line registration (Lead owns `Program.cs`):

```csharp
builder.Services.AddSingleton<LolikBackend.Context.ContextStatsTracker>();
// ...
app.MapContextEndpoints(app.Services.GetRequiredService<LolikBackend.Context.ContextStatsTracker>());
```

Record stats in `ProxyHandler` after a completed `/v1` response from the existing timing data:
`tracker.Record(new ContextStats(promptTokens, prefillTps, decodeTps, cacheN, cachedTokens, ctxSize, mode, DateTime.UtcNow))`.

## Wiring — ChatsViewModel

1. Build the history list for the engine:
   `Messages.Select(m => new ContextMessage { Id = m.Id, Seq = m.Seq, Role = m.Role, Content = m.Content })`.
   Do not mutate `Messages`; the engine works on a copy.
2. Resolve `projectId`: the chat workspace path when present, otherwise `chat.Id`.
   Call `EnsureProjectAsync(projectId, title, workspace)` once.
3. Load `ContextStateSnapshot? state = await memory.GetContextStateAsync(chat.Id)`; load
   `ProjectMemoryDigest digest = await memory.BuildDigestAsync(projectId, 800)`.
4. Assemble:
   ```csharp
   var assembled = ContextAssembler.Build(new ContextAssemblyRequest {
       SystemPrompt = SystemPrompt,
       MemoryDigest = digest.Text,
       MemoryRevision = digest.Revision,
       PreviousMemoryRevision = _lastMemoryRevision,
       Summary = state?.Summary,
       CoveredToSeq = state?.CoveredToSeq,
       History = history,
       KeepRecent = 12,
       PendingTasks = tasksFromMemory,
       RetrievalEnabled = contextEnabled && usedShare < 0.40
   });
   ```
   Use `assembled.Messages` in `BuildChatRequest` **only when the Context Engine is enabled**;
   otherwise keep the current raw path. Afterwards set
   `_lastMemoryRevision = assembled.MemoryRevision`.
5. After each response, evaluate:
   ```csharp
   var budget = ContextBudget.Evaluate(new ContextBudgetInput {
       EffectiveContext = effectiveContext,
       UsedTokens = promptTokens + completionTokens,
       SessionTokens = assembled.TotalTokens,
       IsStreaming = IsStreaming,
       LastCompactAt = state?.LastCompactAt,
       UserTurnsSinceCompact = turnsSinceCompact,
       CurrentCoveredToSeq = state?.CoveredToSeq ?? 0,
       CandidateCoveredToSeq = candidateTo,
       EstimatedTokensFreed = plan?.Freed ?? 0,
       EstimatedTokensAfter = plan?.TokensAfter ?? 0,
       ReusedTokens = reusedTokens,
       PrefillTps = measuredPrefillTps > 0 ? measuredPrefillTps : 1200,
       AutoCompactEnabled = autoCompactEnabled
   });
   ```
6. UI behaviour:
   - `ShouldSuggest` → show the existing `Ctx N%` strip / Context panel affordance.
   - `AutoApplyAllowed` → run `ApplyAsync` between requests only.
   - `OverflowWarning` → non-modal banner with a one-click **Compact** button; never truncate.
   - `ManualAllowed` → enable the manual Compact button; a streaming state alone disables it.
   - Show `budget.Reason` / `EstimatedRePrefillSeconds` as the one-line explanation.
7. Preview / Apply / Undo:
   ```csharp
   var plan = await compaction.PreviewAsync(new CompactRequest {
       ChatId = chat.Id, ProjectId = projectId, ModelName = model.Id,
       EffectiveContext = effectiveContext, Messages = history,
       KeepRecent = 6, ChunkTokens = 12000, MaxSummaryTokens = 1200,
       PrefillTps = measuredPrefillTps, Busy = IsStreaming
   });
   // show plan.Preview, then:
   var applied = await compaction.ApplyAsync(plan);
   var undone  = await compaction.UndoAsync(chat.Id);
   ```
8. Retrieval: after loading a chat, `retrieval.IndexMessagesAsync(chat.Id, history)`; enable
   retrieval only below 40% context use to protect prefix reuse. Index attached text files with
   `retrieval.IndexFile(name, text)` and insert chosen snippets as a system block. The model may
   explicitly request more detail; the UI inserts that result (normal flow, not automatic).

## Wiring — Settings

- Add **Auto-compact** toggle → `ContextBudgetInput.AutoCompactEnabled`.
- Add threshold (default 0.90) → `ApplyThreshold`; keep 0.70/0.80 for suggestion/prepare.
- Add `prefillTps`: use the active profile's measured prefill rate, else `ContextBudget.DefaultPrefillTps`
  (1200). It is injectable so benchmarks can override it.
- Persist `_lastMemoryRevision` per chat (or in memory for the session) to compute
  `PrefixInvalidated` without rebuilding the digest.
- Do not write project memory on every message: only `CompactionService.ApplyAsync` (compaction
  chunks) and explicit memory edits (`PutSectionAsync`).

## Notes / deliberate choices

- The contract says "11 required sections" in one sentence but lists 15 headings. The engine
  uses all 15; the list is the authoritative enumeration.
- `context_state_history` and `context_messages_index` are additive internal tables (the first
  powers Undo without touching messages; the second powers the FTS5 fallback).
- `UndoAsync` restores the previous state content but writes a new monotonic revision, so the
  revision counter never goes backwards while the UI still sees the restored coverage.
- No new packages, no model calls in the policy, no network calls except the backend's optional
  local `ILlamaChatClient`.
