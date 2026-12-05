# Turbo (Ornith 9B) — measured configuration

All numbers are from the real machine: RTX 2060 SUPER 8 GB (Turing sm_75), Ryzen 5 5500,
32 GB DDR4, engine `db7654fe` + local patches. Decode/prefill are the server's own timings
(`timings.predicted_per_second` / `prompt_per_second`), not wall-clock estimates.

## Measurement method

- One warm-up request after model load (CUDA graphs are built on the first request; a cold
  first request can look 40 % slower).
- Then a single greedy generation, `temperature=0`, `max_tokens=128`, fixed prompt.
- VRAM read with `nvidia-smi` while the server is loaded.
- Desktop apps (Opera GX, Telegram, Yandex Music, NVIDIA overlay) were running: ~919 MiB
  of dedicated VRAM was already in use before each load.

## Results

| Profile | ctx | KV | DFlash | decode, t/s | prefill, t/s | VRAM used | free after |
|---|---:|---|---|---:|---:|---:|---:|
| turbo-9b (Fast) | 8 192 | q8_0 | n-max 3 | **73.7** | 368 | 7 963 MiB | 229 MiB |
| turbo-9b-balanced (1.0.0) | 32 768 | q8_0 | n-max 3 | 73.4 | 373 | 7 832 MiB | 175 MiB |
| turbo-9b-balanced (1.0.1, MMQ) | 32 768 | q8_0 | n-max 3 | **79.68** | 383 | 7 692 MiB | 315 MiB |
| turbo-9b-long | 65 536 | q8_0 | off | **53.0** | 438 | 7 132 MiB | 875 MiB |
| turbo-9b-xxl | 131 072 | q4_0 | off | **53.4** | 405 | 7 450 MiB | 557 MiB |
| 9B, no draft (reference) | 8 192 | q8_0 | off | 53.0 | 202 | 6 390 MiB | 1 802 MiB |

Notes:

- `-ub 256` is required for the 32k + draft variant; at `-ub 512` the compute buffer pushes
  VRAM to the edge of the 8 GB card.
- DFlash n-max sweep at 8k: n-max 3 = 73.7 t/s, n-max 5 = 57.4 t/s, n-max 7 = 50.9 t/s.
  Deeper drafts cost more verification than they return; n-max 3 is the optimum measured here.
- Draft acceptance is ~0.70 at 8k and ~0.58 at 32k on the benchmark prompt (greedy).
- Prefix/chunk KV reuse (`--cache-reuse`) is **disabled by the server** for this hybrid
  Gated-DeltaNet model ("cache_reuse is not supported by this context"). The normal
  slot prefix reuse for a growing OpenCode conversation still applies, but the recurrent
  state cannot be partially rewound; `--no-context-shift` prevents silent truncation.
- 256k context with q4_0 KV needs 1.97 GiB of KV alone. With 5.50 GiB of weights and the
  measured compute/runtime overhead it does not fit in 8 GB, so `turbo-9b-xxl` is shipped
  as 131 072 (verified) and 262 144 stays a definition the fit planner reports as unavailable.
- Putting part of the KV in host RAM is not viable at this context size: flash attention
  reads the whole cache per layer per token, and over PCIe that dominates decode time.

## 1.0.1: Turing MMQ dispatch (measured)

1.0.1 changes `ggml_cuda_should_use_mmvq` so k-quants (Q2_K..Q6_K) use MMQ from `ne11 >= 2`
instead of MMVQ. DFlash verification always runs 4 rows, which is exactly the affected range.

| Check | Result |
|---|---|
| Decode, Balanced 32K + DFlash n-max 3 | **79.68 t/s** (12.55 ms/token), prefill 382.9 t/s |
| Before (1.0.0 engine) | 73.38 t/s |
| Draft acceptance | 86/123 = 0.699 (unchanged) |
| VRAM after load | 7 692 MiB used, 315 MiB free (+140 MiB vs 1.0.0) |
| `test-backend-ops -o MUL_MAT` | 2875/2875 passed (all k-quant types, batched shapes) |
| Greedy equivalence old vs new | identical, 96/96 characters |

Release-check runs (128-token dialog suite, includes TTFT) measure 70.4-72.3 t/s on Balanced,
363-396 t/s prefill; the difference from 79.68 is the measurement method (server
`predicted_per_second` after a 45-token prompt vs the wall-clock suite).

Flash Attention vec path for the 4-row verify was implemented and rejected: 64.41 vs 73.47 t/s
decode and 803 vs 1152 t/s prefill on a 3 013-token prompt (MEASURED). The Turing gate is not
enabled in the shipped build.

## Long-context correctness (Q4_0 vs Q8_0 KV)

Needle-in-a-haystack at a **46 067-token** prompt, greedy, thinking disabled:

| KV | ctx | prompt tokens | prefill | decode at 46k | retrieval | VRAM used/free |
|---|---:|---:|---:|---:|---|---:|
| q4_0 | 131 072 | 46 067 | 994 t/s | 34.6 t/s | **PASS** (exact passphrase) | 7 615 / 392 MiB |
| q8_0 | 65 536 | 46 067 | 941 t/s | 33.0 t/s | **PASS** (exact passphrase) | 7 166 / 841 MiB |

At the same filled context length Q4_0 returned the exact passphrase and was not slower than
Q8_0 (34.6 vs 33.0 t/s, prefill 994 vs 941 t/s). That makes Q4_0 a justified trade-off for the
experimental XXL mode and removes the "cheap KV is unusable at depth" concern. The earlier empty
answer was the reasoning block consuming the token budget, not a retrieval failure; the check
now disables thinking and accepts the trace as evidence.

## Growing-prefix reuse (OpenCode pattern)

A 3.4k-token system+user prompt followed by the same conversation plus an assistant reply and a
new question, same slot (`--parallel 1`, Balanced config):

| request | prompt tokens sent | tokens actually prefilled | prefix reused | wall time |
|---|---:|---:|---:|---:|
| 1 | 3 465 | 3 465 | 0 | 4.66 s |
| 2 | 3 485 | **24** | **3 461** | 1.54 s |

So the natural slot prefix reuse works for this hybrid model even though the `--cache-reuse`
chunk flag is rejected at startup: 99.3% of the prompt was skipped and the wall time dropped 3x.
This is the mechanism the Context Engine relies on; it must keep the system prompt and memory
digest byte-stable and never rewrite old messages.

Caveat verified during this test: `--spec-type draft-dflash2` does not match this draft file and
the engine silently falls back to no draft ("use draft-dflash"), costing ~36% decode. The app
must use `draft-dflash` and verify from the log that the draft actually loaded.
