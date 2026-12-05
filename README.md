# LolikLLM Studio

**A high-performance local AI platform and agentic coding workspace, built for consumer NVIDIA
GPUs with limited VRAM.**

LolikLLM Studio runs everything on your own machine: a tuned inference engine, two model modes,
speculative decoding, a context engine and an OpenAI-compatible API. No mandatory cloud
subscription, no account, no telemetry.

![status](https://img.shields.io/badge/release-1.0.1-brightgreen)
![platform](https://img.shields.io/badge/platform-Windows%2011-0078D6)
![engine](https://img.shields.io/badge/engine-llama.cpp%20fork-lightgrey)
![api](https://img.shields.io/badge/API-OpenAI--compatible-blue)

---

## Why this exists

Most local stacks assume 12-24 GB of VRAM. This one is tuned for an **8 GB RTX 2060 SUPER**
(Turing, SM 7.5): the engine keeps the fast 9B model fully resident with speculative decoding,
and splits a 35B MoE between GPU and CPU so a larger model remains usable on the same card.

## Features

- **Fully local generation** — weights, prompts and chats never leave the machine.
- **Custom optimized inference engine** — a patched llama.cpp build with Turing-specific
  quantization dispatch, fused kernels and DFlash speculative decoding.
- **Two model modes** — *Turbo* (Ornith 9B, GPU-resident, up to 128K context) and
  *Smart* (Ornith 35B-A3B MoE, GPU+CPU split).
- **DFlash speculative decoding** with automatic, visible fallback: if the drafter cannot load,
  the app relaunches the same mode without acceleration and says so in the UI.
- **Adaptive Runtime** — selects context and draft settings from the current free VRAM.
- **VRAM planner** — refuses impossible launches, suggests the largest context that actually fits,
  and never reports a load that did not happen.
- **Context Engine** — Smart Compact and Auto Compact, exact token accounting, undo of the last
  compaction, overflow guard, and deterministic project memory.
- **Long-term project memory** — stable, byte-identical digests so prefix caching keeps working.
- **Prefix caching** — up to 99.3% of a growing agent prompt reused in the measured test.
- **OpenAI-compatible API** on localhost, with API-key auth and `/v1/models` context metadata.
- **OpenCode integration** — ready-made provider config and model aliases.
- **Modern desktop UI** — chat, models, local API, lab and settings screens, light and dark themes,
  English and Russian localization.
- **No mandatory cloud** — works offline after the model files are in place.

## Benchmark Hardware

All numbers below were produced on this exact machine. No hardware was replaced, no component
was overclocked, and the model quantization is unchanged.

| Component | Specification |
|---|---|
| CPU | AMD Ryzen 5 5500 — 6 cores / 12 threads, 3.6 GHz base clock |
| GPU | NVIDIA GeForce RTX 2060 SUPER — 8 GB GDDR6, Turing SM 7.5, 34 SMs, 448 GB/s, PCIe 3.0 x16 |
| RAM | 32 GB DDR4-3200 (2 × 16 GB, dual channel) — measured ≈30.5 GB/s streaming read |
| OS | Windows 11 Pro, build 26200 |
| Driver / CUDA | NVIDIA 591.86 / CUDA 13.1 |
| Overclock | None — stock CPU, GPU and RAM clocks; stock 184 W GPU power limit |

### Before / after

| Model | Quantization | Context | Speculative decoding | Before | After | Improvement |
|---|---|---|---:|---:|---:|---:|
| Ornith 9B Turbo | Q4_K_M | 32K | DFlash n-max 3 | ~36–40 tok/s | **79.7 tok/s** peak · 70–72 tok/s sustained | ~2× |
| Ornith 35B Smart | Q4_K_M | 64K | off | ~26 tok/s | **23.1 tok/s** current · 33.2 tok/s on an idle 32 GB machine | up to ~+27% |

**Measurement method.** Decode and prefill are the inference server's own timings
(`predicted_per_second` / `prompt_per_second`) after a warm-up request, greedy
(`temperature = 0`), fixed prompt. "Peak" is a single generation; "sustained" is a 128-token
dialog suite that also includes time to first token. VRAM is read with `nvidia-smi` while the
model is loaded. The same model files (Q4_K_M, no requantization) were used before and after.

Smart streams ~21.9 GB of expert weights from system RAM on every token, so its decode rate
depends on how much RAM is free. The 22.8–23.1 tok/s row is `llama-bench tg128` (3 runs) measured
today with ordinary desktop/session load; 33.2 tok/s was measured on the same machine with the
desktop idle. The 9B rows are unaffected by this because the whole model is resident in VRAM.

## Measured performance

Hardware as listed above. Engine: llama.cpp fork at `db7654fe` + Lolik patches, CUDA sm_75.

| Model / mode | Context | KV | Speculative | Decode | Prefill | VRAM used |
|---|---:|---|---|---:|---:|---:|
| Ornith 9B — Turbo Balanced | 32K | q8_0 | DFlash n-max 3 | **79.7 t/s** peak · 70–72 t/s sustained | 383 t/s | 7.7 GB |
| Ornith 9B — Turbo Long | 64K | q8_0 | off | 48.5–49.4 t/s | 409–419 t/s | 7.2–7.4 GB |
| Ornith 9B — plain decode | 8K | q8_0 | off | 53 t/s | — | 6.4 GB |
| Ornith 35B-A3B — Smart | 64K | q8_0 | off | 22.8–23.1 t/s now · 33.2 t/s with an idle desktop | 40 t/s | 6.9–7.0 GB |

### Correctness and stability

- **2875/2875** CUDA `MUL_MAT` numerical tests passed after the quantization-dispatch change.
- **10/10** Context Engine tests passed.
- **99.3%** prefix reuse in the measured growing-conversation test (3 461 of 3 485 tokens skipped).
- **140 MiB** more free VRAM at 32K after the MMQ change (7 692 MiB used, 315 MiB free).
- Greedy output is byte-identical between the 1.0.0 and 1.0.1 engines on the reference prompt.
- No change to the models' base quantization; no overclocking, no voltage or power-limit changes.

## Requirements

- Windows 11 x64.
- NVIDIA GPU with at least **8 GB** VRAM and a driver supporting CUDA 13 (Turing or newer).
- **32 GB** system RAM for the 35B Smart mode (16 GB is not enough).
- ~7 GB disk for the 9B + drafter, ~22 GB for the 35B. Weights are **not** bundled.

## Installation

1. Download the release archive (or clone this repository and run
   `scripts\build_portable.ps1 -Version 1.0.1`; the engine changes are in
   `patches/lolik-engine-1.0.1.patch` on top of llama.cpp `db7654fe`).
2. Extract it to a folder of your choice.
3. Put the model files in `models\` (see below).
4. Start `LolikLLM.cmd` (or `LolikStudio.exe`) and pick a mode.

User data (settings, chats, API key, logs) is stored in `%LOCALAPPDATA%\LolikLLM` and is preserved
when the application folder is updated.

### Model files

Weights are distributed by their publishers, not by this project:

| File | Source |
|---|---|
| `Ornith-1.5-9B-Q4_K_M.gguf` | <https://huggingface.co/ornith-ai/Ornith-1.5-9B-GGUF> |
| `Ornith-1.5-9B-DFlash-Q4_K_M.gguf` | <https://huggingface.co/ornith-ai/Ornith-1.5-9B-DFlash> |
| `Ornith-1.5-35B-A3B-Q4_K_M.gguf` | <https://huggingface.co/ornith-ai/Ornith-1.5-35B-A3B-GGUF> |

Expected layout:

```
models\ornith9b\Ornith-1.5-9B-Q4_K_M.gguf
models\dflash9b\Ornith-1.5-9B-DFlash-Q4_K_M.gguf
models\ornith\Ornith-1.5-35B-A3B-Q4_K_M.gguf
```

## Connect OpenCode

The backend exposes an OpenAI-compatible endpoint on loopback:

```
Base URL:  http://127.0.0.1:8090/v1
API key:   %LOCALAPPDATA%\LolikLLM\apikey.txt
Models:    turbo-9b-balanced | turbo-9b | turbo-9b-long | turbo-9b-xxl | smart-35b
```

A provider snippet is in `docs/integration/opencode.local.json`; the helper
`scripts\opencode_integration.ps1` merges it into your OpenCode config. Restart OpenCode after
changing the configuration; `opencode models` should list the Lolik models.

## Local API

- `GET /api/health` — version and readiness.
- `GET /api/modes` — modes, fit estimates and effective context.
- `POST /api/modes/{id}/activate` — load a mode (optional `?context=`).
- `GET /v1/models`, `POST /v1/chat/completions` — OpenAI-compatible surface.
- SSE streaming, metrics, logs and bench endpoints for the desktop UI.

The API binds to loopback only by default. If no API key is configured, the app creates one and
requires it for `/v1` requests.

## Privacy

Everything is local. The application does not send chats, prompts, telemetry or usage data to any
server. The repository contains no API keys, no chat history, no databases and no model weights.

## Documentation

- `docs/REPORT.md` — release report with measured results.
- `docs/TURBO_MEASURED.md` — Turbo configuration and measurement method.
- `docs/CONTEXT_ENGINE.md` — context engine design.
- `docs/integration/OPENCODE.md` — OpenCode setup.

## License

The LolikLLM Studio application code is provided under the MIT License (see `LICENSE`).
The bundled inference engine is a fork of [llama.cpp](https://github.com/ggml-org/llama.cpp),
distributed under the MIT License; see `THIRD_PARTY_NOTICES.md` for the full notices.
Model weights are governed by the licenses of their respective publishers.

---

*LolikLLM Studio 1.0.1 — built and measured on an 8 GB Turing card.*
