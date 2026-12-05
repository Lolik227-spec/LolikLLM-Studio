# Ornith-1.5-9B Q4_K_M on an RTX 2060 SUPER 8 GB: Turbo plan

Read-only analysis of `core/llama.cpp` as pinned in this repo. Nothing was built, no server was
started, no benchmark was run, and no source file was modified. Every number below is either read
from the model files, derived from source, or marked as an estimate.

Citations are `file:line` against the tree in `E:\lolik LLM\core\llama.cpp`.

---

## 0. Status and method

- Target: `models/ornith9b/Ornith-1.5-9B-Q4_K_M.gguf`, 5,910,782,848 bytes.
- Draft: `models/dflash9b/Ornith-1.5-9B-DFlash-Q4_K_M.gguf`, 765,960,448 bytes.
- Metadata and per-tensor byte counts were dumped from the GGUF headers (index + tensor table only,
  no weights loaded). Sum of tensor data: 5,899,814,912 B for the target, 755,013,632 B for the
  draft.
- Kernel behaviour is derived from the actual build configuration in `core/build/CMakeCache.txt`:
  `CMAKE_CUDA_ARCHITECTURES=75`, `GGML_CUDA=ON`, `GGML_CUDA_GRAPHS=ON`, `GGML_CUDA_FA=ON`,
  `GGML_CUDA_FA_QUANTS=q4_0-q4_0;q8_0-q8_0;f16-f16;bf16-bf16;f8_e4m3-f8_e4m3`, `Release`,
  `GGML_NATIVE=ON`.
- No build is required for any conclusion here, but a few numbers (compute buffer, acceptance rate)
  can only be measured. They are flagged `estimate` and there is a read-only measurement recipe in
  section 12.

---

## 1. Model facts that drive every number

From the GGUF of the 9B (dense, no expert tensors):

| quantity | value | evidence |
|---|---|---|
| architecture | `qwen35` | `general.architecture` |
| layers | 32 | `qwen35.block_count` |
| full-attention layers | 8, at ids 3,7,11,15,19,23,27,31 | `qwen35.full_attention_interval=4`; tensor dump shows `blk.{3,7,...,31}.attn_q.weight` and `ssm_a` in the other 24 |
| GDN (recurrent) layers | 24 | `qwen35.ssm.*` tensors in 24 layers |
| hidden | 4096 | `qwen35.embedding_length` |
| FFN | 12288 | `qwen35.feed_forward_length` |
| heads / KV heads | 16 / 4 | `qwen35.attention.head_count(_kv)` |
| key/value length | 256 / 256 | `qwen35.attention.key_length`, `.value_length` |
| vocab | 248320 | `qwen35.vocab_size` |
| context training | 262144 | `qwen35.context_length` |
| SSM geometry | d_conv 4, d_state 128, n_group 16, dt_rank 32, d_inner 4096 | `qwen35.ssm.*` |
| weights (tensor data) | 5,899,814,912 B = 5.4946 GiB = 5626.5 MiB | sum of tensor byte sizes |
| experts | 0 | no `ffn_*_exps` tensors |

Largest single tensors: `output.weight` Q6_K 834,355,200 B; `token_embd.weight` Q4_K 572,129,280 B;
`ffn_down.weight` Q6_K 1,113,587,712 B across 32 layers.

The layer split is the single most important fact for memory: only 8 of 32 layers own a KV cache,
and 24 layers own a fixed-size recurrent state instead. This is why the 9B can run at all on 8 GB.

---

## 2. VRAM ledger

### 2.1 KV cache per token

Per full-attention layer: 4 KV heads x 256 values x (K+V) = 2048 values. Eight layers: 16,384
values per token.

| KV type | bytes/value | bytes/token | KiB/token | 32k | 64k | 128k | 262144 |
|---|---|---|---|---|---|---|---|
| f16 | 2.0 | 32,768 | 32 | 1024 MiB | 2048 | 4096 | 8192 MiB |
| q8_0 | 1.0625 | 17,408 | 17 | 544 | 1088 | 2176 | 4352 MiB |
| mixed (K q8_0, V q4_0) | - | 13,312 | 13 | 416 | 832 | 1664 | 3328 MiB |
| q4_0 | 0.5625 | 9,216 | 9 | 288 | 576 | 1152 | 2304 MiB |
| q4_0, 14,336 values/token | 0.5625 | 8,064 | 7.875 | 252 | 504 | 1008 | **2017 MiB (1.97 GiB)** |

The last row is the externally supplied geometry: 14,336 = 7 x 2048 values per token, which
implies 7 full-attention layers. The GGUF tensor table has 8 (`attn_q.weight` in layers
3,7,11,15,19,23,27,31), so the source-derived count is 14% higher. Both are shown: **at 262144,
q4_0 KV is 1.97 GiB under the 14,336 geometry the owner specified, and 2.25 GiB under the
8-layer count in the tensors.** No conclusion in this document depends on which is used, because
262144 is infeasible either way (section 7.3); the tables that follow use the 8-layer count and are
therefore conservative.

### 2.2 Recurrent state (GDN)

Per GDN layer: conv history 24,576 floats + state 524,288 floats = 2,195,456 B. Times 24 layers =
52,690,944 B = 50.25 MiB, allocated once, independent of context length.

With `rs_replay` enabled (see 6.1) the conv history is stored with `n_rs_seq + 1` pending columns,
and the pending k/v/gate/beta of the last ubatch are kept too:

| `n_rs_seq` | recurrent total |
|---|---|
| 0 | 50.25 MiB |
| 3 (about `--spec-draft-n-max 3`) | about 58 MiB |
| 7 | about 64 MiB |
| 15 | about 75 MiB |

The recurrent cache is sized from `n_seq_max` (`src/llama-model.cpp:3523`, `:3544`), so one slot
costs one cell. Budget 50 MiB for every profile here
(draft off means `n_rs_seq = 0`, `common/common.h:418-429`).

### 2.3 Fixed cost and the two budgets

| item | MiB | note |
|---|---|---|
| model weights | 5627 | tensor data, measured |
| CUDA context + driver allocations | 250 | estimate, process-wide |
| recurrent state | 50 | section 2.2, no draft |
| **base** | **5927** | everything except KV and compute |

Two budgets are used below, both applied with the same 97% rule
(`require <= 0.97 * budget`):

- **measured: 7150 MiB free.** This is the real number on this box, printed by the driver before
  load in the repo's earlier logs (`8191 MiB total, 7150 MiB free`). It already excludes the
  desktop and compositor, so no desktop line is subtracted again.
- **nominal: 7782 MiB.** 8191 MiB total minus about 400 MiB of desktop, i.e. the "7.6 GiB" case.
  It is reachable only with an idle desktop; treat it as a ceiling.

Reality sits between the two. The project's measured loads reached 7450-7963 MiB of total dedicated
VRAM (`docs/TURBO_MEASURED.md:20-24`), so 7150 free is a pessimistic snapshot, not a hard wall. The
97% rule is applied to it anyway, because a background agent must survive a desktop that grows;
wherever a measured number exists it is shown next to the model.

### 2.4 Compute buffer (estimate)

The server asks the context for a single output row: `params_base.n_outputs_max =
output_limits.total` (`tools/server/server-context.cpp:1247-1249`), and without a draft
`common_speculative_get_output_limits` returns `total = n_parallel * (1 + n_draft) = 1`
(`common/speculative.cpp:3411-3418`). The 248,320-row logits tensor inside the graph is therefore
about 0.95 MiB, **not** `ub`-sized. This matters: llama-bench and llama-cli leave
`n_outputs_max = n_batch` (`src/llama-context.cpp:319-323`), so their reserve includes `ub`
logits rows and their VRAM numbers overstate the server's.

What the server's compute buffer actually holds, per `src/llama-context.cpp:831, 1058-1063`:

- layer working set, approximately 0.3 MiB per ubatch token (estimate; one layer's live tensors are
  reused across layers by the allocator),
- a base of about 50 MiB for graph edges, positions and small staging,
- flash-attention scratch: when K/V is quantized, prefill converts the whole K and V slices to f16,
  about 4 KiB per context token (2 x 1024 values x 2 B). At 32k that is 128 MiB, at 64k 256 MiB,
  at 128k 512 MiB (`ggml/src/ggml-cuda/fattn-common.cuh:99-110`, section 7.1).

| `-ub` | base + working set | total at 32k | total at 64k | total at 128k |
|---|---|---|---|---|
| 128 | about 88 MiB | 216 | 344 | 600 |
| 256 | about 127 MiB | 255 | 383 | 639 |
| 512 | about 204 MiB | 332 | 460 | 716 |

These are estimates with roughly +/- 20% uncertainty. The server prints the real values at load
("CUDA0 compute buffer size = ... MiB" at `src/llama-context.cpp:907`, and the separate output
buffer at `src/llama-context.cpp:512-514`); read both before trusting a profile.

---

## 3. What the kernels actually do on sm_75

### 3.1 Quantized matmul selection

`ggml_cuda_should_use_mmvq` has no Turing special case, so it falls through to
`ne11 <= MMVQ_MAX_BATCH_SIZE` with `MMVQ_MAX_BATCH_SIZE = 8`
(`ggml/src/ggml-cuda/mmvq.cu:465-467`, `mmvq.cuh:3`). `ggml_cuda_should_use_mmq` returns true for
Turing because `turing_mma_available(cc)` is true (`ggml/src/ggml-cuda/mmq.cu:453-455`,
`common.cuh:392-394`; the build is compiled for arch 75 only, so the "highest compiled arch" check
passes).

Consequences for the 9B:

- decode (1 token): Q4_K/Q6_K weights go through MMVQ, one kernel, no dequant-to-f16 step.
- prefill (`ub > 8`): MMQ int8 tensor-core tiles.
- `lm_head` (Q6_K, batch 1): MMVQ.
- `GGML_CUDA_FORCE_MMQ` and `GGML_CUDA_FORCE_CUBLAS` can override both, but neither is a win here:
  cuBLAS would need an f16 dequant of the weights on every call.

### 3.2 Flash attention

`ggml_cuda_get_best_fattn_kernel` (`ggml/src/ggml-cuda/fattn.cu:644`, selection at `:770-830`):

- `Q->ne[0] == 256` is a supported head size and `can_use_vector_kernel` holds because the PV view
  is padded to 256 tokens (`src/llama-kv-cache.cpp:1404`) so `n_kv % 256 == 0`.
- Turing + quantized K/V + single query gives `BEST_FATTN_KERNEL_VEC`: the vec kernel reads q8_0 or
  q4_0 K/V in place, no conversion (`fattn.cu:803-810`).
- Prefill (`Q->ne[1] > 1`) goes to `BEST_FATTN_KERNEL_MMA_F16`, which in this build handles only
  f16/f16 natively (`fattn.cu:490-503`) and otherwise converts the whole K/V slice to f16 into a
  scratch arena (`fattn-common.cuh:99-110`). At 64k that scratch is 128 MiB for K plus 128 MiB for
  V per attention op, allocated inside the compute buffer.

### 3.3 GDN kernels

`gated-delta-net-mma.cu` is guarded by `AMPERE_MMA_AVAILABLE`
(`ggml/src/ggml-cuda/gated-delta-net-mma.cu:64`) and the launcher falls through when it is
unavailable (`ggml/src/ggml-cuda/gated_delta_net.cu:484-500`). With a sm_75-only build the 24 GDN
layers therefore run the plain SIMT FP32 kernel: no tensor cores. This is the main reason decode on
this model is not proportional to its 9B size.

### 3.4 CUDA graphs

Graphs are compiled in (`GGML_CUDA_GRAPHS=ON`) and enabled for any architecture at or above Volta;
the only node type that disables capture is `GGML_OP_MUL_MAT_ID` when it needs a stream sync
(`ggml/src/ggml-cuda/ggml-cuda.cu:3102-3125`). A dense 9B has no `MUL_MAT_ID` nodes, so decode and
prefill graphs are captured normally. `GGML_CUDA_DISABLE_GRAPHS` turns them off
(`ggml/src/ggml-cuda/graph.cuh:65-69`); do not set it.

---

## 4. Launch profiles

All profiles assume the server binary from `core/build`, one slot, and the app's own free-VRAM
preflight. `-fa on` is required for any quantized V cache (`src/llama-context.cpp:604`, `:4588`).
"Total" below is base 5927 + compute + KV from sections 2.3 and 2.4.

### P0 - maximum safe context, no draft (default recommendation)

```
llama-server.exe -m models/ornith9b/Ornith-1.5-9B-Q4_K_M.gguf
  -ngl 99 -c 32768 -ctk q8_0 -ctv q8_0 -fa on
  -b 2048 -ub 128
  --no-context-shift --ctx-checkpoints 0 --cache-ram 0
  -np 1 --jinja
  --host 127.0.0.1 --port 8085
```

Total about 6687 MiB = 94% of the measured 7150 MiB, 248 MiB under the 97% cap. `--no-context-shift`
is a correctness requirement, not a preference (section 6.3). `--ctx-checkpoints 0` avoids
multi-hundred-MiB host snapshots (section 6.1).

### P1 - longer context with q4_0 KV

```
  -c 65536 -ctk q4_0 -ctv q4_0 -fa on -b 2048 -ub 128
```

Total about 6847 MiB = 96% of the measured budget, 88 MiB under the cap. This is the largest
profile that still passes the 97% rule on a 7150 MiB box. Quality risk is real but bounded: only 8
of 32 layers use KV, but those are the layers where long-range retrieval happens, so q4_0 there is
exactly where it hurts most. Validate with section 7.5 before making it a default.

### P2 - OOM fallback ladder

Apply in order until the server loads and the preflight margin is met:

1. `-ub 128` (already the default here) and `-b 1024`. `-ub` saves only about 40 MiB per 128
   tokens (section 9), so this is a small win.
2. Drop `-c` to the previous power of two (32k -> 24k -> 16k, or 64k -> 48k -> 32k).
3. Switch KV from q8_0 to q4_0 at the same context.
4. `-ctk q8_0 -ctv q4_0`: supported but not compiled (section 7.2); every attention call then
   dequantizes the whole cache to f16. Do not use it as a fallback, it makes the peak worse.
5. `-ngl 30` (move the last two layers' weights and KV to host RAM): slow but bounded. This is the
   only supported way to shrink VRAM per layer (section 8).

Do not use `-nkvo` as a fallback at long context (section 7.4).

### App profile mapping

| profile | ctx | KV | `-b/-ub` | draft | total | rationale |
|---|---|---|---|---|---|---|
| Turbo Fast | 16384 | q8_0 | 2048/256 | off | 6390 | smallest KV, best prefill latency |
| Turbo Balanced | 32768 | q8_0 | 2048/128 | off | 6687 | P0 above |
| Turbo Long | 65536 | q4_0 | 2048/128 | off | 6847 | P1 above, 96% of measured |
| XXL (96k) | 98304 | q4_0 | 1024/128 | off | 7263 | nominal 7.6 GiB budget only; 96.2% of it |

XXL at 128k is a borderline case. The model puts it at 7679 MiB, about 130 MiB over the nominal
3% cap, yet the measured XXL profile (131072, q4_0, draft off) ran at 7450 MiB used with 557 MiB
free (`docs/TURBO_MEASURED.md:23`). Treat 128k as verified but tight: allow it only when the
post-load free VRAM is at least 500 MiB, and keep 96k as the default when the desktop is busy.

Note: the measured history in `docs/TURBO_MEASURED.md:20-21` used the Turbo Fast and Turbo Balanced
names with the draft enabled (n-max 3), which is why those runs sat at 175-229 MiB free. This plan
makes draft-off the default for both names; see 5.4.

---

## 5. DFlash draft: compatible, but it spends the safety margin

### 5.1 What the file is

`dflash` architecture, 6 layers, hidden 4096, FFN 12288, 32 heads / 8 KV heads, head_dim 128,
`block_size 16`, `target_layers [2,6,10,14,18,22,26,30]`, sliding window 4096 on 5 of 6 layers,
vocab 248320 matching the target. No `selector_hidden.weight` exists, so `src/models/dflash.cpp`
selects `VARIANT_DFLASH` (plain block diffusion), not DFlash2. Tensor data 755,013,632 B = 720 MiB.

### 5.2 How the draft cache is actually sized

The draft context gets the target's context length:

```
// the draft context holds as many tokens per sequence as the target context
cparams.n_ctx = llama_n_ctx(ctx_tgt);
```

`common/speculative.cpp:3357-3359`. That sets the size of the dense part of its cache, but the
draft is an iSWA model (`src/models/dflash.cpp:78-84` sets `swa_type = STANDARD` from
`dflash.attention.sliding_window`), so `create_memory` builds a `llama_kv_cache_iswa`
(`src/llama-model.cpp:3578-3607`). The SWA sub-cache is capped, not scaled with the target:

```
uint32_t size_swa = GGML_PAD(std::min(size_base, hparams.n_swa*(unified ? n_seq_max : 1) + n_ubatch), 256);
```

`src/llama-kv-cache-iswa.cpp:69-73`.

For this file (5 SWA layers at 4096, 1 dense layer, 8 KV heads x 128) each layer costs 4096 B per
token at f16. The draft KV is therefore:

| ctx | SWA part (5 layers) | dense part (1 layer) | draft KV f16 | q8_0 | q4_0 |
|---|---|---|---|---|---|
| 4096 | 80 MiB (4096 tok) | 16 MiB | 96 | 51 | 27 |
| 8192 | 85 MiB (4352 tok) | 32 MiB | 117 | 62 | 33 |
| 16384 | 85 MiB | 64 MiB | 149 | 79 | 42 |
| 32768 | 85 MiB | 128 MiB | 213 | 113 | 60 |
| 65536 | 85 MiB | 256 MiB | 341 | 181 | 96 |

Only 1 of 6 layers scales with `-c`; the other 5 stay at about `n_swa + n_ubatch` tokens. This is
much cheaper than the naive "24 KiB/token for the whole draft", but still not cheap enough (5.3-5.4).

`--spec-draft-type-k` / `--spec-draft-type-v` (`common/arg.cpp:4173`, `:4186`) and
`--spec-draft-n-max` (`:4223`) can quantize that KV and shrink the pending state; they do not
change the geometry above.

### 5.3 Verdict table

Fixed target base 5927 MiB (section 2.3). Target compute at `-ub 256` from section 2.4; draft
weights 720 MiB; draft compute estimated at 143 MiB plus the same 4 KiB/token FA scratch. "Best"
means target KV q4_0 and draft KV q4_0 where that fits, otherwise q8_0.

| ctx | target KV | draft KV | total | vs 7150 | vs 3% cap (6935) |
|---|---|---|---|---|---|
| 4096 | 68 (q8_0) | 96 (f16) | 7097 | -53 | fail by 162 |
| 4096 | 36 (q4_0) | 27 (q4_0) | 6996 | -154 | fail by 61 |
| 8192 | 72 (q4_0) | 33 (q4_0) | 7070 | -80 | fail by 135 |
| 16384 | 144 (q4_0) | 42 (q4_0) | 7215 | +65 over | fail by 280 |
| 32768 | 288 (q4_0) | 60 (q4_0) | 7505 | +355 over | fail |
| 65536 | 576 (q4_0) | 96 (q4_0) | 8085 | +935 over | fail |

On this static model no row clears the 3% line, and 32k and 64k are over the 7150 MiB budget
outright.

### 5.4 What the machine actually did

The repo's own measurement record (`docs/TURBO_MEASURED.md:20-24`) is less pessimistic, and it is
the better evidence because it is a real load:

| config | measured used | free | decode |
|---|---|---|---|
| 8192, q8_0, n-max 3 | 7963 MiB | 229 MiB | 73.7 t/s |
| 32768, q8_0, n-max 3 | 7832 MiB | 175 MiB | 73.4 t/s (53.0 without draft) |
| 65536, q8_0, draft off | 7132 MiB | 875 MiB | 53.0 t/s |

The 32k row is the decisive one: a real load, desktop resident, 7832 MiB used and 175 MiB free on
the 8191 MiB card. The static model puts the same configuration at 7930 MiB, so both agree that it
sits at the card's ceiling. The earlier pessimism came from applying the 7150 MiB budget (a
snapshot taken with about 1 GiB of desktop already in use) to a run that had less desktop
resident, not from the draft's cost. **The draft does fit at 8k and 32k.** What it does not do is
leave margin: 175-229 MiB free is 2.1-2.8% of the card, below the 3% guard applied everywhere else
in this document. A desktop that grows by 200 MiB turns that into a WDDM shared-memory spill
(6.7): a 5-10x decode collapse, not an OOM the app can see.

Verdict:

- **8k-32k:** works, measured twice, +38% decode at 32k. It is a legitimate fast profile only if
  the app checks free VRAM after load and the owner accepts under 3% headroom.
- **64k and above:** off. The only measured 64k configuration is draft-off at 7132 MiB; the draft's
  ~900 MiB would put it at the card's edge.
- **This document's profiles (section 4) are draft-off by construction**, because they are built to
  keep the 3% guard. Keep `n_rs_seq = 0`, which also avoids the extra recurrent snapshot memory.

If a 16 GB card is ever in scope, the code path is already correct for this model and 16-64k with
the draft becomes comfortable.

---

## 6. Agentic context and caching

This section is the part that matters for OpenCode-style use: long prompts, short outputs, repeated
tool calls.

### 6.1 Prefix caching with the hybrid GDN model

The server disables cache reuse only through `llama_memory_can_shift`
(`tools/server/server-context.cpp:1452-1462`). For this model the answer is **true**:

- `llama_kv_cache::get_can_shift` returns false only for STEP35 and for models with
  `n_pos_per_embd() > 1` (`src/llama-kv-cache.cpp:1244-1252`). qwen35 is neither.
- `llama_memory_hybrid::get_can_shift` forwards to the attention cache
  (`src/llama-memory-hybrid.cpp:136-139`).

So the prefix path stays enabled and the recurrent state does not block reuse by itself. For hybrid
models the SWA threshold is also zeroed, so reuse is judged against the recurrent state position
(`server-context.cpp:1473-1474`). What it looks like in practice:

- Pure append (same system prompt, chat history plus a new user turn) reuses the whole prefix with
  no re-processing. `server_prompt::get_reuse` returns `n_past = n_prefix` when the memory's
  `pos_min` is below the eval position (`tools/server/server-slot-sched.cpp:13-27`), and
  `llama_memory_hybrid::seq_pos_min` is the maximum of the two caches
  (`src/llama-memory-hybrid.cpp:175-178`). The recurrent state cell sits at the last processed
  token, so an append needs zero rollback.
- Diverging prefix (edited history, re-run with different tool output) cannot be trimmed
  incrementally. `llama_memory_recurrent::seq_rm` only moves the state back within the snapshot
  window `rollback <= cell.rs_max`, where `rs_max` is bounded by `n_rs_seq`
  (`src/llama-memory-recurrent.cpp:245-259`). Outside that window nothing is mutated. With
  `n_rs_seq = 0` (no draft) there is no window at all, so a mismatch forces a full re-prefill. The
  server does exactly that and logs "forcing full prompt re-processing due to lack of cache data"
  (`tools/server/server-context.cpp:4265-4268`).
- Context checkpoints are the only safe way to resume from a diverging prefix. They are created
  when `n_ctx_checkpoints > 0` (`server-context.cpp:1650-1654`, call site `:4565`, implementation
  `:2712-2723`) and a restore loads both caches (`server-context.cpp:4243-4262`). Checkpoints are
  spaced by `checkpoint_min_step`, default 8192 tokens (`common/common.h:664`), so a 32k context
  holds at most 4 of them.

Practical guidance:

- `n_rs_seq` is 0 without a draft (`common/common.h:418-429`), so there is no bounded rollback and
  no `rs_replay` snapshot memory. That is the right configuration here: the draft only fits at 8k
  and 32k by consuming the whole 3% guard (section 5.4).
- Keep `--ctx-checkpoints` small. The default is 32 per slot (`common/common.h:662`), each
  checkpoint serializes the KV of that sequence plus the recurrent state via `state_write`
  (`src/llama-memory-hybrid.cpp:193-196`). At 32k with q8_0 that is more than 500 MiB per
  checkpoint, into the host prompt cache (default budget 8192 MiB, `common/common.h:665`). For an
  agentic workload use `--ctx-checkpoints 0` (or 1) and `--cache-ram 0`; a re-run of a diverging
  prompt then re-prefills, which is cheaper than paging out the model.
- Never enable `--cache-reuse N` for this model. That path removes a stale KV range and shifts
  positions (`tools/server/server-context.cpp:4163-4164`). For the recurrent cache a middle-range
  removal only erases cells whose position falls inside the range (loop at
  `src/llama-memory-recurrent.cpp:274-302`); the single GDN state cell is not recomputed, so the
  state would silently describe a different token sequence. It is opt-in (default 0,
  `common/common.h:659`); keep it that way.

### 6.2 Slot save and restore (`--slot-save-path`, `/slots/{id}?action=save|restore`)

Safe. `llama_state_seq_get/set` go through the memory module, and for a hybrid model
`llama_memory_hybrid::state_write` writes attention first, then recurrent
(`src/llama-memory-hybrid.cpp:193-196`). The recurrent writer serializes:

- the conv history and the SSM state, including the rollback planes
  (`src/llama-memory-recurrent.cpp:995-1035`),
- the pending k/v/gate/beta inputs when `rs_replay` is on ("rs_replay pending inputs travel with
  their cells", `src/llama-memory-recurrent.cpp:1075-1080`),
- the cell metadata including `rs_pend` (`src/llama-memory-recurrent.cpp:970-980`).

A failed restore clears both caches rather than leaving a half-restored hybrid state
(`src/llama-memory-hybrid.cpp:198-206`). So slot files for this model contain the GDN state and are
numerically correct. The file is roughly KV-for-that-sequence plus about 50 MiB of recurrent state,
so 32k/q8_0 slot files are in the 600 MiB range. The app should expose this only if it can afford
those files, and must treat a restore failure as "re-prefill", not as an error.

### 6.3 Context shift is unsafe for this model

`--no-context-shift` must be set by the app. The default is already `ctx_shift = false`
(`common/common.h:600`), and `common.cpp:1460-1463` would disable it anyway if the memory could not
shift; it can, so the flag is the only protection.

Why it is unsafe: shifting removes a middle range of KV and then shifts positions
(`tools/server/server-context.cpp:3793-3812`). For the recurrent cache that call is a no-op on the
state, and `llama_memory_recurrent::seq_add` only moves the cell position ("for Mamba-like or RWKV
models, only the pos needs to be shifted", `src/llama-memory-recurrent.cpp:392-401`). The 24 GDN
layers would then carry a state that summarizes the discarded tokens while claiming a shorter
history. Output after a shift is silently degraded, and there is no cheap way to detect it. Partial
rollback within `n_rs_seq` tokens is the only supported reduction, and here `n_rs_seq = 0`.

Product behaviour to implement: with `--no-context-shift`, generation that reaches the slot limit
stops with `truncated = true` and `stop_type = "limit"` (`tools/server/server-context.cpp:2186-2195`).
A request whose prompt alone exceeds the slot context returns the server error "request (N tokens)
exceeds the available context size" (`server-context.cpp:4080-4087`,
`ERROR_TYPE_EXCEED_CONTEXT_SIZE`). Map both to an explicit overflow error in the app; do not retry
with a shortened prompt.

### 6.4 Dynamic KV allocation

Preallocated only. The cache is a set of tensors of shape `[n_embd_gqa, kv_size, n_stream]` created
in the constructor (`src/llama-kv-cache.cpp:230-237`), and `kv_size` is fixed at context creation
from `n_ctx_seq`. This tree has no defrag/compaction implementation (the only `defrag` string is a
stale comment at `src/llama-kv-cells.h:150`) and no resize API. `--kv-unified` /
`--kv-unified-per-slot` (`common/arg.cpp:1641`, `:1716`) only change how the fixed pool is divided
between slots.

Practical levers, in order of value:

1. KV type: q8_0 -> q4_0 halves the pool (section 7).
2. Context variant per mode (16k / 32k / 64k) with a process restart, since the pool cannot shrink.
3. `--kv-unified` with more than one slot only if the agent truly runs parallel requests.
4. Recurrent state is not a lever: it is 50 MiB regardless of context.

### 6.5 Long-prefill behaviour

Prefill on this GPU is compute-bound, not bandwidth-bound:

- weights 5.9 GB re-read per ubatch; at ub 512 that is 11.5 MB per token, about 29 us/token at
  391 GB/s;
- compute is 2 x 8.9e9 = 17.8 GFLOP/token, roughly 1.2 ms/token at an achievable 15 TFLOPS on
  sm_75 with MMQ int8 tiles.

So the weight stream is about 40x cheaper than the math. Consequences:

- `-ub` barely affects prefill throughput above 128: with 34 SMs, MMQ tiles are already saturated at
  about 128 rows. Expect roughly 90% of peak at `-ub 128` and about 97% at `-ub 256` compared with
  `-ub 512`.
- Attention cost grows with context and is the main long-prompt tax: 8 layers x 2 x ctx x 4096 MACs
  per token, i.e. 1.1 GFLOP/token at 8k, 4.3 at 32k, 8.6 at 64k. At 64k attention adds about half
  of the 17.8 GFLOP/token above, which is why 64k prefill feels disproportionately slower.
- `-b` only controls how many tokens the server submits per `llama_decode` call; it is chunked into
  `-ub` anyway. 2048 is a good value: fewer calls, still responsive cancellation.
- Keep `--flash-attn on`. Without it, quantized V is rejected outright
  (`src/llama-context.cpp:604`, `:4588`) and attention becomes quadratic in memory as well as time.
- Loading: `--load-mode none` (no mmap) is the right choice when all weights go to VRAM. With mmap,
  file-backed pages compete with the KV pool in RAM and the loader warns about tensor overrides with
  mmap enabled. `--no-mmap` is the older spelling of the same idea.
- `--cont-batching` is irrelevant with one slot; leave it on if the app may open a second.
- Do not enable `--no-host` (CPU op offload) expecting a win: at these ubatch sizes it only moves
  copies around.

Recommended: `-b 2048 -ub 128` at 32k and above, `-b 2048 -ub 256` at 16k and below.

### 6.6 Where the draft would have to live

Measured, it already coexists at 8k and 32k; it just spends the card's entire margin to do it
(5.4: 175-229 MiB free). No placement trick recovers that margin. The draft's weight and compute
footprint is about 850 MiB before its KV, it has no second GPU, and moving any of it to host RAM
would put draft weights over PCIe on every speculative step - slower than the 53 t/s the draft is
trying to beat.

### 6.7 Preventing CUDA from spilling to Windows shared memory

The engine cannot prevent it. What exists:

- `GGML_CUDA_ENABLE_UNIFIED_MEMORY` opts into `cudaMallocManaged`
  (`ggml/src/ggml-cuda/ggml-cuda.cu:163-166, 201-203`). It is off by default and must stay off. On
  Windows the driver setting is the equivalent, as `docs/build.md:324` states ("In Windows this
  setting is available in the NVIDIA control panel as `System Memory Fallback`").
- `GGML_CUDA_NO_PINNED` disables pinned host buffers (`ggml-cuda.cu:168-171`), which makes host
  transfers slower. It does not stop VRAM oversubscription.
- `CUDA_VISIBLE_DEVICES` only selects the GPU.

With a plain `cudaMalloc` the driver may still back an allocation with system memory when
"System Memory Fallback" allows it. That is why a decodable-but-slow server is possible instead of
an OOM. Since the engine has no knob for it, the app must enforce a free-VRAM margin before launch
and watch for the symptom (a large jump in decode time with no load change) rather than relying on
an error.

---

## 7. 256K and q4_0 KV: verdict

### 7.1 Is q4_0 KV supported by the FA kernels on sm_75 at head_dim 256?

Yes, fully compiled and selected:

- the build's `GGML_CUDA_FA_QUANTS` includes `q4_0-q4_0`
  (`core/build/CMakeCache.txt`; parsed in `ggml/cmake/common.cmake`, which defines
  `GGML_CUDA_FA_Q4_0_Q4_0=1`),
- the generated instance list declares head sizes 64, 128 and 256 for that pair
  (`ggml/src/ggml-cuda/template-instances/fattn-vec-instance-q4_0-q4_0.cu:5-7`),
- the runtime selection reaches the vec kernel for a single query on Turing with quantized K/V
  (`ggml/src/ggml-cuda/fattn.cu:803-810`),
- there is no runtime check that rejects q4_0 KV for GQA or for Turing; the only hard requirement is
  that flash attention is enabled when V is quantized (`src/llama-context.cpp:4588`).

For prefill (more than one query) the MMA f16 kernel is used and, in this build, it handles only
f16/f16 natively, so quantized K/V is dequantized into a scratch arena (`fattn.cu:490-502`,
`fattn-common.cuh:99-110`). That is the real cost of q4_0/q8_0 KV at long context: an f16 copy of
the whole cache per layer, 4 KiB per context token, allocated in the compute buffer (section 2.4).

### 7.2 Mixed K/V types

The KV cache itself accepts independent K and V types (`src/llama-kv-cache.cpp:69-70`, tensors at
`:230-237`), and FA requires no equality between them. But the compiled kernel set only contains
`q4_0-q4_0`, `q8_0-q8_0`, `f16-f16`, `bf16-bf16`, `f8_e4m3-f8_e4m3`. A mixed pair such as
`-ctk q8_0 -ctv q4_0` therefore hits the explicit fallback: one warning, then
`ggml_cuda_get_fattn_vec_case(..., F16, F16)` (`fattn.cu:607-612`).

The consequence is worse than "slow": with homogeneous quantized KV the f16 conversion happens only
during prefill, while a mixed pair has no compiled vec case either, so the fallback also applies to
every decode step. At 64k each token pays a 512 MiB round trip through the scratch arena (K+V), and
the scratch inflates the compute-buffer peak by the same amount. The 4 KiB/token saving over
q8_0/q8_0 (13 vs 17 KiB) is not worth it. Use homogeneous pairs.

### 7.3 Maximum fully resident context

Fixed base 5927 MiB (section 2.3), compute from section 2.4, 97% rule. "Max" is where the total
lands at about 6935 MiB; "use" is the next safe power of two.

Measured budget (7150 MiB free):

| `-ub` | KV type | max ctx | use |
|---|---|---|---|
| 128 | f16 | 29k | 24k |
| 128 | q8_0 | 44k | 40k |
| 128 | q4_0 | 72k | 64k |
| 128 | q4_0 (14,336/token) | 79k | 72k |
| 256 | q8_0 | 43k | 40k |
| 256 | q4_0 | 69k | 64k |
| 512 | q4_0 | 63k | 60k |

Nominal budget (7782 MiB total):

| `-ub` | KV type | max ctx | use |
|---|---|---|---|
| 128 | f16 | 49k | 40k |
| 128 | q8_0 | 74k | 72k |
| 128 | q4_0 | 120k | 96k |
| 128 | q4_0 (14,336/token) | 132k | 112k |

Plain answer: on this box, q8_0 is comfortable to 32k and q4_0 to 64k. The nominal column is only
reachable with an idle desktop; treat it as a ceiling, not a target.

Measured anchors are better than the model wherever they exist, and they show a consistent
~230 MiB conservative offset (the model over-predicts), which is the stated compute uncertainty:

| config | model | measured used | free |
|---|---|---|---|
| 65536, q8_0, ub 128, draft off | 7359 | 7132 | 875 |
| 131072, q4_0, ub 128, draft off | 7679 | 7450 | 557 |
| 46067 tokens, q4_0, ctx 131072 (NIAH) | - | 7615 | 392 |

So the q4_0 "64k" line above is a policy choice for a busy desktop, not a hardware limit: 128k is
reachable and was measured. 262144 remains out of reach.

**262144 is not feasible at any KV type.** The KV alone is 1.97 GiB (q4_0, 14,336-values geometry;
2.25 GiB with the 8-layer count), 4.25 GiB (q8_0) or 8.0 GiB (f16). With weights, compute, CUDA
context and recurrent state, the q4_0 case lands at about 8.8 GiB even using the smaller 1.97 GiB
figure. The 262144 training context is a capability of the model, not of this GPU.

### 7.4 KV in host RAM (`-nkvo`)

`-nkvo` (`--no-kv-offload`, `common/arg.cpp:2411`) sets `offload_kqv = false`, and every KV layer
then gets the CPU buffer type (`src/llama-kv-cache.cpp:216-227`). Attention for those layers runs on
the CPU backend or with a full-cache copy per layer per token.

Decode cost, reading the whole q8_0 cache from host once per layer per token at PCIe 3.0 x16
(about 10 GB/s effective on this platform, see `docs/research/PERF_MODEL.md`):

| ctx | per layer (K+V, q8_0) | 8 layers | resulting decode ceiling |
|---|---|---|---|
| 32k | 68 MiB | 544 MiB | about 54 ms/token (18 tok/s) before compute |
| 128k | 272 MiB | 2176 MiB | about 218 ms/token (4.6 tok/s) |
| 262144 | 544 MiB | 4352 MiB | about 435 ms/token (2.3 tok/s) |

Plus the actual GPU work. Not usable for agentic work beyond about 8-16k, where the whole cache is
68-136 MiB and `-nkvo` costs 7-14 ms/token.

### 7.5 Minimal quality check before shipping q4_0 KV

One deterministic needle-in-haystack run is enough to decide:

1. Start the server twice, `-ctk q8_0 -ctv q8_0` then `-ctk q4_0 -ctv q4_0`, same context
   (the largest that fits, e.g. 64k), `--temp 0`, `--seed 1234`, one slot, `--flash-attn on`.
2. Fill the context with a long synthetic document that contains three unique 12-hex-digit keys at
   about 10%, 50% and 90% depth, and ask for each key by position, one question per request.
3. Pass criterion: all three keys exact at depth 90%, for three different random document
   instances. Failure: any key wrong, or the model answers with a key from a different depth.
4. Also compare the two runs' prefill time and the server's reported compute buffer size; q4_0 must
   not raise the peak (if it does, the kernel fell back to f16 conversion somewhere).

If q8_0 passes and q4_0 fails, q4_0 KV stays an explicit "Long" mode, never the default.

---

## 8. Per-layer KV placement between VRAM and RAM

Short answer: there is no supported flag, and the split is not efficient enough to be worth a patch.

What the code does:

- One `bool offload` (`cparams.offload_kqv`) decides for the whole cache. When true, each layer's
  K/V gets `model.dev_layer(il)`'s buffer type (`src/llama-kv-cache.cpp:216-227`), so per-layer
  placement technically exists, but only as a side effect of `-ngl` / `-ts`: placing layer L's KV
  on a CPU buffer also places layer L's weights there.
- `--override-tensor` does not apply. It is a model-loader feature; the cache tensors
  (`cache_k_l3` etc.) are created later in `llama_kv_cache` (`src/llama-kv-cache.cpp:232-233`) and
  never pass through the loader's override table.
- The only global switch is `-nkvo`.

If someone did patch it, the scope is: a per-layer placement list in `llama_context_params`, thread
it into `llama_kv_cache`'s constructor where `buft` is chosen (one `if` at `llama-kv-cache.cpp:216`),
and make `get_k`/`get_v` expose the right backend. That part is small, maybe 50 lines. The problem
is what happens next: the attention op has to run where its K/V live. With host K/V the scheduler
assigns the FA op to the CPU backend (there is a scalar CPU FA implementation,
`ggml/src/ggml-cpu/ops.cpp:8970-9582`), or it copies the whole cache slice into the GPU compute
buffer for every ubatch. Either way it is far worse than the pure PCIe-read estimate:

| ctx | one full-attn layer on host, q8_0 | per-token penalty | verdict |
|---|---|---|---|
| 32k | 68 MiB/token | 7 ms | noticeable |
| 128k | 272 MiB/token | 27 ms + CPU FA | not usable |
| 262144 | 544 MiB/token | 54 ms + CPU FA | not usable |

A one-layer split at 32k buys 68 MiB of VRAM for about 7 ms/token. That trade is never right when
the alternative is dropping the context by 4k, which buys the same 68 MiB for free. Do not patch
this.

---

## 9. Compute buffer vs `-ub`

With the server's single output row (section 2.4), the ubatch no longer drives the logits tensor.
What remains:

| `-ub` | working set + base | at 32k | at 64k | vs 128 |
|---|---|---|---|---|
| 512 | 204 MiB | 332 | 460 | +116 |
| 256 | 127 MiB | 255 | 383 | +39 |
| 128 | 88 MiB | 216 | 344 | 0 |

So dropping `-ub` from 512 to 128 frees about 116 MiB, not the 476 MiB a llama-cli or llama-bench
log would suggest. That is still the cheapest VRAM lever after KV quantization at long context,
because the FA f16 scratch (4 KiB/token) is shared by all quantized-KV profiles.

Recommendation: `-ub 256` for Fast, `-ub 128` for Balanced, Long and XXL. At 32k and above the
39 MiB saved is worth more than the few percent of prefill speed lost. Never go below 128: the
MMVQ/MMQ switch happens at 8, and below about 64 the GPU is latency-bound.

---

## 10. VramBudget guard (conceptual, not implemented)

The app should refuse to launch a configuration that cannot fit rather than letting WDDM decide
(section 6.7). A guard needs six inputs and no new engine API:

```
free_mib        = measured free VRAM after the desktop (NVML / dxgi), e.g. 7150
weights_mib     = from the GGUF tensor sum, or a table (5627 for this model)
kv_mib          = ctx * bytes_per_token(kv_k, kv_v) / 1 MiB      // section 2.1
compute_mib     = 50 + 0.3 * ub + 4 * ctx / 1024                // section 2.4
recurrent_mib   = 50 + 8 * n_rs_seq                             // section 2.2
cuda_ctx_mib    = 250
require         = weights_mib + kv_mib + compute_mib + recurrent_mib + cuda_ctx_mib
launch only if  require <= 0.97 * free_mib
```

Rules the app should apply:

- if `require` fails, reduce in this order: `-c`, then KV type, then `-ngl`.
- never auto-enable the draft (section 5.4).
- never auto-enable context shift (section 6.3) and never auto-enable `--cache-reuse`.
- after launch, parse the "CUDA0 compute buffer size = ... MiB" and the output-buffer lines and
  replace the estimate; a mismatch means the profile should be re-checked.

---

## 11. Do not do

- Do not change the quantization. Q4_K/Q6_K are what the MMVQ/MMQ paths are tuned for; a Q4_0
  requant would lose the Q6_K output layer and gain nothing.
- Do not use MoE flags (`--n-cpu-moe`, `--override-tensor ...exps=CPU`, expert offload). This model
  is dense; the flags are silently useless and the tensor names do not exist.
- Do not enable `--cache-reuse` for this model (section 6.1).
- Do not enable context shift (section 6.3).
- Do not use mixed K/V types expecting a win (section 7.2).
- Do not use `-nkvo` at long context (section 7.4).
- Do not disable CUDA graphs (section 3.4).
- Do not raise `--ctx-checkpoints` for agentic use; checkpoints cost hundreds of MiB each on host.
- Do not size server VRAM from a llama-bench or llama-cli log (section 2.4).
- Do not patch per-layer KV placement (section 8).
- Do not touch `GGML_CUDA_ENABLE_UNIFIED_MEMORY` (section 6.7).

---

## 12. How to verify these numbers read-only

Server log lines to read at startup (no benchmark needed):

- `n_ubatch`, `n_batch`, `n_rs_seq`, `n_outputs_max`: `src/llama-context.cpp:416-427`.
- `CUDA0 KV buffer size`, `CPU KV buffer size`: `src/llama-kv-cache.cpp:280`.
- `CUDA0 compute buffer size = ... MiB`: `src/llama-context.cpp:907`.
- `CUDA0 output buffer size = ... MiB`: `src/llama-context.cpp:512-514`.
- free/total VRAM as seen by ggml: printed by the CUDA backend init.

Optional, still read-only: `GGML_SCHED_DEBUG=2` prints per-graph allocations
(`ggml/src/ggml-backend.cpp:2390-2391`) and confirms which tensors dominate the compute buffer.
`GGML_CUDA_GRAPH_DEBUG=1` confirms graph capture and reuse.

---

## 13. Summary

- 8 KV layers and 24 GDN layers: 32 KiB/token at f16, 17 at q8_0, 9 at q4_0 (7.9 with the 14,336
  geometry), plus 50 MiB of recurrent state.
- Practical maxima under the conservative 7150 MiB budget: f16 about 24k, q8_0 about 40k, q4_0
  about 64k. Measured on a lighter desktop, 128k q4_0 fits (7450 MiB used, 557 MiB free).
  q4_0 at 262144 is 1.97 GiB (2.25 GiB by the 8-layer tensor count) and infeasible either way.
- Decode runs MMVQ at batch 1, prefill runs MMQ on Turing int8 tensor cores, FA uses the q8_0/q4_0
  vec kernel at head_dim 256 for decode and an f16 conversion path for prefill. GDN runs FP32 SIMT
  because the MMA GDN kernel needs Ampere.
- DFlash is compatible at the code level. Its windowed cache makes it cheaper than a naive
  24 KiB/token estimate; it was measured working at 8k and 32k (73.4 t/s), but leaves only
  175-229 MiB free, below the 3% guard, and is off at 64k. Default: draft off.
- Cache reuse works for prompt appends (the agentic case) and falls back to full re-prefill or a
  checkpoint when the prefix diverges. Slot save/restore is safe because the GDN state, including
  pending inputs, is serialized. Context shift is unsafe and is off by default; map the
  `truncated`/`limit` stop and the context-size error to an explicit overflow in the app.
- KV is preallocated; the only levers are KV type, context, ubatch and slot count.
- No source change is needed for any of the above.
