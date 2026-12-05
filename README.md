# LolikLLM Studio

Local LLM workstation for a single 8 GB consumer GPU: an optimized llama.cpp-based inference
engine, a native Windows GUI, a model manager and an OpenAI-compatible local API.

Target hardware: RTX 2060 SUPER (Turing SM 7.5, 8 GB) + Ryzen 5 5500 + 32 GB DDR4-3200.
Primary model: **Ornith-1.5-35B-A3B** (Qwen3.5-MoE, 40 layers, 256 experts, 8 active, ~3 B active
params) at Q4_K_M, plus a DFlash2 block-diffusion draft for speculative decoding.

## What is here

| Path | Contents |
|---|---|
| `core/` | pinned llama.cpp checkout (built with CUDA, unpatched upstream) |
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

**v1.0.0**, measured on the target machine (RTX 2060 SUPER 8 GB, Ryzen 5 5500, 32 GB DDR4-3200):

| Metric | Value |
|---|---|
| Decode, 64k context, default profile | **33.2 t/s** (median of 3 warm runs) |
| Decode, 64k context, with a browser decoding video | 16.7-17.6 t/s |
| Peak observed decode | 37.9 t/s |
| Prefill | 32-42 t/s |
| Context | 65,536 tokens, q8_0 KV |
| VRAM | 7.4-7.8 GB of 8 GB |
| RAM working set | ~16.9 GB |
| Smoke tests | 28/28 |

Speculative decoding with the DFlash2 draft and the MoE expert cache were both measured and
are slower on this hardware, so they are off by default. 70 t/s is not reachable: the CPU-resident
experts alone cost ~48 ms per token and the GPU has room for only 10-11 of 41 blocks.
Full measurements and the impossibility argument are in `docs/REPORT.md` and `docs/EXPERIMENTS.md`.
