# Experiment log — LolikLLM

Every performance claim in this repository must point to a row in `results/probe.jsonl` and a note here.
Rules: same weights, same sampling (temperature 0), same prompt, ≥64 generated tokens, warm model,
GPU exclusive (no parallel inference), one variable changed per experiment.

## Hardware / software baseline

| Item | Value |
|---|---|
| GPU | RTX 2060 SUPER 8 GB, Turing SM 7.5, driver 591.86 |
| CPU | Ryzen 5 5500, 6C/12T, Zen 3, AVX2 (no AVX-512) |
| RAM | 2×16 GB DDR4-3200 dual channel |
| OS | Windows 11 26200 |
| Engine | llama.cpp `db7654fe` (2026-12-05) |
| Model | Ornith-1.5-35B-A3B Q4_K_M, 21.86 GB (20.36 GiB) |
| Draft | Ornith DFlash2 F16 GGUF, 1.06 GB |

## Experiments

| # | Date | Change | Config | Decode t/s | Notes |
|---|---|---|---|---|---|
| E0 | | baseline upstream | | | |

Fill rows from `scripts/probe.ps1` output. Keep failures in the table — they are data.
