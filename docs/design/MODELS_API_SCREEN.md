# Models and Local API screens — implementation notes

Scope: the two secondary screens of LolikLLM Studio, rebuilt against
`docs/design/UI_SPEC.md` and the `Graphite` tokens in
`studio/LolikStudio/Themes/Design.xaml`.

Files changed:

- `studio/LolikStudio/Views/ModelsView.xaml` (+ `.cs`)
- `studio/LolikStudio/Views/LocalApiView.xaml` (+ `.cs`)
- `studio/LolikStudio/ViewModels/ModelsViewModel.cs`
- `studio/LolikStudio/ViewModels/LocalApiViewModel.cs`

`Services/ModelCatalog.cs` was not modified: `/api/models` already returns one
entry per GGUF file with the real `sizeBytes`.

---

## 1. Models screen

### Layout

- Toolbar row: backend dot + models root, `Refresh list`, `Scan`, `Import GGUF`
  (the single primary action), `Unload`.
- Inline offline card (`Retry`) replaces the old "status line only" state.
- Runtime strip card (78–84 high) with four columns: active mode + API id + ctx /
  KV / draft caption, decode t/s + prefill caption, VRAM used / total,
  VRAM free.
- Body grid: flexible table column + 20 gap + 320 px inspector rail on wide
  content (`ActualWidth ≥ 900`, ≈ window width 1210). Below that, the rail is
  re-hosted below the table by `ModelsView.xaml.cs`; it is never hidden.
- Installed-models table columns follow the spec: `MODEL *`, `FAMILY / PARAMS
  118`, `QUANT 64`, `SIZE 70`, `CTX 64`, `STATE 104`, `ACTIONS 150`.
- Turbo-variant table: `MODE *`, `CTX 64`, `DECODE T/S 72`, `PREFILL T/S 72`,
  `KV 64`, `DFLASH 60`, `FIT 112`, `ACTION 72`.
- Smart (35B) card: context pill, expert-offload line, decode / prefill / peak
  VRAM.
- Downloads card is rendered only when `Downloads.Count > 0`; progress bars
  exist only for rows actually reported by `GET /api/download`.
- Hugging Face catalog is now a dense row list, not a card grid.

### Data and bindings

| UI block | Source |
|---|---|
| Installed rows | `ModelsViewModel.Models` ← `ModelCatalog` ← `GET /api/models` |
| File size | `ModelDto.sizeBytes` (`Fmt.Size`) |
| Params/family | regex on display name, then file name (`35B-A3B`, `9B`) |
| Context | `ModelDto.contextLength`, compacted to `64K` / `128K` |
| Loaded state | `HealthResponse.llama.modelPath` compared with `ModelDto.path` |
| `Needs X GB` | `ModeFit.launchFit.requiredMb/freeMb` of the mode that owns the file; file-size heuristic only for files without a mode (DFlash draft) |
| Runtime strip | `GET /api/modes` (`activeMode`, `vram`) + `GET /api/metrics` + `GET /api/system` |
| Turbo rows | `GET /api/modes` → `modes[]` (title, apiModelId, contextSize, measured, kvCacheType, draftEnabled, enabled, available, experimental, launchFit) |
| Smart card | `/api/modes` smart entry + `/api/profiles` (`args.nCpuMoe`, `args.threads`) |
| Storage rail | `ModelDir` setting, sum of downloaded sizes, `GET /api/system` disks |

Actions kept functional:

- `Load` = `POST /api/model/load` (existing `ModelCatalog.LoadAsync`).
- `Eject` = `POST /api/model/unload`.
- `Reveal` = Explorer `/select,` on the GGUF path (falls back to the folder).
- `Open folder` = Explorer on the configured model root.
- Turbo `Load` = `POST /api/modes/{id}/activate`, then poll
  `GET /api/modes/job` and refresh health/modes/system. No new client methods
  were added to `ControlApi`; the existing generic verbs are used.
- Download pause / resume / cancel and the HF catalog download flow are
  unchanged.

Honesty rules applied:

- The loaded row is highlighted with a 2 × 28 px accent rail plus accent state
  dot, never a filled green row.
- `fits` / `needs X` come from `launchFit`; `null` is rendered as
  `not evaluated` with a tertiary dot.
- XXL shows a `experimental` badge and its Load button is disabled whenever
  `available == false` (the backend folds planner fit into `available`);
  `default` follows the backend's `isDefault` flag.
- No storage progress bar is drawn because `/api/system` reports free space but
  not total volume size (a percentage would be invented).

---

## 2. Local API screen

### Layout

- Status strip: server dot + `online/offline/stopped` pill, control caption,
  `http://127.0.0.1:8090/v1` (mono, accent), copy, refresh.
- Two columns `1 : 1.15` with a 14 gap (spec 518 / 596 at the reference width);
  below `ActualWidth < 900` the right column is stacked under the left one.
- Left: server card (port, LAN, auth, start/stop), API-key card, public-listener
  URL card, model-id table.
- Right: snippet card (cURL / Python / TypeScript), endpoint table, connection
  tester, security note.

### Bindings

| UI block | Source |
|---|---|
| Base URL | `OpenAiBaseUrl` = `ControlApi.BaseUrl + "/v1"` (control proxy, port 8090) |
| Public listener | existing `BaseUrl` / `UiBaseUrl` (server status port) |
| Model ids | static `ApiModelIdRow` list: `smart-35b`, `turbo-9b`, `turbo-9b-balanced`, `turbo-9b-long`, `turbo-9b-xxl` (experimental) |
| Endpoints | static `ApiEndpointRow` list: `GET /v1/models`, `POST /v1/chat/completions`, `GET /api/health`, `GET /` |
| Tester | `GET /v1/models` for model count, then a 16-token `POST /v1/chat/completions` for the prompt; result line `status · ms · N models` |
| Security | loopback-only note, LAN-off-by-default note, API-key coupling |

Snippets now use the `turbo-9b-balanced` id and the control proxy URL
(`8090/v1`), so they work even when the separate public listener is stopped.
The key card, rotate-key confirmation, full-key reveal, start/stop and LAN/auth
switches are preserved.

---

## 3. UI_SPEC sections applied

- §2 tokens only (`Brush.Surface.*`, `Brush.Text.*`, `Brush.Accent`,
  `Brush.Warn`, `Brush.Code.*`, `Brush.Border.*`). No new colours, no hex.
- §3 type scale (`Text.Title` is supplied by the window app bar; screens use
  `Text.Subtitle`, `Text.Body`, `Text.Caption`, `Text.Label`, `Text.Section`,
  `Text.Mono`); 11 px minimum.
- §4 spacing 4/8/12/14(rail gap)/16/20; radii via `Card`, `Chip`, `Pill`,
  `Badge`.
- §5 components: `Card`, `Card.Raised`, `Button.Primary/Secondary/Ghost/Danger`,
  `Button.Icon`, `SegmentedGroup`/`SegButton`, `Chip`, `Pill`, `Badge.*`,
  `StatusDot` equivalents, `ProgressBar`, `InputBox`, `PillText`.
- §7.2 Models: runtime strip, table columns/row density, 320 rail, storage.
- §7.3 Local API: 64 app bar (window), 1 : 1.15 columns, 14 gap, 16 card
  padding, dot + word status, 380→320 px mono code area.
- Accent budget: Models = import (primary) + live values/dots; Local API =
  start server (primary) + live dot/base URL.

---

## 4. Verification

```
dotnet build studio\LolikStudio\LolikStudio.csproj -c Debug
→ 0 errors, 0 warnings
```

Visual verification was not performed from screenshots (no image tooling in
this session). Layout correctness is based on the fixed column math above:
at 1440 × 900 the content area is 1128 px, so the Models table receives 788 px
and the Local API left column ≈ 514 px, matching the spec reference.

---

## 5. Backend data still missing / requested

1. **`GET /api/runtime`** does not exist. The runtime strip is fed by
   `GET /api/metrics` (decode/prefill/TTFT/accept) plus `GET /api/modes`
   (`activeMode`, VRAM). A dedicated runtime endpoint that also reports the last
   measured decode/prefill and VRAM in one call would remove the extra round
   trips.
2. **`ModeView` should expose the launch profile args** (`nCpuMoe`, `threads`,
   `batch`, `ubatch`, `flashAttn`). Today the Smart card needs a second
   `GET /api/profiles` call and still cannot show batch/KV details from the mode
   itself.
3. **Per-file VRAM for draft-only GGUFs.** The DFlash file is not owned by a
   mode, so its `Needs X GB` state uses the old size heuristic. A planner entry
   (or `requiredMb`) for draft files would make the state exact.
4. **Accept-rate unit** in `/api/metrics` is ambiguous (0–1 vs 0–100). The UI
   normalises values `≤ 1` to percent, but a documented unit would remove the
   guess.
5. **No docs route.** The backend has no `/docs` or OpenAPI page, so the
   endpoint `Open` action only targets the JSON endpoints (`/`, `/v1/models`,
   `/api/health`). `POST /v1/chat/completions` has no meaningful browser target
   and correctly has no Open button.

---

## 6. Open issues / notes for the Lead

- Installed models and the HF catalog use `ItemsControl` inside the page
  `ScrollViewer`; these lists are bounded (local GGUFs, curated catalog), so
  virtualization was not added. Downloads, which can accumulate, are a short
  list as well and the backend keeps completed rows capped.
- Responsive collapse is decided from the control's `ActualWidth` (900 px),
  which corresponds to ≈ 1212 px window width with the 264 sidebar and 24 px
  page padding.
- New technical labels (`Installed models`, `Turbo variants`, `FAMILY / PARAMS`,
  `DFLASH`, endpoint/model descriptions, tester copy) are intentionally
  English-only: adding keys would require editing the shared localization files
  owned by another agent. Existing labels use `{loc:Loc …}` / `L.T`.
- No delete-model command existed before this change and none was added, so
  there is no destructive confirmation path on this screen.
