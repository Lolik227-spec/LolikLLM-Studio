# Prior art check

Method: each URL was fetched with `webfetch` (HTML/README only). Nothing was cloned, built,
or downloaded. Status is as of 2026-12-05. Where a repository's own numbers are quoted, they
are the author's claims, not independently reproduced here.

## Summary

| # | URL | real? | what it is | headline number | relevance to this project |
|---|---|---|---|---|---|
| 1 | `github.com/rorshopping/qwen36-a3b-8gb-decode` | yes | measured engineering report + patches, llama.cpp b11513 | 35.06 -> **49.86 t/s** on RTX 2060 SUPER 8 GB | highest: same GPU, same model geometry, DDR5-6000 |
| 2 | `github.com/DGuckert/llama.cpp-BELLS` | yes | fork: per-layer VRAM expert slot cache + L2 victim cache | **36.3 t/s** on RTX 2060 6 GB, 60.9 on 3060 12 GB | high: shows capacity curve for slot caches |
| 3 | `github.com/pin24/llama.cpp_MoE_cache` | yes | fork: profile-guided per-layer expert cache + async CPU split | 42.3 -> **51.3 t/s** on 3060 12 GB; **74.2** with MTP | medium-high: policy alternative to upstream CRF cache |
| 4 | `github.com/ultimatechris/ornith-dflash-sglang` | yes | SGLang DFlash recipes for Ornith-1.5 9B / 35B-A3B | 202.5 -> **470.2 t/s** on 2x A100 80 GB (2.32x) | medium: validates DFlash2 acceptance, wrong hardware |

**No reviewed source reports 100 t/s on an RTX 2060 SUPER 8 GB.** The best documented
single-stream result on that exact GPU is 49.86 t/s.

## 1. rorshopping/qwen36-a3b-8gb-decode (verified)

This is the closest match to the problem: RTX 2060 SUPER 8 GB, Qwen3.6-35B-A3B Q4_K_M
(20.74 GiB, 35.51B params), Ryzen 5 9600X, 32 GB DDR5-6000, Windows 11, llama.cpp b11513.

Architecture stated by the author matches the Ornith config exactly: 40 blocks (30 GDN +
10 full attention), 256 routed experts at 8 active plus a shared expert, hidden 2048,
expert FFN 512, 2 KV heads x head_dim 256, vocab 248320. This makes its measurements
directly transferable in shape, though not in RAM speed.

Verified claims:

- `-ncmoe` sweep: 40 (all CPU) 30.5 t/s, 30 -> 40.7, 27 is the VMM-spill cliff at 19.3 t/s.
  No OOM is raised; CUDA silently spills to system memory.
- The single biggest win was `--threads 6 --poll 0` on a 6-core CPU: 35.06 -> 47.19 t/s.
  SMT threads were fighting over the same memory bandwidth.
- CPU expert traffic byte-counted from GGUF: **497.4 MB/token for 33 layers**. At 16.34 ms
  that is 30.4 GB/s, ~51% of the ~60 GB/s DDR5 peak.
- Final: 49.86 +/- 0.28 t/s, bit-identical output. Three rounds: flags, GDN fusions,
  Q6_K/Q8_0 SoA repack. Kernel repack was worth ~1.16 t/s.
- Production median on real short agent requests: **41.48 t/s**.
- Negative result, directly relevant: MTP speculative decoding on this split is
  **0.61x** (draft MoE on CPU) and **0.47x** (draft MoE on GPU), despite 0.69 acceptance and
  mean draft length ~3. Reason given: the CPU expert path scales linearly with verify batch
  size, so a 4-token verify costs ~4x a single-token step.
- Negative results also for ExLlamaV3 CPU MoE (-17%), async copy scheduling (-4..-6%),
  `--poll` values other than 0 (noise), and CPU affinity (neutral/worse).
- Their own headroom estimate: **75-85 t/s theoretical** with full overlap and per-token
  overhead removed. They did not reach it; the reported residual is "CPU-expert-window
  pacing".

What it does not show: no expert cache, no dflash, no Ornith weights, and no 100 t/s. The
100 t/s target is above even their optimistic structural ceiling.

## 2. DGuckert/llama.cpp-BELLS (verified)

A maintained fork that adds a per-layer VRAM expert cache ("B**uffered **E**xpert **L**oading
with **L**ayered **S**lots"). It is the same idea as upstream's `--moe-cache-mib`, with more
policy knobs.

Verified claims:

- Per-layer slot map, LRU eviction, optional L2 on a second GPU, optional `--bells-split K`
  (compute K experts on GPU, rest on CPU concurrently), `--bells-cache-type` (store cache at
  a different quant), `--bells-refresh`.
- Benchmarks: Qwen3.6-35B Q4 on RTX 3060 12 GB: 32.5 -> 60.9 t/s (1.9x); on RTX 2060 6 GB:
  **36.3 t/s**; Qwen3-30B-A3B Q4 on 2060 6 GB: 22.4 -> 28.3.
- Recommended slots: 26-30 on 6 GB, 50-60 on 8 GB, 80-100 on 12 GB. That is a direct,
  independent estimate of the cache capacity curve used in `PERF_MODEL.md`.
- `-ot` must come before `--cpu-moe` because the first matching override wins.

Caveats:

- The model table lists "Qwen3.6-35B: 64 experts per layer, 4 active", which contradicts the
  HF config and the rorshopping report (256 experts, 8 active). Treat the per-expert size
  numbers in that table as unreliable; the t/s numbers are still useful order-of-magnitude
  anchors.
- It is a fork with a custom installer, not upstream. Its auto-sizer and L2 mode are not in
  this checkout.

What it does not show: no 8 GB 2060 SUPER result, no 100 t/s, and no evidence that L2 or
re-quantization helps on a single 8 GB card.

## 3. pin24/llama.cpp_MoE_cache (verified)

A fork adding a **profile-guided** per-layer expert cache. This is the policy alternative to
the online CRF cache in this checkout.

Verified claims:

- One-time routing profile via `llama-moe-trace` (`MOE_TRACE_OUT=...csv`), then
  `--moe-cache-profile file.csv --moe-cache-slots N`.
- Supported architectures include `qwen35moe` (this model family), `qwen4exp`, `deepseek2`,
  `laguna`.
- Measured on RTX 3060 12 GB, Qwen3.6-35B-A3B Q4_K_M, `-ngl 99 -ncmoe 99`:
  42.3 -> **51.3 t/s** at 124 slots (+21%); with `--spec-type draft-mtp` 41.7 -> **69.3**;
  with async CPU splits **74.2** (+78%).
- Notes: ~25% traffic coverage is roughly break-even with the dual-path overhead; below 15%
  expert coverage expect single-digit gains. Leave ~900 MB VRAM headroom. KV compression
  converts directly into slots.

Important naming collision: this fork's `--moe-cache-profile/--moe-cache-slots` are **not**
the upstream `--moe-cache-mib/--moe-cache-cpu-share` flags. The upstream cache is online and
needs no trace; the fork's cache needs a profile but can place experts better at low slot
counts.

What it does not show: no 8 GB test, and the 74.2 t/s number stacks MTP plus async splits on
a 12 GB card. It does not transfer to 8 GB, where the slot count and the MTP verify cost both
collapse (see `SPECULATIVE.md`).

## 4. ultimatechris/ornith-dflash-sglang (verified)

Benchmark and reproduction recipes for **Ornith-1.5** with its DFlash draft models in
SGLang. This is the only source that uses the exact model name.

Verified claims:

- Ornith-1.5-9B, one L40S: 44.8 -> **207.5 t/s** (4.63x) with DFlash block size 16,
  6.5/8.5 accepted tokens on GSM8K/HumanEval.
- Ornith-1.5-35B-A3B, 2x A100 80 GB: 202.5 -> **470.2 t/s** (2.32x), 6.1/7.7 accepted tokens.
  Base weights are ~73 GB bf16.
- Block size 16 was the fastest tested setting for both models.
- The 35B is confirmed as "a sparse MoE with about 3B active parameters".

What it does not show: it is SGLang, not llama.cpp; it uses 80 GB datacenter GPUs; it does not
test 8 GB, offload, or quantization. It proves the draft quality (6.1 accepted at bs16) but
not that speculation pays on a bandwidth-bound CPU-offload path. In fact the acceptance
number is exactly what makes the 8 GB failure mode predictable: 12.7x weight bytes for at
most 16 tokens (`SPECULATIVE.md`, section 4).

## 5. In-tree prior art (this checkout)

The checkout already contains the two mechanisms the external projects are built around:

- `src/llama-moe-cache.cpp` + `docs/moe-cache.md`: adaptive GPU expert cache with
  ClassLRU/CRF, `--moe-cache-mib`, `--moe-cache-cpu-share`, and a tuning script
  (`scripts/moe-cache-tune.py`). This is strictly more general than BELLS' fixed per-layer
  slots and does not need a profile.
- `src/models/dflash2.cpp` + `common/speculative.cpp:1631-1790`: DFlash2 selector lattice,
  block-size clamping, probabilistic drafting with rejection sampling.

So the external repos are useful for calibration and for negative results, not for missing
functionality.

## 6. Cross-checks and contradictions

| claim | source | status |
|---|---|---|
| 35.06 -> 49.86 t/s on 2060 SUPER 8 GB | rorshopping | measured, reproducible recipe, bit-exact |
| 36.3 t/s on 2060 6 GB | BELLS | measured by author; model table inconsistent |
| 51.3 t/s on 3060 12 GB at 124 slots | pin24 | measured by author |
| 2.32x DFlash on 35B-A3B | ultimatechris | measured on 2x A100, not comparable hardware |
| expert cache helps ~20-80% | BELLS, pin24 | plausible; strongly depends on slots and whether MTP is stacked |
| MTP/speculation helps on 8 GB split | none | contradicted: 0.47-0.61x measured |
| 100 t/s on 2060 SUPER 8 GB | none | unsupported by any reviewed source |

## 7. Actionable next steps

1. Reproduce the rorshopping baseline flags first (`-ngl 99 -ncmoe 30..33 -fa on -t 6
   --poll 0`) before touching the cache. It is the only public number on the exact GPU and
   it gives a calibration point for this machine's RAM speed.
2. Use BELLS' slot table (26-30 @ 6 GB, 50-60 @ 8 GB) as the initial `--moe-cache-mib`
   estimate: 50-60 slots/layer x 40 layers is not the right unit for upstream (its slots are
   global, one expert each), so convert: 5 GB / 1.89 MB = ~2700 global slots.
3. Treat pin24's +78% as a 12 GB result. On 8 GB, budget for the lower end (+10-20%) and
   verify with the upstream trace before believing it.
4. Do not port BELLS or pin24. The upstream cache already covers the mechanism; porting
   buys policy differences, not speed, and both forks are behind upstream on the graph and
   dflash2 work.
5. Cite the rorshopping negative result in any plan that proposes speculation as the path to
   100 t/s: it was measured on the same GPU and lost 39-53%.
6. Re-run the four fetches before publication if more than a few weeks pass; all four are
   active repositories and numbers may change.
