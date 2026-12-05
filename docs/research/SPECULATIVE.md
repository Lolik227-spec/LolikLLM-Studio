# Speculative decoding in this checkout, and why it does not rescue 8 GB MoE

Scope: read-only study of `E:\lolik LLM\core\llama.cpp` at commit
`db7654fe6d7538b54dd2fb055e362281edd88da4`, targeting Ornith-1.5-35B-A3B (40 layers,
256 experts, top-8, shared expert) on an RTX 2060 SUPER 8 GB.

## 1. What is implemented here

`common/common.h:418-428` enumerates the draft types that need recurrent rollback
snapshots: `draft-mtp`, `draft-eagle3`, `draft-dflash`, `draft-dspark`, `draft-dflash2`,
`draft-lilicorr`. The user-facing behaviour is documented in `docs/speculative.md:55-107`.

All of them share the same outer loop:

1. the target model samples one token normally;
2. the draft model proposes `n_draft` tokens;
3. the target decodes a single batch containing the sampled token plus all draft tokens
   (`tools/server/server-context.cpp:667-677`);
4. a prefix of the draft is accepted (`common_sampler_sample_and_accept_n`, or the
   rejection-sampling variant, `tools/server/server-context.cpp:4927-4931`);
5. the KV cache and, for recurrent models, the state snapshots are rolled back to the
   accepted prefix.

Step 5 is why `need_n_rs_seq()` returns `draft.n_max` for these types
(`common/common.h:418-428`, applied at `common/common.cpp:1750`). On this model 30 of 40
layers are gated-delta-net linear attention, so the recurrent-state snapshot machinery
(`src/llama-memory-recurrent.cpp:28-38`, `109-172`) is active for every speculative run. That
is real memory and copy cost that dense-attention speculation does not pay.

## 2. DFlash2: the most interesting draft type here

DFlash2 is implemented in `common/speculative.cpp:1631-1790` and
`src/models/dflash2.cpp`.

Mechanics:

- The draft model has a **selector head** instead of a full LM head. It produces a lattice
  of `top_k` candidate token ids per block position plus a `top_k x top_k` transition score
  matrix (`src/models/dflash2.cpp:118-213`). The packed tensor is written to `h_nextn`, not
  to logits (`dflash2.cpp:209-211`).
- The constructor sets `n_draft_max = block_size - 1` and disables backend sampling
  (`common/speculative.cpp:1646-1651`). `block_size` comes from GGUF metadata and is clamped
  against `--spec-draft-n-max` at `common/speculative.cpp:1080-1087`; the default block size
  in the released DFlash drafts is 16, so the effective max is 15 drafts.
- Draft generation is one draft-context decode of `n_draft + 1` tokens, where position 0 is
  the real last token and the rest are mask tokens
  (`common/speculative.cpp:1683-1697`). This is cheap on the draft model.
- The host walk picks, for each position, the best successor of the previously chosen
  candidate from the transition row (`common/speculative.cpp:1733-1739`). It supports
  greedy, `p_min` early stop, and optional probabilistic sampling with per-sequence RNG and
  a `q` distribution for proper rejection sampling (`1740-1778`).
- If the accepted draft is shorter than `n_min`, the whole draft is discarded
  (`1782-1787`).

DFlash2 is architecturally a better fit than MTP for this model because the draft is a
separate small model, not an extra target layer, so it does not compete for the same VRAM.
It is also not free: the draft context needs its own KV/state and its own weights.

## 3. Acceptance accounting (so measurements are comparable)

Counters live in `common/speculative.cpp:190-194`:

```
n_call_accept          number of verify calls
n_acc_drafts           calls that accepted at least one draft
n_acc_tokens           total accepted draft tokens
n_acc_tokens_per_pos   accepted count per draft position
```

The printed mean is `1 + n_acc_tokens / n_call_accept`
(`common/speculative.cpp:3733-3735`), i.e. it already includes the bonus token from the
target. Per-position rates are printed at `3738-3742`. The server exposes the same data per
slot at `tools/server/server-context.cpp:818-836`, and the JSON fields are `draft_n` and
`draft_n_accepted` (`tools/server/server-common.cpp:164-167`). When comparing configs, use
`accepted draft tokens / verify call`, not tok/s alone, because tok/s also moves with
batch size and cache state.

## 4. The arithmetic that decides whether speculation helps

Let `B = 1 + n_draft` be the verification batch size, `E = 256` experts, `k = 8` active.
The expected number of **distinct** experts touched in one layer by the batch is

```
D(B) = E * (1 - (1 - k/E)^B)
```

| B | D(B), distinct experts | weight bytes vs 1 token | break-even accepted tokens |
|---:|---:|---:|---:|
| 1 | 8.0 | 1.00x | 1.0 |
| 2 | 15.5 | 1.94x | 1.9 |
| 4 | 29.1 | 3.64x | 3.6 |
| 6 | 41.3 | 5.16x | 5.2 |
| 8 | 52.3 | 6.54x | 6.5 |
| 16 | 101.9 | 12.74x | 12.7 |
| 32 | 162.5 | 20.3x | 20.3 |

Weight bytes are the same on CPU and GPU: each distinct expert's weights must be read once
per layer for the batch. The difference is where they come from. On a GPU-resident model the
read is from VRAM at hundreds of GB/s and is overlapped with a large batch of math, so the
cost per token collapses. On a CPU-offloaded model the read is from DDR at tens of GB/s and
the math has no batching benefit, so bytes are the cost.

For a dense model `D(B) = 1`, which is why speculation gives 2-4x there. For 256-way MoE,
`D(B)` grows almost linearly until saturation: at `B = 16` the batch touches 12.7x the
weights of one token, and the best realistic acceptance (6-8 tokens per verify on this
model class) cannot pay that back. The practical conclusion is:

```
speculation helps CPU-offloaded MoE only if accepted_tokens_per_verify > D(B)/8
```

With `B = 16` that requires more than 12.7 accepted tokens, which is at the top of what the
published DFlash2 numbers show even on A100 (6.1 accepted on GSM8K, see `PRIOR_ART.md`).
With `B = 8` it requires 6.5, which is borderline; with `B = 4` it requires 3.6, which is
plausible but then the absolute gain is small.

## 5. What was actually measured on this hardware class

The reviewed prior art is the only public measurement on the exact GPU (RTX 2060 SUPER 8 GB)
with the same model family:

| config | tok/s | vs baseline |
|---|---:|---:|
| no spec, `-ncmoe 30`, `-t 12` | 40.4 | 1.00x |
| `--spec-type draft-mtp`, draft MoE on CPU | 24.8 | 0.61x |
| `--spec-type draft-mtp`, draft MoE on GPU | 18.8 | 0.47x |

Acceptance was healthy in that run: 0.69 greedy, mean accepted draft length ~3. Throughput
still collapsed. The stated reason matches the table above: the verification step scales
linearly with batch size on the CPU-expert path, so a 4-token verify costs close to 4x a
single-token step. This is a direct empirical confirmation of the `D(B)` model.

On a full-GPU setup (SGLang, A100 80 GB x2) the same DFlash2 draft at block size 16 gives
202.5 -> 470.2 tok/s (2.32x) with 6.1 accepted tokens on GSM8K. That is the regime where
speculation works: weights are resident, so the extra tokens are nearly free.

## 6. Interaction with the upstream expert cache

The cache changes the picture only slightly:

- On a **hit**, the expert is already in VRAM and the batch pays only compute; a larger
  batch amortizes that compute well.
- On a **miss**, the expert must be read from host memory once per batch. The number of
  misses for a batch of `B` tokens is `(1 - h) * D(B)` per layer, where `h` is the hit
  rate. So speculation multiplies miss traffic by `D(B)/8`, exactly as before.
- Upstream handles batches up to 32 tokens (`max_batch` at `src/llama-moe-cache.cpp:381`),
  so a 16-token DFlash2 verify stays on the slot-map path. That is good for correctness and
  latency, but it also means the cache cannot "prefetch for the whole batch" more cheaply.

The best-case combination is: high cache hit rate (so most of `D(B)` is served from VRAM)
plus moderate `B` (4-8) plus high acceptance. Even then the measured headroom is modest, not
multiplicative, on an 8 GB card.

## 7. Actionable next steps

1. Do not enable speculation on the CPU-offload path until the expert cache is tuned. The
   published result is a 0.47x-0.61x regression, and the arithmetic above explains why.
2. If a draft model is available, benchmark `--spec-type draft-dflash` (or dflash2) at
   `--spec-draft-n-max 4` and `8` only, with `draft_n_accepted / draft_n` logged per run.
   Stop at the first setting where accepted tokens per verify is below `D(B)/8`.
3. Measure with the same fixed prompt and greedy sampling; use per-position acceptance
   (`common/speculative.cpp:3738-3742`) to see where drafts die. If position 1-2 already
   drops, a smaller `B` is strictly better.
4. For the GPU-resident portion (attention, shared expert), do not expect speculation to
   help either: those tensors are already read once per token and the GPU is not the
   bottleneck in the split configuration.
5. If the goal is to make speculation useful, the prerequisite is raising the cache hit
   rate above ~80%, which needs roughly 15 GB of VRAM for this model. On 8 GB that is not
   reachable; treat speculation as a future optimization for a larger card, not as a path
   to 100 t/s here.
6. Re-check the recurrent-state cost: `n_rs_seq = n_max` snapshots per sequence
   (`common/common.h:418-428`) can consume hundreds of MB at long context. Budget it before
   enabling any draft type.
