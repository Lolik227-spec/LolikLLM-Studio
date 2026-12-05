# LolikLLM Studio 1.0.1 — Performance & Stability Update

Released 2026-12-06. This is an in-place update over 1.0.0: settings, chat history, project
memory, SQLite databases, API keys, model files and OpenCode configuration are preserved.

## Highlights

- **Turbo 9B is faster**: 73.4 → **79.68 t/s** at 32K with DFlash speculative decoding
  (+8.6%), measured with the server's own timings.
- **140 MiB more free VRAM** at 32K, with the same Q4_K_M weights.
- **DFlash never fails silently**: `draft-dflash` is enforced, and a failed draft load
  relaunches the same mode without acceleration while the GUI shows the verified state.
- **VRAM planner** now judges a mode switch by the memory it will have after the old engine
  stops, and refuses impossible contexts with a suggested, explicit alternative.
- **Context Engine**: Smart Compact, Auto Compact, undo, exact token accounting, overflow guard
  and deterministic project memory.

## Performance

Same machine, same model files, same quantization, no overclocking.

| Model | Quantization | Context | Speculative | Before | After | Improvement |
|---|---|---|---:|---:|---:|---:|
| Ornith 9B Turbo | Q4_K_M | 32K | DFlash n-max 3 | 73.4 t/s | **79.68 t/s** | +8.6% |
| Ornith 9B Turbo (dialog suite) | Q4_K_M | 32K | DFlash n-max 3 | — | 70–72 t/s | — |
| Ornith 35B-A3B Smart | Q4_K_M | 64K | off | ~26 t/s | 23.1 t/s now · 33.2 t/s idle desktop | up to ~+27% |

Measurement: inference-server `predicted_per_second` / `prompt_per_second`, greedy, fixed prompt,
after warm-up. VRAM from `nvidia-smi`. Full hardware table is in the README. Smart streams
~21.9 GB of experts from RAM per token, so its number depends on free RAM; the 23.1 t/s figure
is the current, reproducible one, measured with normal session load.

## Fixed

- Mode switching could be refused because the fit check ran while the previous model still held
  the VRAM; the planner now accounts for the memory the stopped engine releases.
- Draft state leaked between profiles: `/api/model/load` and profile activation now reset it, and
  `draftRequested` comes from the user/profile rather than the previous engine.
- An oversized context is refused with `SuggestedContext` instead of launching and failing; for
  Smart the estimate now includes a 350 MiB CUDA runtime reserve, because 64K at ~7.0 GiB free
  passed the old check and then died with `cudaErrorSharedObjectInitFailed`.
- Corrupt `settings.json` / `profiles.json` are quarantined to `.corrupt-<timestamp>` instead of
  crashing the backend.
- Supervisor stop timeout re-kills and reports instead of hanging.
- `VerifyDraftAsync` polling is bounded.
- Restoring the previous profile after a failed switch keeps the draft flags consistent.
- Context Engine: first-compaction undo baseline, UI-thread SQLite work moved off the UI thread,
  double-counted tokens, cost-guard denominator, retrieval threshold on assembled tokens,
  Apply disabled while streaming, stale preview invalidation, polling stop with no chat.
- UI: mode-switch guard, selector visibility, 15-minute poll timeout, async key read and bench
  export, scroll and column-width fixes, chat virtualization, localization 500/500.

## Engine

- Turing MMQ dispatch for k-quants at `ne11 >= 2`; 2875/2875 `MUL_MAT` tests passed.
- Fused gate/up+GLU confirmed at runtime for the 4-row verify.
- The Flash-Attention vec path was tried and rejected (measured regression); it is not shipped.
- Q6_K AVX2 repack disabled on x86 after it measured slower than the generic vecdot for the 35B.

## Requirements

- Windows 11 x64, NVIDIA GPU with 8 GB VRAM and a CUDA 13 driver.
- 32 GB RAM for Smart mode.
- Models are not included; see the README for sources.

## Install / update

1. Stop LolikLLM Studio.
2. Replace the application files with this release, keeping your `models\` folder.
3. User data in `%LOCALAPPDATA%\LolikLLM` is untouched.
4. Start `LolikLLM.cmd`, select a mode, and confirm the version in Settings → About.

## OpenCode

```
Base URL: http://127.0.0.1:8090/v1
API key:  %LOCALAPPDATA%\LolikLLM\apikey.txt
Models:   turbo-9b-balanced | turbo-9b | turbo-9b-long | turbo-9b-xxl | smart-35b
```

## SHA-256

Checksums for the release archive are published with the release assets.
