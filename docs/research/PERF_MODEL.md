# Performance model: can Ornith-1.5-35B-A3B reach 100 t/s on an RTX 2060 SUPER 8 GB?

Scope: read-only model built from `E:\lolik LLM\core\llama.cpp` at commit
`db7654fe6d7538b54dd2fb055e362281edd88da4`, plus public measurements on the same GPU
class (see `PRIOR_ART.md`). Every input is labelled measured, derived, or estimate.

## 1. Assumptions

### Model (verified from `ornith-ai/Ornith-1.5-35B-A3B/config.json`)

| quantity | value |
|---|---|
| layers | 40 (30 GDN linear attention + 10 full attention) |
| hidden / expert FFN / shared FFN | 2048 / 512 / 512 |
| routed experts / active | 256 / 8 |
| vocab | 248320 |
| Q4_K_M file size | ~20.7 GiB (prior art, byte-counted) |
| params per expert per layer | 3,145,728 |
| bytes per expert at 4.8 bpw | 1.89 MB |
| active expert bytes per token | 604 MB |
| total expert bytes | 19.3 GB |

The 0.60 bytes/param factor is calibrated against the byte-counted 497.4 MB/token for 33
CPU layers in prior art (497.4 MB / 33 / 8 / 3.146M = 0.599 B/param). It is consistent with
Q4_K_M's 4.5-4.8 bpw mix.

### Hardware

| quantity | value | source |
|---|---|---|
| GPU | RTX 2060 SUPER, 8 GB, sm_75, 34 SMs | spec |
| GPU read bandwidth | 391 GB/s measured | prior art |
| PCIe | 3.0 x16, ~10-12 GB/s effective | spec + estimate |
| RAM option A | DDR4-3200 dual, ~30-35 GB/s effective | estimate |
| RAM option B | DDR5-6000 dual, ~51 GB/s achieved on expert stream | prior art |
| CPU | 6 cores (assume Zen3 AVX2) | assumption |

The prior art used a Ryzen 5 9600X (6C/12T, AVX-512) with DDR5-6000. A DDR4-3200 system will
be slower on the CPU-expert path; that is the main hardware uncertainty in this document.

## 2. The model

Per decoded token, the work splits into a GPU part and a host part. In this checkout they
are **serialized** at every CPU/GPU boundary, not overlapped. Prior art measured the
serialization directly on the same GPU: GPU busy 11.84 ms/token, GPU idle 23.28 ms/token,
GPU-busy time inside the CPU expert windows 0.033 ms/token (0.1%). So the additive model is
the correct first-order model:

```
T_token = T_gpu + T_host_experts + T_sync_overhead
T_host_experts = (1 - h) * 604 MB / BW_host_effective
T_gpu          = 11.8 ms  (measured, 7 expert layers resident on GPU)
```

`h` is the expert-cache hit rate. This is the single most important variable, and it is
bounded by VRAM, not by software.

### GPU floor

Measured GPU-busy breakdown from prior art (untraced total 28.5 ms, traced 35.12 ms):

| component | ms/token |
|---|---:|
| attention (10 full-attention layers) | 1.46 |
| GDN linear-attention layers (30) | 5.59 |
| routed experts already on GPU (7 layers) | 0.61 |
| shared expert (40 layers) | 0.85 |
| router + top-k + combine (40 layers) | 0.70 |
| MoE glue (quantize/sigmoid/mul/add) | 0.48 |
| lm_head (248320-wide) + sampling | 1.78 |
| **GPU busy total** | **11.84** |

This sets a hard ceiling **independent of memory capacity**: even with every expert resident
and zero CPU work, 1 / 11.84 ms = **84.5 t/s**. Before any memory argument, 100 t/s is
already above the measured device-time floor for this model on this GPU. The only escape is
faster kernels (the same project's GDN fusions bought ~1.2 t/s and the Q6_K/Q8_0 repack
~1.2 t/s), not more bandwidth.

### Host floor

`604 MB / BW`:

| effective host BW | T_host at h=0 | t/s ceiling (host only) |
|---:|---:|---:|
| 30 GB/s (DDR4-3200, conservative) | 20.1 ms | 49.7 |
| 35 GB/s (DDR4-3200, optimistic) | 17.3 ms | 57.9 |
| 40 GB/s | 15.1 ms | 66.2 |
| 51 GB/s (DDR5-6000, measured) | 11.8 ms | 84.4 |
| 60 GB/s | 10.1 ms | 99.3 |

Note that 100 t/s requires the host to stream 604 MB in under 10 ms, i.e. **60+ GB/s
effective**, with zero cache, zero GPU time, and zero overhead. On DDR4-3200 hardware this
is not a tuning problem; it is a physics problem.

## 3. Combined estimates

Additive model, `T = T_host(h) + 11.8 ms + 2 ms` (the 2 ms covers sampling, graph splits and
sync tails; measured overhead in prior art was ~6.6 ms, so 2 ms is optimistic).

| scenario | h | host ms (35 GB/s) | total ms | t/s |
|---|---:|---:|---:|---:|
| all experts on CPU, DDR4 | 0% | 17.3 | 31.1 | 32 |
| 33/40 layers CPU, DDR4 | 0% | 14.3 | 28.1 | 36 |
| 33/40 layers CPU, DDR5 (measured 49.86) | 0% | 9.6 | 23.4 | 43 [model underestimates; measured 49.9] |
| + 5 GB cache, DDR4 | 30% | 12.1 | 25.9 | 39 |
| + 5 GB cache, DDR4 | 40% | 10.4 | 24.2 | 41 |
| + 5 GB cache, DDR5 | 40% | 7.1 | 20.9 | 48 |
| + 5 GB cache, DDR5, tuned cpu-share | 45% | 6.5 | 20.3 | 49 |
| absolute floor, all resident | 100% | 0 | 11.8 | 85 |
| floor + kernel gains | 100% | 0 | 10.5 | 95 |

The DDR5 rows are deliberately conservative: the measured 49.86 t/s used a stock-ish binary
at `-ncmoe 33` with no expert cache. A 5 GB cache cannot be added for free, because that VRAM
is currently holding 7 expert layers; the two configurations compete for the same 8 GB. In
practice you either keep whole layers resident (simple, no copy overhead) or replace some of
them with a finer-grained cache (more coverage per byte, but copy and lookup overhead). The
expected net gain over `-ncmoe 33` is small on 8 GB.

### Why the table is not pessimistic

BELLS, a fork with a per-layer expert slot cache, publishes 36.3 t/s on a **6 GB** RTX 2060
for the same model class, and 60.9 t/s on a 12 GB RTX 3060. The delta between 6 GB and 12 GB
is exactly the cache-capacity effect modeled above. A 2060 SUPER 8 GB sits between them,
consistent with a 40-50 t/s expectation on DDR4 and 50-60 t/s on fast DDR5.

## 4. Knobs that move the bound (Q4)

Defaults read from the source:

| knob | default | source | effect on this workload |
|---|---|---|---|
| `-t/--threads` | `-1` -> `hardware_concurrency()` | `common/arg.cpp:1508-1516` | set to **physical** cores (6). SMT contention was the single biggest measured win (35.06 -> 47.19) |
| `--poll` | 50 | `common/common.h:79` | `--poll 0` measured best on Windows; removes futex wake-up tax |
| `-b/--batch-size` | 2048 | `common/common.h:480` | prefill only; leave alone for decode |
| `-ub/--ubatch-size` | 512 | `common/common.h:481` | lower it only to cut peak compute VRAM |
| `-fa/--flash-attn` | auto | `common/common.h:528` | keep on; required for quantized V (`src/llama-context.cpp:4582-4591`) |
| `-ctk/-ctv` | F16 | `common/common.h:617-618` | `q8_0` halves KV and is natively supported on sm_75; other quants may be converted to F16 for tile/MMA kernels (`ggml/src/ggml-cuda/fattn.cu:627-642`, `901-917`) |
| `-nkvo/--no-kv-offload` | off (KV on GPU) | `common/arg.cpp:2409-2416` | keep KV on GPU |
| `-lm/--load-mode` | auto (mmap) | `common/arg.cpp:2678-2682` | `none`/`mlock` pins host experts, enabling faster DMA; also avoids page-cache trimming. Costs RAM |
| `-ngl` | 0 | `common/arg.cpp` | set 99; attention on GPU is a large win |
| `-cmoe` / `-ncmoe N` | off | `common/arg.cpp:2746-2762` | the main capacity knob |
| `--moe-cache-mib` | 0 | `common/arg.cpp:2763-2772` | enables the upstream expert cache |
| `--moe-cache-cpu-share` | 0.0 | `common/arg.cpp:2773-2783` | on PCIe 3.0, raise toward 0.9; uploading is slower than CPU compute |
| `--no-host` | off | `common/arg.cpp:2426-2430` | disables the host buffer, which also disables pinned experts |

### Flash attention on sm_75

`ggml/src/ggml-cuda/fattn.cu:627-642` lists the K/V types with native vector-kernel
support: F32, F16, BF16, Q4_0, Q4_1, Q5_0, Q5_1, Q8_0, F8_E4M3. Tile and MMA kernels require
F16 and convert other types (`fattn.cu:901-917`). On Turing this means:

- `-ctk f16 -ctv f16`: fastest path, no conversion.
- `-ctk q8_0 -ctv q8_0`: supported; saves KV VRAM, may pay a conversion/dequant cost
  depending on which kernel is selected.
- `-ctv q4_*`: supported by the vec kernel, but not by the tile/MMA kernels, so it can fall
  back to a slower path.

For an 8 GB card the KV cache at 8k-16k context is only a few hundred MB, so KV quantization
buys little cache room relative to the 19.3 GB expert problem. Prefer F16 and spend the
effort on expert placement.

## 5. Answer to the 100 t/s question

**No. 100 t/s is not reachable on this hardware with this model in this checkout.**

Three independent reasons, in order of strength:

1. **Device-time floor.** Measured GPU-busy time is 11.84 ms/token, i.e. 84.5 t/s even with
   infinite VRAM and zero host work. 100 t/s would require a 15% kernel improvement on top
   of full residency. The published kernel work on this exact GPU recovered ~2.4 t/s total.
2. **Capacity.** 19.3 GB of expert weights cannot fit in 8 GB. The best achievable cache is
   ~5.2 GB, covering ~27% of the 10240 (layer, expert) pairs uniformly, with a plausible
   30-45% hit rate after skew. That leaves 330-420 MB/token of host traffic.
3. **Serialization.** The host expert window and the GPU window do not overlap in the
   measured configuration (0.1% overlap). Even at a 45% hit rate, the additive model gives
   ~20 ms/token, i.e. ~50 t/s on DDR5 and ~40 t/s on DDR4.

Realistic target: **40-55 t/s single-stream**, with 55-60 as an optimistic tuned result on
fast DDR5 and a 5+ GB cache. The public record on the exact GPU is **49.86 t/s**; nothing
reviewed reports 100.

100 t/s would become plausible only with a different operating point:

- a 24 GB GPU (experts resident, ~11.8 ms -> 85 t/s, plus kernel work), or
- a smaller model (9B dense at Q4 fits and is compute-light), or
- aggregate throughput with several concurrent sequences (the GPU part amortizes, but MoE
  expert traffic per token does not drop much: a 4-token batch touches 29.1 experts vs 8,
  i.e. 0.91x bytes per token, so aggregate gain is ~10%, not 2.5x), or
- a 2x faster memory system plus 20% faster kernels, which is a different machine.

## 6. Measurement plan (to replace estimates with numbers)

1. `llama-bench -m model.gguf -ngl 99 -ncmoe N -p 512 -n 128 -r 3 -t 6 --poll 0` for
   N in {27, 30, 33, 36, 40}. Find the VRAM cliff on this card (watch for the silent VMM
   spill signature: ~20 t/s and no error).
2. Repeat with `--moe-cache-mib {3584,4608,5120}` and `--moe-cache-cpu-share {0,0.8,0.95}`.
3. Log `draft_n`/`draft_n_accepted` only if speculation is enabled; otherwise log the
   expert-cache hit/miss counters via `LLAMA_MOE_CACHE_TRACE` and derive `h`.
4. Use `-lm none` for a second pass; on Windows also compare resident-set size and hard
   faults to detect page-cache trimming.
5. Report t/s at fixed 128-token greedy generations, interleaved A/B, median of >=5 runs.
   Sequential runs drift by >1 t/s on this class of machine.

## 7. Actionable next steps

1. Establish the baseline curve (`-ncmoe` sweep) before changing anything. The cliff on
   8 GB is expected near `-ncmoe 30-33`; the 2060 SUPER has slightly more headroom than the
   2060 6 GB in prior art.
2. Apply the two free wins first: `-t <physical cores>` and `--poll 0`.
3. Add `--moe-cache-mib` only after the layer split is fixed, and tune
   `--moe-cache-cpu-share` on PCIe 3.0. Expect single-digit percent, not 2x.
4. Drop the 100 t/s target. Set the engineering target to 50 t/s single-stream on DDR4
   (best documented 49.86 on DDR5), and to 60 t/s only if the machine has DDR5-6000.
5. If 100 t/s is a hard requirement, change the hardware or the model. No combination of
   flags in this checkout closes a 2x gap that is set by VRAM capacity and device time.
