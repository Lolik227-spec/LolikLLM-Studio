# LolikLLM Studio — Architecture

## Product layout

```
LolikStudio.exe (WPF, .NET 10, MVVM)          GUI, chats, models, lab, monitoring
   │  HTTP 127.0.0.1:8090  (control API, SSE)
   ▼
LolikBackend.exe (ASP.NET Core)               process supervisor, queue, proxy, metrics, AutoTune
   │  child process
   ▼
llama-server.exe (core/llama.cpp, CUDA)       the single inference instance (OpenAI API /v1)
```

- Exactly **one** inference process. GUI never loads a model itself; it talks to the backend.
- External clients (OpenCode, Python) talk to the backend on `127.0.0.1:8080/v1`, which proxies to
  the single `llama-server` instance. No second model is created.
- Secrets (API key, proxy key) are generated locally, stored in `%LOCALAPPDATA%\LolikLLM\`, never logged.
- All chat data in SQLite `%LOCALAPPDATA%\LolikLLM\studio.db`.

## Processes and ports

| Process | Port | Purpose |
|---|---|---|
| LolikBackend | 8090 (loopback) | control API + metrics |
| LolikBackend `/v1` | 8080 (loopback by default) | OpenAI-compatible public API |
| llama-server | 8081 (loopback) | internal upstream, never exposed |

Ports configurable in settings. LAN exposure is opt-in and forces API-key auth.

## Repository map

- `core/llama.cpp` — pinned upstream, plus `core/patches/` (our changes, numbered, reproducible).
- `core/build` — out-of-tree CMake build (CUDA, sm_75).
- `server/LolikBackend` — supervisor + proxy + metrics + AutoTune engine.
- `studio/LolikStudio` — WPF app.
- `optimizer/` — AutoTune profiles, search space definitions, scoring.
- `benchmarks/` — node/JS harness (SSE + OpenAI client), quality suite.
- `experiments/` — isolated experiments, each with a results note.
- `results/` — measurement JSON/CSV.

## Hardware target (measured, this machine)

- CPU AMD Ryzen 5 5500 (Zen 3, 6C/12T, 16 MB L3), DDR4-3200 dual channel 2×16 GB
- GPU RTX 2060 SUPER 8 GB GDDR6, Turing SM 7.5, driver 591.86, CUDA 13.1 runtime
- Windows 11 build 26200

## Lolik Fusion Engine (research track)

Single adaptive controller that couples three subsystems:

1. **DFlash2 speculative block** — draft produces a block, target verifies in one batched pass.
   Batch > 1 amortises MoE expert weight reads, so speculative decoding multiplies the *memory-bound*
   decode step rather than only the compute step.
2. **Adaptive expert cache** — expert activation histogram → hot-set placement in VRAM; LFU/LRU
   eviction; prefetch of predicted experts during draft forward.
3. **Turing CUDA path** — batch verification kernels, fp16 tensor-core mma for the batched matmuls,
   CUDA graph reuse, minimal host sync.

Every sub-feature has an independent on/off switch and is automatically disabled when measured
decode throughput regresses (`optimizer` supervisor).

## Measurement rules

- Decode t/s measured over ≥64 generated tokens, warm model, greedy or fixed seed.
- Prefill and decode reported separately. TTFT separately.
- Draft tokens never counted as accepted without target verification.
- Optimisations that do not change numerics must reproduce greedy output token-for-token.
