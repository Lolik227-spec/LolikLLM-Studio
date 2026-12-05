# Experiment log - LolikLLM

Every performance claim in this repository points to a row in `results/probe-log.txt` /
`results/probe.jsonl` and to the notes below.
Rules: same weights, same sampling (temperature 0), same prompts, 128-256 generated tokens,
warm model, one model process at a time. Throughput is the median of 3 warm runs unless stated.

## Hardware / software baseline

| Item | Value |
|---|---|
| GPU | RTX 2060 SUPER 8 GB, Turing SM 7.5, driver 591.86, PCIe 3.0 x16 |
| CPU | Ryzen 5 5500, 6C/12T, Zen 3, AVX2 (no AVX-512), 3.6 GHz base (4.1-4.2 GHz observed) |
| RAM | 2 x 16 GB DDR4-3200 dual channel, measured ~34.6 GB/s (`winsat mem`) |
| OS | Windows 11 26200 |
| Engine | llama.cpp `db7654fe` (2026-12-05), CUDA 13.x, `GGML_CUDA_FA_ALL_QUANTS=OFF` |
| Model | Ornith-1.5-35B-A3B Q4_K_M, 21.86 GB (20.36 GiB), sha256 `12d8d5c0...614a` |
| Draft | Ornith DFlash2 F16 GGUF, 1.06 GB, sha256 `ab6c5334...5ef4` |
| KV cache | q8_0 K and V, flash-attention on, one server slot (`--parallel 1`) |

## Final measured results (GPU exclusive)

"GPU exclusive" means no browser/video/emulator was using the GPU during the run.
The same binary under a normal browser session loses roughly 45% (see the next table),
because the desktop compositor and a video tab compete for the same 8 GB card.

| Config | Context | nCpuMoe | Decode t/s | Prefill t/s | VRAM used | Note |
|---|---:|---:|---:|---:|---:|---|
| product default | 65536 | 32 | 33.2 | 32.8 | 7455 MiB | shipped default |
| ubatch 768 | 65536 | 32 | 35.3 | 38.3 | 7382 MiB | +2 t/s, less VRAM |
| best split | 65536 | 31 | 36.3 | 35.3 | 7767 MiB | only 425 MiB headroom, risky |
| safety split | 65536 | 33 | 34.3 | 41.9 | 6913 MiB | survives a browser |
| ubatch 768 | 65536 | 33 | 34.4 | 37.8 | 7029 MiB | |
| short context comparison | 8192 | 33 | 34.8 | 33.6 | 6335 MiB | 64k costs ~1-2% |
| too tight | 65536 | 30 | 24.2 | 32.2 | 7738 MiB | partial VRAM spill |
| startup baseline | 4096 | 30 | 34.9 | 42.3 | 7350 MiB | pre-64k baseline |
| startup baseline | 4096 | 29 | 36.4 | 41.1 | 7780 MiB | best short-context number |
| ubatch 768 | 4096 | 30 | 35.8 | 42.2 | 7362 MiB | |
| process priority 2 | 4096 | 30 | 35.5 | 39.9 | 7335 MiB | no gain |
| load-mode none | 4096 | 30 | 36.6 | 40.3 | 7331 MiB | 26 s load |
| 12 threads | 4096 | 30 | 32.4 | 38.9 | 7344 MiB | 10 threads is better |

Peak observed decode: **37.9 t/s** (single run, ctx 8k, nCpuMoe 30, before the desktop grew).
Stable ceiling at 64k with a browser open: **~17 t/s**.

## Real desktop (Opera GX open, hardware video in a tab)

| Config | Context | nCpuMoe | Decode t/s | VRAM used |
|---|---:|---:|---:|---:|
| default | 8192 | 30 | 20.0 | 7769 MiB |
| default | 65536 | 32 | 18.3 | 7609 MiB |
| safety | 65536 | 34 | 16.6 | 6758 MiB |
| max CPU offload | 65536 | 38 | 17.4 | 4800 MiB |
| f16 KV | 65536 | 36 | 18.5 | 6320 MiB |
| live chat through the public API | 65536 | 32 | 16.7-17.6 | 7429 MiB |

The browser's GPU load was measured at 19% SM / 4% video-decode. Suspending the browser
restores the same process to 36.4 t/s, so this is contention for the GPU, not a code regression.
`nvidia-smi` keeps the card at its 1200 MHz base clock while a video tab is active; forcing
1600 MHz with `nvidia-smi -lgc` recovers only ~6%, so the loss is real GPU/host interference.

## Rejected experiments

| Experiment | Result | Verdict |
|---|---|---|
| DFlash2 speculative, n-max 3 | 30.6 t/s, acceptance 55%, mean draft 2.65 | 15% slower than no draft |
| DFlash2 speculative, n-max 5 | 26.9 t/s | rejected |
| DFlash2 speculative, n-max 7 | 23.6 t/s | rejected |
| MoE expert cache 3584 MiB, CPU share 0 | 9.84 t/s | 3.5x slower |
| MoE expert cache 3584 MiB, share 0.5 | 3.65 t/s | rejected |
| MoE expert cache 5120 MiB, share 0 | 2.41 t/s | rejected |
| nGpuLayers below 99 (explicit layer split) | slower at every tested value | `--n-cpu-moe` is the right lever |
| 6 threads | 22.5 t/s of 36 possible | 10 threads is better |
| 12 threads | 17-32 t/s | SMT contention |
| `--poll 100` | 13.5 t/s | rejected |
| `--cpu-strict 1` | 20-22 t/s | rejected |
| `-nkvo` (KV in RAM) | 8.9 t/s at 64k | attention traffic over PCIe |
| f16 KV at 64k | 18.5 vs 17.4 t/s, +1.3 GiB | q8_0 is the better trade |
| ubatch 256 | 18.9 t/s at 64k | no gain over 512 |

## Socket-free cross-checks (`llama-bench`)

| Config | tg128 t/s |
|---|---:|
| nCpuMoe 30, 10 threads, q8_0 KV | 19.9-21.8 |
| nCpuMoe 30, `--load-mode none` | 22.1 |
| nCpuMoe 41 (all experts on CPU) | 15.0-17.4 |
| -ngl 0 (everything on CPU) | 7.8 |
| 4 / 6 / 8 / 10 threads at nCpuMoe 30 | 20.8 / 20.7 / 20.4 / 19.9 |

Thread count and clock locking barely move the number: the CPU expert path is latency-bound
around 8-9 GB/s of effective weight streaming, not bandwidth-bound (≈30.5 GB/s measured streaming read).

## Why 70 t/s is not reachable on this hardware

1. Per token the model must read **8 of 256 experts** from every CPU-resident block:
   `41 layers x 8 experts x 3 matrices x 512 x 2048` weights ~= **425 MB per token** with 30
   layers on the CPU, ~530 MB with 38 layers.
2. The measured CPU expert path delivers ~8-9 GB/s, i.e. ~48 ms per token, which is 20 t/s.
   Adding threads does not help (4 threads = 10 threads), so this is per-expert latency and
   Q4_K dequantisation, not DRAM bandwidth.
3. Moving more blocks to the GPU needs ~420 MiB of VRAM per block. With 8 GB total, 64k of
   q8_0 KV, the 248k-vocab output layer and the Windows desktop, at most 10-11 blocks fit.
   The other 30 must stay on the CPU.
4. 70 t/s would need ~14.3 ms per token end to end. That requires at least 15 of the 41 blocks
   on the GPU plus zero CPU fallback, i.e. roughly 5 GB more VRAM than the card has.
5. Every attempt to buy time with speculation (DFlash2) or an expert cache failed on this
   exact machine because both consume the same VRAM/bandwidth the experts already lack.

Conclusion: 70 t/s is not achievable with 8 GB VRAM and DDR4-3200. The honest ceiling is
**~36 t/s** for a short context on an idle desktop and **~33 t/s at 64k**, dropping to
**~17 t/s** while a browser is decoding video on the same GPU.
