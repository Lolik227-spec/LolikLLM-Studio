# Chat screen — implementation notes

Scope: the main conversation screen (shell sidebar + chat list + conversation + composer).
All styling comes from `Themes/Design.xaml`; no new colours were introduced.

## What changed

### Shell (`MainWindow.xaml` / `MainWindow.xaml.cs`)

- Sidebar is now exactly **264 px** (was 238 px).
- Brand block: 30×30 accent tile, `Brush.Text.OnAccent` glyph instead of the hardcoded `#05130B`.
- Navigation uses the existing `NavItem` style, so the selected row gets the 2 px accent rail.
- All caption sizes are now **≥ 11 px**; MDL2 glyphs unchanged.
- Footer keeps the health dot (green when `/health` succeeds) plus storage kind and app version.
- Top bar (72 px) shows the screen title/subtitle plus, on the Chats page only:
  - `Turbo | Smart` segmented control (`SegmentedGroup` + `SegButton`),
  - context selector listing the real backend modes (`Fast 8K`, `Balanced 32K`, `Long 64K`, `XXL 128K` when present), with measured decode t/s and context in each caption,
  - inline, cancellable switch status (`ModeSwitchText`, `CancelModeSwitchCommand`).
- A dismissible error banner below the header shows the real backend message when activation fails
  (`ModeErrorText`, `DismissModeErrorCommand`). The previous mode stays selected because the list is
  reloaded from `GET /api/modes` after a failure.
- `StateChanged` / `IsVisibleChanged` call `SetWindowVisible`, which stops the chat runtime poll when
  the window is minimized or hidden.

### Chat list (`Views/ChatsView.xaml`)

- Fixed **280 px** column, search field, primary New chat button, summary + token total.
- Rows show initial, title, last-message preview, relative time and token count.
- Items are grouped by `Today / Yesterday / Earlier` through the existing `ChatView`
  (`PropertyGroupDescription` on `GroupLabel`).
- Empty state preserved.

### Conversation

- Header line with the chat subtitle and the existing actions (settings, rename, export, import,
  delete); settings panel unchanged.
- Messages are a **virtualized** `ListBox`:
  - `VirtualizingStackPanel.IsVirtualizing=True`
  - `VirtualizationMode=Recycling`
  - `ScrollViewer.CanContentScroll=True`
  - `VirtualizingPanel.ScrollUnit=Pixel`
  - recycled, non-focusable row container.
- Message surface uses the spec shapes: user message is a subtle raised accent surface on the right,
  assistant message is flat/left. No tails or avatars.
- Reasoning is a collapsed `ReasoningToggle` showing `Reasoning · 2.4 s · N steps`
  (`ReasoningMetaText`), body in a quote panel when expanded.
- Markdown is rendered through `MarkdownView`; code blocks keep the existing `CodeBlock*` styles and
  copy button.
- Assistant footer: `decode t/s · prefill t/s · TTFT · model badge` from
  `DecodeText` / `PrefillText` / `TtftText` / `ModelBadge`. Metrics are no longer part of the body.
- Empty state: product line + four starter prompt chips (`StarterPrompts`). Choosing a chip creates
  a chat if needed, fills the composer and focuses it.

### Composer

- `ComposerBox`, multiline (`MinHeight=60`, `MaxHeight=220` ≈ 10 rows), scrolls internally.
- **Enter sends, Shift+Enter inserts a newline** (`Composer_OnKeyDown`).
- Model chip, context chip, token counter (`ModelChipText`, `ContextChipText`, `TokenCounterText`).
- Attach text/image, attachment chips, editing banner, stop button while streaming, send disabled
  while a mode switch is in flight (`CanSend`, `ComposerHint`).
- Drag & drop: the composer accepts file drops and routes them through `AttachFilesAsync`.
- Status line keeps real `StatusMessage`; request failures are also shown in a dismissible
  `ErrorText` banner with the actual message.

### Performance strip (40 px)

- Above the composer, `40 px` high, polling `GET /api/runtime` every **1.8 s** only while the view is
  visible and generation was recent (`StartRuntimePolling` / `PollRuntimeAsync`).
- Fields: LIVE dot, **DFlash verified state**, Decode, Prefill, TTFT, VRAM, Context used %, reused
  tokens.
- Values come from the runtime sample (`last` / top-level aliases) and fall back to `/api/metrics`
  when `/api/runtime` is missing. Missing values render as `—`; no synthetic numbers.

#### DFlash indicator (verified, not requested)

- The indicator is driven exclusively by the backend's `draftActive` in `GET /api/runtime` (and
  `GET /api/modes` supplies the active mode's `draftEnabled` only to explain an inactive draft).
- Three rendered states plus unknown:
  - `DFlash on` — accent, tooltip says the backend verified it.
  - `DFlash off` — muted.
  - `DFlash requested but inactive` — warn colour, tooltip shows the backend reason when present
    (`draftReason` / `draftWarning` / mode warning), otherwise a generic explanation.
  - `DFlash ?` — runtime payload unavailable; never shown as green.
- The state is refreshed on the same 1.8 s poll; polling stops when the view/window is hidden.

### Streaming and state (`ViewModels/ChatsViewModel.cs`)

- Streaming buffers flush every **120 ms** (was 80 ms); the message collection is never rebuilt.
- Append-only buffers, reasoning split out of `<​think>` content, final flush on completion.
- TTFT is taken from server prompt timing when available, otherwise from the first-token wall clock;
  reasoning duration is measured from stream start to first content token.
- Scroll is pinned only when the reader is already at the bottom (`ChatsView.xaml.cs`), tracked from
  the `ScrollViewer.ScrollChanged` event.
- Mode switching does not clear chats or messages. `SetModeSwitchState` disables sending and shows
  the switch reason in the composer hint.
- Chat list enrichment adds one-line previews + token totals asynchronously with a small gate.

### API layer (`Services/ControlApi.cs`, `Models/Dtos.cs`)

- Added `GET /api/modes`, `POST /api/modes/{id}/activate`, `GET /api/modes/job`,
  `POST /api/modes/cancel` (best effort), `GET /api/runtime`.
- `GetRuntimeStatsAsync` prefers `/api/runtime` and degrades to `/api/metrics` if the runtime endpoint
  is unavailable.
- All DTOs use `JsonPropertyName` and nullable members; unknown/absent fields never throw.
- Runtime DTO matches the current backend shape (`last`, `promptPerSecond`, `predictedPerSecond`,
  `reusedTokens`, `contextTokens`, `contextSize`, `freeVramMb`, `draftActive`, `stale`) and keeps
  legacy aliases.

### Localization

New keys were added to both `Assets/Strings-en.json` and `Assets/Strings-ru.json`:
`mode_smart`, `mode_loading`, `mode_loading_percent`, `mode_switch_failed`, `mode_switch_cancelled`,
`mode_switch_cancelling`, `mode_switching_composer`, `mode_unavailable`, `runtime_reused`,
`starter_1..4`, `chat_product_line`, `close`, `dflash_on`, `dflash_off`, `dflash_inactive`,
`dflash_unknown`, and the four DFlash tooltips. `composer_hint` now documents Enter/Shift+Enter.

## UI_SPEC sections applied

- §2 layout grid: 264 px navigation, 280 px chat list.
- §3 typography: no text below 11 px; display/title/body/caption roles reused.
- §4 colour tokens: existing brushes only; accent selection rail, muted surfaces.
- §5 spacing/radii: card padding, 40 px performance strip.
- §6 components: `SegmentedGroup`/`SegButton`, `NavItem`, `ChatItem`, `Chip`, `Badge`,
  `ReasoningToggle`, `Message.*`, `Button.Primary/Ghost/Icon`, `StatusDot`, `ComposerBox`.
- §7.1 chat screen: title bar, selector area, conversation, performance strip, composer.
- §7.3 message anatomy: user/assistant surfaces, reasoning row, code block language + copy,
  assistant footer stats.
- §8 states: empty, streaming, disabled, error banner; real reasons only.

## Bindings added

Shell / `MainViewModel`:
`IsTurboSelected`, `IsSmartSelected`, `HasModeData`, `IsContextSelectorEnabled`,
`ContextOptions`, `SelectedContextOption`, `IsModeSwitching`, `ModeSwitchText`, `HasModeError`,
`ModeErrorText`, `ActiveModeSummary`, `HeaderTitle`, `HeaderSubtitle`, `IsChatsPage`,
`CancelModeSwitchCommand`, `DismissModeErrorCommand`.

Chats / `ChatsViewModel`:
`ChatView`, `ChatSummaryText`, `ChatTokenSummaryText`, `Preview`, `TokenText`, `GroupLabel`,
`ShowIntro`, `StarterPrompts`, `UseStarterCommand`, `StarterPromptRequested`, `IsComposerEnabled`,
`ErrorText`/`HasError`, `DismissErrorCommand`, `IsRuntimeLive`, `RuntimeDecodeText`,
`RuntimePrefillText`, `RuntimeTtftText`, `RuntimeVramText`, `RuntimeContextText`,
`RuntimeReusedText`, `DraftIndicatorText`, `DraftTooltip`, `IsDraftActive`, `IsDraftInactive`,
`HasFooterStats`, `DecodeText`, `PrefillText`, `TtftText`, `HasModelBadge`, `ModelBadge`,
`ReasoningMetaText`, `HasReasoningMeta`.

`ChatsViewModel` also exposes `SetActiveMode(title, context, apiModelId)`,
`SetDraftRequested(requested, reason)` and `SetModeSwitchState(active, reason)` to the shell.

## Context engine (1.0.1)

The chat screen owns the user-facing surface of the Lolik Context Engine. The engine itself lives in
`Services/Context/*`; this screen only assembles requests and shows measurements. Contract:
`docs/CONTEXT_ENGINE.md`, wiring: `docs/CONTEXT_ENGINE_IMPL.md`.

**Request path.** When `AppSettings.ContextEngineEnabled` (default on), every send builds its message
list through `ContextAssembler.Build(...)` using the project-memory digest, the compaction summary and
its `CoveredToSeq`, the append-only history, and optional retrieved snippets. Stored messages are never
mutated; the returned `AssembledContext` is used only for this request. With the engine off — or if
assembly throws — the raw system prompt plus history path is used unchanged. The engine is additive, so
a broken index or digest never blocks chat.

**Overflow banner.** Above the performance strip, a non-modal warning (`ctx_overflow_title`) shows
`used of max` and a one-click **Compact now** button. It never hides or truncates messages. If the
working context still exceeds the window the request fails on the server with
`context_length_exceeded` (the engine runs with `--no-context-shift`); nothing is silently dropped.

**Context panel.** A collapsible right-rail overlay opened from the perf-strip `Ctx NN%` chip. It shows:
used / max / remaining, a percent bar, the system/history/files/tools token breakdown, reused vs new
tokens, the last compaction time and freed tokens, the project-memory revision, the prefix-cache status
(stable vs. invalidated), the DFlash state from `draftActive`, and the current budget reason. Token
values that are estimates carry a leading `~`; server `usage`/`timings` win when present. Actions:
**Compact**, **Undo**, **Memory**, **Full history**. A list of the last 10 compactions (time, freed
tokens, manual/auto) is shown below the actions; **Undo** restores the working context of the most
recent one (history on disk is untouched).

**Compaction preview.** `/compact` in the composer and the panel's **Compact** button both open a
preview; neither applies immediately. The preview shows the 15-section summary, tokens before / after /
freed, the estimated re-prefill seconds, and a warning that compaction changes the prefix and the hybrid
GDN model must re-prefill the whole context (invalidating the prefix cache). **Apply** commits the
working context; **Cancel** leaves it unchanged. The full chat stays on screen and on disk throughout.
Compaction runs between requests on the current model; it is refused with a clear message while a reply
is streaming (`ctx_reason_streaming`).

**Auto-compact.** `Settings → Context engine` exposes the engine toggle, an Auto-compact toggle and the
Suggest/Apply thresholds (defaults 70% / 90%). After each completed reply the view model evaluates
`ContextBudget.Evaluate` with measured tokens and prefill t/s. Auto-apply happens only when the engine
allows it (`AutoApplyAllowed`), no stream is active, and the policy is satisfied; `prefix_reuse_winning`,
`cost_too_high`, `cooldown` and `overflow_guard` are respected and their reason is shown in the panel
(`ContextReasonText`).

**Project memory.** The **Memory** action opens the 15-section editor for the project (currently the
chat id; the workspace path when available). Edits are written section-by-section via
`PutSectionAsync` only on **Save**, never per message. Saving changes the digest and invalidates the
prefix cache; the next request re-prefills (the panel flags this).

**Retrieval.** On chat load the view model indexes messages (`IndexMessagesAsync`) and attached text
files into FTS; retrieval is enabled per send only when context use is below 40%, so it never threatens
prefix reuse. Whole files or repositories are never injected automatically.

**Compaction completer.** `StudioLocalCompleter` implements `ILocalCompleter` through the same local
`/v1/chat/completions` endpoint (non-streaming, `temperature=0.15`, active model, bounded timeout). It is
the only path summarization uses; no second background model is started. It refuses while streaming.

**Perf strip.** The strip tooltip (`PerfStripTooltip`) reports the last compaction: time, freed tokens,
and manual/auto.

**Strings.** All labels live under the `ctx_*` keys in `Assets/Strings-en.json` and `Strings-ru.json`.

## Open issues

- `POST /api/modes/cancel` is not implemented by the backend. Cancel stops the client-side wait and
  shows "cancelled"; the server job may still finish, in which case the next modes/runtime refresh
  reflects the actual active mode. No fake success is shown.
- Visual verification was not performed in this environment (no live window/DPI pass). Bindings and
  styles were validated by a full `dotnet build` (0 errors, 0 warnings); runtime rendering is
  unverified.
- `draftActive` is only as good as the backend supervisor: if an older backend omits it, the UI stays
  at `DFlash ?` by design.
- The `XXL 128K` option is shown disabled when the planner reports it unavailable/experimental; this
  depends on the backend returning `launchFit.fits = false` or `enabled = false`.
