# Lolik Context Engine — architecture contract

Status: implementation contract for the 1.0.1 release. Anything not listed here is out of
scope for this release (research notes live in `docs/research/LONG_CONTEXT.md`).

## Principles

1. **Never destroy history.** `messages` is append-only for the user. Compact creates a
   *derived* working context; the original rows stay on disk and the chat can always be
   reopened in full.
2. **The client's API requests are never rewritten silently.** OpenAI-compatible `/v1` traffic
   is forwarded verbatim unless the caller explicitly opts into the Lolik session mode.
3. **No hidden truncation.** If a working context exceeds the model window, the UI shows the
   overflow and the request fails with `context_length_exceeded`; the engine is launched with
   `--no-context-shift`.
4. **No new model.** Summarization uses the currently loaded model through the same queue.
   Compact is refused while a generation is streaming; it runs between requests.
5. **Everything is measured, not guessed.** Token counts come from server `usage`/`timings`
   when available; estimates are labelled as estimates.

## Storage (studio.db, SQLite WAL)

New tables (all additive; `PRAGMA user_version` bump):

| Table | Purpose |
|---|---|
| `context_ops` | history of compactions: id, chat_id, kind (manual/auto), created_at, tokens_before, tokens_after, freed, summary, model, undoable |
| `context_state` | per chat: summary, covered_from_seq, covered_to_seq, summary_tokens, last_compact_at, last_used_tokens |
| `project_memory` | project_id, section, content, revision, updated_at, source_refs_json — one row per section |
| `projects` | id, name, root_path, created_at, updated_at |
| `tool_outputs` | id, chat_id, message_id, raw_path, original_chars, compressed_chars, sha256, created_at |
| `context_fts` | FTS5 index over message content + project files (external content), for retrieval |

`project_id` defaults to the chat's workspace path; chats without a workspace get their own
project row so data never mixes between chats.

## Compaction

### Manual (`/compact`, button)
1. Select the coverable range: all messages except the last `keep_recent = 6` messages (and
   never split a tool-call/result pair).
2. Map-reduce summarization with the loaded model, chunk size <= 12k tokens, temperature 0.15,
   `max_tokens` 1200. Chunks are summarized into the 11 required sections; the running summary
   is updated per chunk (no giant single blob).
3. Show **preview**: summary text, sections, estimated tokens before/after, freed tokens, and
   the warning that the hybrid GDN model will re-prefill (cost estimate from the measured
   prefill rate).
4. Apply / Cancel. Apply writes `context_ops` + `context_state` and saves the summary as a
   *system memory* message for the next request only (not into `messages`).
5. Undo restores the previous `context_state` row (full history was never touched).

### Auto
- Thresholds are fractions of the active mode's **effective** context:
  - 0.70 — compute a cheap need estimate; surface a non-blocking suggestion in the panel.
  - 0.80 — prepare a summary in the background *only if* auto-compact is enabled.
  - 0.90 — apply between requests, keeping `reserve = max(1024, 8% of ctx)` for the answer.
- Skipped when: the session is shorter than 8k tokens, a generation is streaming, the last
  compact is younger than 10 minutes or 6 user turns, or the previous compact failed.
- Never compact twice for the same prefix (double-compaction guard by `covered_to_seq`).

### Required summary sections
Project Overview · Architecture · User Requirements · Technical Decisions · Current Tasks ·
Completed Tasks · Known Bugs · Important Files · Test Results · Performance Results ·
Pending Questions · Recent Important Messages · Current Project State · Changed Files ·
Identifiers (classes/functions/variables).

Each section is capped (e.g. 1200 chars) and updated only from the new chunk; unchanged
sections keep their previous text (diff-friendly, no unbounded growth).

## Project Memory
- One row per section, updated incrementally from the compaction chunks.
- `source_refs_json` keeps message ids / file paths / tool result ids backing each section.
- A memory digest (target <= 800 tokens) is injected at the top of the working context when
  the Context Engine is enabled for the chat.
- The model may request more detail through an explicit retrieval step (the UI inserts the
  result as a tool message); no autonomous repository scanning.

## Intelligent context selection
Working context order (when enabled):
1. System prompt (stable, byte-identical across turns for prefix reuse).
2. Project memory digest.
3. Retrieved snippets (only when needed): FTS5/BM25 over messages + indexed files, top-k
   with per-file dedup; whole files are never injected automatically.
4. Summary (if compacted) + messages after `covered_to_seq`.
5. Last N messages verbatim (default 12).
6. Pending tasks block (from Current Tasks) if any.

Retrieval is off for short sessions (< 40% of ctx) to protect prefix reuse.

## Tool output compression
For any tool/log text > 4k chars:
- drop ANSI escapes and `\r` progress lines,
- collapse consecutive duplicate lines with a `(xN)` counter,
- keep every line matching `error|warn|fail|exception|timeout|panic|traceback|at .*:\d+`,
- keep the first 30 and last 60 lines of each block,
- store the raw text at `%LOCALAPPDATA%\LolikLLM\context\raw\<id>.txt` and insert a compact
  block with the raw reference. Original message content is not modified.

## Prefix reuse rules (engine facts)
- The server disables `--cache-reuse` for this hybrid model; growing-prefix reuse comes from
  the slot cache.
- The GDN recurrent state cannot be rewound, so any change before the cached prefix forces a
  full re-prefill. Compact therefore always changes the prefix and is a *deliberate* cost.
- Keep the system prompt and the memory digest stable between requests; append-only growth is
  what makes reuse work.
- One chat maps to one slot via the proxy; do not interleave two chats on one slot.

## Token accounting
`used = last server prompt_tokens + completion_tokens` when fresh, else estimate
`ceil(chars / 3.2)` labelled `~`. Breakdown (system/history/files/tools) is computed from the
actual segments of the built working context. `reused` is `max(timings.cache_n,
usage.prompt_tokens_details.cached_tokens)`.

## UI (Context panel)
Compact strip already in the chat perf line: `Ctx 41%` opens the panel. Panel shows used /
max / remaining, the breakdown, reused vs new tokens, last compact + freed tokens, and
actions: Compact, Preview, Undo, Auto-compact toggle + threshold, Memory (view/edit sections),
and "Open full history" (read-only). All strings localized RU/EN; no technical noise in the
conversation itself.

## API (opt-in)
- `GET /api/context/stats` — per active session/chat estimate, breakdown, reused tokens.
- `POST /api/context/compact` — explicit `{messages, keepRecent, targetTokens}` -> preview /
  apply, never mutates the caller's history.
- `GET/PUT /api/context/memory/{projectId}` — sections + revisions.
- Session mode is enabled per API key with `X-Lolik-Session: <id>`; without it, `/v1` requests
  are forwarded unchanged.

## Out of scope for 1.0.1
Paged KV, KIVI/TurboQuant, dynamic KV growth, 256k on 8 GB. See the research verdicts.
