# LolikLLM Studio

Local LLM workstation for a single 8 GB consumer GPU: an optimized llama.cpp-based inference
engine, a native Windows GUI, a model manager and an OpenAI-compatible local API.

Target hardware: RTX 2060 SUPER (Turing SM 7.5, 8 GB) + Ryzen 5 5500 + 32 GB DDR4-3200.
Primary model: **Ornith-1.5-35B-A3B** (Qwen3.5-MoE, 40 layers, 256 experts, 8 active, ~3 B active
params) at Q4_K_M, plus a DFlash2 block-diffusion draft for speculative decoding.

## What is here

| Path | Contents |
|---|---|
| `core/` | pinned llama.cpp checkout + `patches/` (our engine changes) |
| `server/` | `LolikBackend` — supervisor, proxy, queue, metrics, AutoTune |
| `studio/` | `LolikStudio` — WPF/MVVM desktop app (RU/EN, dark + green) |
| `optimizer/` | search space, scoring, profile store |
| `benchmarks/` | throughput/latency harness, quality suite |
| `experiments/` | isolated experiments with measured notes |
| `results/` | raw measurement JSON |
| `docs/` | architecture, API contract, research notes, reports |

## Quick start

```powershell
# build engine (requires VS2022 Build Tools + CUDA toolkit)
powershell -File scripts\build_core.ps1

# build and run the app
powershell -File scripts\build_studio.ps1
```

## Honest status

See `docs/REPORT.md` — it reports only measured numbers from this machine, including what did not
help. No synthetic metrics are used anywhere in the app.
