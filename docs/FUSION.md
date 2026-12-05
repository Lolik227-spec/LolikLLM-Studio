# Lolik Fusion Engine — design and first-principles budget

This document fixes the numbers the controller is allowed to rely on, so that every later claim can be
checked against measurement. All figures are for this machine and this model unless stated otherwise.

## 1. Model traffic per generated token (no speculation)

Ornith-1.5-35B-A3B, Q4_K_M (21.86 GB):

| Component | Params touched / token | Bytes @Q4_K_M | Location |
|---|---|---|---|
| 40 × 8 routed experts (of 256) | 40 × 8 × 3.15 M = 1.01 B | ≈ 566 MB | CPU RAM |
| 40 × shared expert (512-wide) | 40 × 3.15 M = 126 M | ≈ 71 MB | GPU |
| attention (10 full + 30 GDN) | ≈ 1.0 B total weights | ≈ 0.6 GB **once** | GPU |
| lm_head (248 320 × 2048) | 508 M | ≈ 417 MB | GPU |
| embeddings | one row | ≈ 0 | GPU |

Decode is therefore dominated by **~637 MB of expert weights streamed from DDR4 per token**.
DDR4-3200 dual channel delivers ≈ 40 GB/s in practice.

```
tps_ceiling_RAM  = 40 GB/s / 0.637 GB = 63 t/s      (if CPU were infinitely fast)
```

CPU side: 320 expert GEMVs per token = 2.0 GFLOP (plus 0.25 GFLOP shared).
Zen 3, 6 cores × 16 FLOP/cycle × 3.6 GHz = 345 GFLOPS peak; Q4_K dequantised dot products reach
roughly 40–55 % of peak ⇒ 138–190 GFLOPS ⇒ **11–15 ms → 67–91 t/s compute ceiling**.

Xeons are not infinite either: memory latency and the gather/scatter nature of `mul_mat_id` cost
30–50 %. Empirically we expect **25–40 t/s** for plain decode. That is the honest baseline to beat.

PCIe 3.0 x16 ≈ 10 GB/s effective. Copying an expert to VRAM to compute it there costs 1.8 MB / 10 GB/s
= 180 µs, while reading it from RAM costs 45 µs. **A one-shot VRAM copy of an expert is a net loss**;
it only pays off if the same expert is reused many times afterwards (see §2).

## 2. Why speculation changes the arithmetic

`ggml_mul_mat_id` groups the routed experts of a *batch* and reads each selected expert weight **once**
for all tokens in the batch. With a verification block of `k` drafted tokens, the target reads

```
bytes(k) ≈ 0.637 GB × (1 + overlap_penalty),   overlap_penalty ≈ 0.15 … 0.35 for k = 4 … 8
```

instead of `k × 0.637 GB`. Time per step grows only by the extra GPU work and the draft forward, so

```
speedup ≈ accepted_tokens_per_step / (1 + draft_cost + verify_overhead)
```

For a block of 8 with a 55 % acceptance at position 1 decaying to ~20 % at position 8, the expected
accepted length is ≈ 3.0 tokens. If one step costs 1.25× a plain token, that is **2.4× throughput**,
i.e. 60–90 t/s on code-heavy answers. 100 t/s is reachable only when acceptance stays high across the
whole block (repetitive code), or with a larger effective block.

Consequences for the scheduler:

- Speculation must be enabled/disabled **per request class** (code vs prose), not globally.
- The block length must adapt to measured acceptance (see §3).
- A VRAM expert cache becomes *worth it* under speculation, because each expert fetch is amortised over
  `k` tokens instead of one (§4).

## 3. Adaptive block controller

For each generation keep a window (32 verification steps) of:

- `a_i` = accepted tokens at step *i* (from `common_speculative` stats),
- `t_draft`, `t_verify`, `t_plain` (measured with CUDA events / monotonic clock).

Controller (hysteresis, no oscillation):

```
gain(n) = E[accepted | n] / (t_draft(n) + t_verify(n) + ε)   vs   1 / t_plain
n <- clamp(n + 1)  if gain(n+1) > 1.10 × gain(n)
n <- clamp(n - 1)  if gain(n)   < 0.95 × gain(n-1)
spec off           if gain(n_max) < 1.05 for 3 consecutive windows
```

Ramp-up fast, ramp-down fast, disable on regression. Defaults: n ∈ [2, 8] for DFlash2 (its trained
block size caps the value), 0 draft models required beyond the one DFlash2 file.

## 4. Expert cache: when it pays

VRAM budget after attention + lm_head + KV + draft ≈ 3.5–5 GB, i.e. 7–10 layers of the 40 expert
layers (0.55 GB each with shared). Without speculation, the cache saves RAM traffic but the alternative
(streaming from RAM) is already faster than PCIe — so **caching only helps if the expert stays resident
for many tokens**. Under 8-token speculation an expert fetched once serves the whole block, and hot
experts recur block after block:

```
savings ≈ hit_rate × 0.637 GB / token-step
```

Only a *residency* cache (LFU by layer, then LRU within layer) is worth implementing. Per-expert
placement inside a fused `ffn_*_exps` tensor is not expressible with llama.cpp's buffer overrides, so
phase 1 places whole layer expert sets (`--n-cpu-moe`), phase 2 (experimental) would need repacking.

## 5. What we will not do

- No claim that copying experts to VRAM per token helps (it does not, see §1).
- No change to router output: the model's chosen experts are always the executed ones. Caching only
  changes *where bytes live*, never *which expert runs*.
- No BF16/FP8/NVFP4 paths (unsupported on SM 7.5); Q4_K/Q8_0/f16 only.
- No synthetic token counts: draft tokens count only after target verification.

## 6. Measurement protocol

`scripts/probe.ps1` starts one server, waits for `/health`, runs `benchmarks/bench.mjs` on the fixed
prompts (temperature 0, 96 tokens), records `timings` from llama-server, then kills it. Every row is
appended to `results/probe.jsonl`. Fusion features are evaluated as A/B against the row above.
