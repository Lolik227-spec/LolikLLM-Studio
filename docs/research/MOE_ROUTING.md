# MoE routing and expert placement in this llama.cpp checkout

Scope: read-only study of `E:\lolik LLM\core\llama.cpp` at commit
`db7654fe6d7538b54dd2fb055e362281edd88da4` ("model : apply control vectors in qwen4exp
(#33786)"). Target model: Ornith-1.5-35B-A3B Q4_K_M on an RTX 2060 SUPER 8 GB.

All numbers below are either taken from the source with file:line references or marked
**[estimate]**. The model geometry used throughout comes from the public
`ornith-ai/Ornith-1.5-35B-A3B/config.json` (verified by fetching it, not assumed):

| field | value |
|---|---|
| layers | 40 (30 linear-attention/GDN + 10 full attention) |
| hidden | 2048 |
| experts | 256 routed, top-8 per token, plus 1 shared expert |
| expert FFN | 512 |
| vocab | 248320 |

## 1. Where routing happens

`build_moe_ffn()` is `src/llama-graph.cpp:2367-2788`. The sequence is the standard
llama.cpp MoE block:

1. router logits: `ffn_gate_inp` matmul over the flattened token rows;
2. softmax (or sigmoid, model dependent) and top-k selection, producing `ids` and `probs`;
3. `ggml_mul_mat_id` for each of the expert matrices;
4. weighted sum of the per-expert outputs;
5. shared-expert FFN added to the routed result.

Two details matter for placement:

- The gate and up matrices are fused for this architecture family:
  `src/llama-graph.cpp:2612-2626` builds one `gate_up` matmul instead of two,
  and `src/llama-model.cpp:4213` creates the fused tensor. So the per-expert weight
  set is 2 tensors, not 3.
- The upstream expert cache hooks into the same function at
  `src/llama-graph.cpp:2594-2596` (slot-map lookup) and replaces the host expert
  tensors with device views. Routing itself is unchanged.

## 2. Placement knobs and their real granularity

| flag | implementation | granularity |
|---|---|---|
| `-cmoe` / `--cpu-moe` | `common/arg.cpp:2746-2752` pushes `llm_ffn_exps_cpu_override()` | all expert tensors of all layers |
| `-ncmoe N` / `--n-cpu-moe N` | `common/arg.cpp:2753-2762` calls `llm_add_n_cpu_ffn_overrides()` | first N layers |
| `-ot PATTERN=BUFT` | `common/arg.cpp:2740-2745` | any tensor whose full name matches the regex |
| `--moe-cache-mib N` | `common/arg.cpp:2763-2772` | size of a GPU cache over CPU-resident experts |
| `--moe-cache-cpu-share F` | `common/arg.cpp:2773-2783` | share of cache misses computed on CPU |

The regex is defined once:

```c
// common/common.h:1296
const char * const LLM_FFN_EXPS_REGEX = "\\.ffn_(up|down|gate|gate_up)_(ch|)exps";
```

`-cmoe` is therefore exactly:

```c
// common/common.h:1304-1306
return { LLM_FFN_EXPS_REGEX, ggml_backend_cpu_buffer_type() };
```

`-ncmoe N` emits one anchored pattern per layer (`blk\.<i>...`, `common/common.h:1300-1302`,
`1308-1315`). `-ot` is matched with `std::regex_search` against the whole tensor name in
`src/llama-model-loader.cpp:1369-1448`; when a CPU override is selected the loader also
reselects among CPU extra buffer types, and it warns if mmap is on
(`src/llama-model-loader.cpp:1394-1405`).

**Hard limit: there is no per-expert or per-slice assignment.** Expert weights are single
3D tensors:

```c
// src/models/qwen35moe.cpp:105-106
layer.ffn_down_exps = create_tensor(tn(LLM_TENSOR_FFN_DOWN_EXPS, "weight", il), { n_ff_exp, n_embd, n_expert }, flags);
create_tensor_gate_up_exps(layer, il, n_embd, n_ff_exp, n_expert, flags);
```

A tensor is allocated into one backend buffer as a whole. `GGML_BACKEND_SPLIT_AXIS_*`
(`ggml/include/ggml-backend.h:408-418`) can split a tensor across devices, but that is the
multi-GPU tensor-parallel path, not a CPU/GPU mix for one tensor. Any "put the 32 hottest
experts of every layer on the GPU" scheme must copy slices at runtime; it cannot be expressed
with `-ot`.

## 3. `ggml_mul_mat_id` semantics

Signature and shape checks: `ggml/src/ggml.c:3461-3524`. With `as` the expert selector tensor
of shape `[n_expert_used, n_tokens]` (or 3D with sequences), `src0` is the stacked expert
weight `[n_embd, n_ff, n_expert]`, and `src1` is the activation `[n_embd, n_tokens]`, the
result is `[n_ff, n_expert_used, n_tokens]`. That is the key fact for cost models: the output
keeps one row block per *selected* expert per token, so the op computes exactly
`n_tokens * n_expert_used` small GEMMs, not one dense GEMM over 256 experts.

### CPU path

`ggml/src/ggml-cpu/ggml-cpu.c:1693-1889`:

- counts how many token rows select each expert (`matrix_row_counts`);
- groups rows by expert, so each expert's weight is touched once per group;
- for a group it runs `vec_dot` over the selected rows.

There is a second, tiled path used when `n_tokens >= 8`:
`ggml/src/ggml-cpu/tiled/tiled.cpp:1202-1205` (`rows >= 8` gate) with
`TILED_TILE_ROWS = 256` and `TILED_TILE_K = 256` (`tiled.cpp:877-891`). Tiling lets the
weights of one expert stay in cache across up to 256 rows. It does **not** merge different
experts, and it does not help when the token rows select disjoint experts.

Consequence for speculative decoding on CPU: a verification batch is only useful if many
rows land on the *same* expert. With 256 experts, top-8, and a 16-token batch, the expected
number of distinct experts per layer is

```
256 * (1 - (1 - 8/256)^16) = 101.9
```

versus 8 for a single token. That is 12.7x the weight bytes for at most 16 tokens, i.e. at
best 0.79x bytes per token, and worse than 1x for any acceptance rate below ~12.7 tokens per
verify. This is the exact mechanism behind the measured 0.47x-0.61x MTP slowdown on an 8 GB
split documented in prior art (see `PRIOR_ART.md`, section 1).

### CUDA path

`ggml/src/ggml-cuda/ggml-cuda.cu:2334-2394` dispatches `GGML_OP_MUL_MAT_ID` to the
specialized `mmid`/`mmvq` kernels. `ggml/src/ggml-cuda/mmid.cu` maps the `ids` tensor to
expert blocks on the device. When the expert weights live in host memory, this is the point
where a missing expert becomes a host-to-device copy; the upstream cache intercepts before
this, at graph build time.

CUDA graph capture is disabled or split when the expert id tensor is host-resident or
changes (`ggml/src/ggml-cuda/ggml-cuda.cu:2298`, `2357`, `3102-3130`). With `-cmoe` the
token loop is split into many graph segments; the reviewed prior art counted ~34 segments
per token and 259 sync points/token (`PRIOR_ART.md`, section 1).

## 4. Upstream adaptive GPU expert cache (already in this tree)

This is the single most important finding: Q6 is not greenfield. `src/llama-moe-cache.cpp`
and `.h` implement a GPU cache for experts that were placed on the CPU by `-cmoe`/`-ncmoe`.
Documentation: `docs/moe-cache.md`.

Design, from the source:

- One cache **group** per device + identical expert tensor layout; layers in a group share
  the slot bank and the LRU (`src/llama-moe-cache.cpp:341-353`).
- A slot holds exactly one expert (one layer, one expert index). `key = il*n_expert + e`
  (`src/llama-moe-cache.cpp:112-115`), and `slot_map[il][e]` is an I32 host tensor
  (`src/llama-moe-cache.cpp:355-365`).
- ClassLRU with 8 frequency classes and a CRF half-life of 128 tokens
  (`src/llama-moe-cache.cpp:22-29`, `54-82`). The victim is the least-recently-used slot
  among classes, scored by `age / 2^class` (`src/llama-moe-cache.cpp:144-177`). CRF survives
  eviction, so a hot expert that was evicted is re-admitted quickly.
- Small batches (decode, speculative verification up to 32 tokens, `max_batch = 32` at
  `src/llama-moe-cache.cpp:381`) use the slot map; large batches copy the needed experts
  (`stats_copy`, `src/llama-moe-cache.cpp:374-387`).
- `--moe-cache-cpu-share F` lets the CPU compute a deterministic fraction of misses from
  the host copy instead of uploading them (`src/llama-moe-cache.cpp:399-401`, and
  `plan()` at `184-260`). This is the knob that matters on PCIe 3.0: the host read is
  often faster than the upload.
- Host experts are only pinned (and therefore fast to DMA) with `-lm none`, `-lm mlock`
  or `-lm dio`; with the default mmap they are not pinned (`docs/moe-cache.md:10`).
- `scripts/moe-cache-tune.py` sweeps 2 sizes x shares {0, 0.5, 0.95} and fits upload/CPU
  speeds (`docs/moe-cache.md:12-26`).

There is no per-expert profiling input. Placement is purely online (CRF), so it adapts to
the workload without a trace file. This is a deliberate difference from the profile-based
forks in `PRIOR_ART.md`.

## 5. Capacity and hit-rate math for 8 GB

Per-expert size at Q4_K_M. Parameter counts per expert per layer:

```
gate_up: 2048 * (2*512) = 2,097,152
down:      512 * 2048    = 1,048,576
total                      3,145,728 params
```

Effective bytes/param for this quant is ~0.60 (4.8 bpw), calibrated against the byte-counted
497.4 MB / 33 layers / 8 experts in prior art. So:

```
1 expert            = 1.89 MB
1 layer (256)       = 483 MB
all 40 layers       = 19.3 GB
active per token    = 8 * 40 * 3.146M * 0.60 = 604 MB
```

VRAM budget on a 2060 SUPER 8 GB with a display attached, an 8k-16k context, and all
non-expert weights on GPU **[estimate]**:

```
usable total                 8.0 GB
desktop / driver overhead    0.6 GB
token embd + output + norms  1.2 GB
KV + recurrent state         0.4-0.8 GB
compute buffers              0.3 GB
----------------------------------------
expert cache                 5.1-5.5 GB
```

At 1.89 MB/slot that is **2700-2900 slots**. The cache competes over
`40 * 256 = 10240` (layer, expert) pairs, so uniform coverage is 26-28%. Routing is skewed,
so the realized hit rate will be higher; the ClassLRU/CRF design exists precisely to exploit
that skew. A defensible planning range is **30-45% hit rate** **[estimate]**, with 45% being
the optimistic end and unmeasured on this exact model.

Traffic consequence:

| hit rate | host expert bytes/token | time at 35 GB/s | time at 50 GB/s |
|---:|---:|---:|---:|
| 0% | 604 MB | 17.3 ms | 12.1 ms |
| 30% | 423 MB | 12.1 ms | 8.5 ms |
| 40% | 362 MB | 10.3 ms | 7.2 ms |
| 50% | 302 MB | 8.6 ms | 6.0 ms |

Those are pure bandwidth floors for the CPU-computed share. They exclude attention, router,
shared expert, sampling, and synchronization. Section 4 of `PERF_MODEL.md` combines them
with measured overheads.

## 6. Why "just split experts per layer" does not exist natively

The recurring proposal is to keep, say, the top 64 of 256 experts of every layer in VRAM and
route the rest to CPU. Implementing that as a placement change requires:

1. splitting the 3D expert tensor into per-expert 2D views at load time;
2. a graph that can dispatch one `mul_mat_id` to two backends and sum the partial results;
3. correct handling of quantized block boundaries (a Q4_K super-block cannot be split
   mid-block; per-expert slicing is block aligned, so this is feasible);
4. synchronization between the two paths.

Upstream chooses a different, simpler design: all experts stay in host memory, and a
whole-expert copy cache plus optional CPU compute covers the hot set. This avoids graph
surgery and keeps output bit-identical. The BELLS fork in `PRIOR_ART.md` does the same thing
with per-layer slots. No reviewed project implements true per-expert placement without a
copy.

## 7. Actionable next steps

1. Measure the actual hit rate before writing any code:
   `llama-server ... -cmoe --moe-cache-mib 5120 --moe-cache-cpu-share 0.9` with
   `LLAMA_MOE_CACHE_TRACE=1` (trace hook at `src/llama-moe-cache.cpp:403-404`) on a
   representative 2k-token generation. Compute hit rate per layer from the trace.
2. Sweep cache size 3.5/4.5/5.5 GB and cpu-share 0.5/0.8/0.95 with the upstream tuning
   script (`docs/moe-cache.md:17-22`); record t/s and VRAM headroom. Do not trust the
   default share of 0 on PCIe 3.0.
3. Verify the PCIe link generation with `nvidia-smi -q` before choosing cpu-share. A
   2060 SUPER at PCIe 3.0 x16 has ~10-12 GB/s effective; upload of 400 MB/token costs
   33-40 ms, so share 0 is almost certainly wrong here.
4. Only if measured hit rate is below ~25% at 5.5 GB, consider a profile-guided placement
   (the pin24 approach) as an experiment. It changes policy, not the copy mechanism.
5. Re-run the same sweep with `-lm none` to test pinned host experts, and compare against
   the mmap default. On Windows, private committed memory also avoids page-cache trimming
   (documented failure mode in prior art: 18-24 t/s with 260k faults/s).
6. Do not pursue per-expert static placement in this checkout; the loader granularity makes
   it a fork-sized change. The copy-cache path already captures most of the benefit.
