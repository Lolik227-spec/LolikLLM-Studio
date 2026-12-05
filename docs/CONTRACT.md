# LolikBackend ⇄ LolikStudio control contract v1

Base: `http://127.0.0.1:8090` (loopback only, configurable). All bodies JSON.
SSE endpoints send `data: <json>\n\n`; `: ping` keepalive every 15 s.

## Status

```jsonc
// GET /api/health
{
  "version": "0.1.0",
  "uptimeSec": 123.4,
  "llama": { "running": true, "pid": 1234, "port": 8081, "modelPath": "...", "contextSize": 8192,
             "loadedAt": "2026-12-05T18:00:00Z" },
  "queue": { "active": 0, "waiting": 0, "limit": 1 },
  "publicApi": { "enabled": true, "port": 8080, "lan": false, "authRequired": true }
}
```

## System / hardware

```jsonc
// GET /api/system
{
  "cpu": { "name": "AMD Ryzen 5 5500", "cores": 6, "threads": 12, "l3Mb": 16 },
  "ram": { "totalMb": 32768, "freeMb": 12000 },
  "gpu": { "name": "RTX 2060 SUPER", "vramTotalMb": 8192, "vramUsedMb": 1346,
           "vramSharedMb": 0, "tempC": 41, "utilPct": 24, "driver": "591.86" },
  "disks": [ { "path": "E:\\", "freeGb": 97.1 } ],
  "available": { "avx2": true, "cuda": true, "cudaVersion": "13.1" }
}
```

`null` is used for genuinely unavailable metrics; UI must show “n/a”, never a fake number.

## Models

```jsonc
// GET /api/models
{ "models": [ { "id": "ornith-q4km", "name": "Ornith 1.5 35B A3B", "path": "E:\\...\\Q4_K_M.gguf",
                "sizeBytes": 21864081056, "quant": "Q4_K_M", "arch": "qwen35moe",
                "contextLength": 262144, "multimodal": true, "downloaded": true,
                "sha256": null, "license": "MIT", "source": "bartowski/..." } ] }

// POST /api/models/scan              -> { "models": [...] }
// POST /api/model/load   { "modelId": "...", "profileId": "..." } -> { "pid": 1, "port": 8081 }
// POST /api/model/unload             -> { "ok": true }
// POST /api/model/import { "path": "D:\\x.gguf" } -> model object
```

## Profiles (AutoTune output)

```jsonc
{
  "id": "ornith-q4km-balanced", "name": "Balanced", "modelId": "ornith-q4km",
  "mode": "balanced",            // stable | balanced | turbo | experimental | lowmem
  "args": { "nGpuLayers": 99, "nCpuMoe": 36, "threads": 6, "batch": 2048, "ubatch": 512,
            "contextSize": 8192, "cacheTypeK": "q8_0", "cacheTypeV": "q8_0",
            "flashAttn": "on", "mmap": true, "specType": "draft-dflash2",
            "specNMax": 7, "specDraftModelPath": "...", "expertCacheMb": 0 },
  "measured": { "decodeTps": 0, "prefillTps": 0, "ttftMs": 0, "acceptRate": null, "peakVramMb": 0 },
  "createdAt": "..."
}
```

`GET /api/profiles`, `POST /api/profiles`, `PUT /api/profiles/{id}`, `DELETE /api/profiles/{id}`,
`POST /api/profiles/{id}/activate`.

## AutoTune

```jsonc
// POST /api/autotune/start { "modelId": "...", "modes": ["stable","balanced","turbo"], "budgetShortSec": 90 }
// GET  /api/autotune/status
{ "running": true, "phase": "trial", "trialIndex": 4, "trialTotal": 18,
  "current": { "profileId": "...", "decodeTps": 0 }, "bestSoFar": { "profileId": "...", "decodeTps": 0 },
  "log": ["..."] }
// POST /api/autotune/cancel
```

## Metrics SSE

```jsonc
// GET /api/metrics/stream
{ "ts": "2026-12-05T18:00:01Z",
  "decodeTps": 0.0, "prefillTps": 0.0, "ttftMs": null,
  "vramDedicatedMb": 0, "vramSharedMb": 0, "ramWorkingSetMb": 0, "commitMb": 0,
  "cpuPct": 0, "gpuPct": 0, "gpuTempC": 0,
  "ctxTokens": 0, "ctxSize": 8192, "genTokens": 0,
  "acceptRate": null, "expertHitRate": null, "serverStatus": "ready" }
```

Sources: llama-server `/metrics` (prometheus), `/props`, NVML via nvidia-smi pmon sampling (1 s),
Windows perf counters. Gaps are `null`.

## Public API management

```
POST /api/server/start { "port": 8080, "lan": false, "apiKey": "sk-lolik-..." }
POST /api/server/stop
GET  /api/server/status  -> { "enabled": bool, "port": 8080, "lan": bool, "authRequired": true }
POST /api/apikey/rotate  -> { "apiKey": "sk-lolik-..." }   // full key returned once, then masked
GET  /api/apikey         -> { "masked": "sk-lolik-…9f2a" }
```

`/v1/*` is proxied to the single llama-server. With auth enabled, `Authorization: Bearer <key>`
is required. Exactly one generation at a time (8 GB VRAM): extra requests queue with SSE heartbeats
until a slot frees.

## Downloads

```
POST /api/download { "url": "...", "dest": "...", "expectedBytes": 123, "sha256": null } -> { "id": "..." }
POST /api/download/{id}/pause | /resume | /cancel
GET  /api/download -> { "items": [ { "id": "...", "file": "...", "bytes": 0, "totalBytes": 0,
                                    "state": "running|paused|done|error", "mbps": 0.0 } ] }
```

## Logs

`GET /api/logs/stream?level=info` → SSE `{ "ts": "...", "level": "info", "source": "llama|backend", "msg": "..." }`
Secrets are redacted by the backend before emission.

## Benchmarks

```
POST /api/bench/run { "modelId": "...", "profiles": ["id1","id2"], "promptSet": "code|dialog|fix",
                      "maxTokens": 128, "contextTargets": [4096] } -> { "runId": "..." }
GET  /api/bench/runs           -> history
GET  /api/bench/runs/{id}      -> { "results": [ ... ], "csv": "..." }
POST /api/bench/export { "runId": "...", "format": "json|csv", "path": "..." }
```

## Settings

`GET/PUT /api/settings` — UI language, theme, model dir, llama path, default ports, privacy flags,
API key auto-generation, idle unload minutes.

## GUI responsibilities

Chats (create/rename/delete/search, streaming, markdown+tables+code highlight with per-block copy,
edit/regenerate/stop, reasoning collapse, attachments for text/images, export/import, token & speed
footer, system prompt, sampling controls), Models, Local API, Performance Lab, Monitoring,
Benchmarks, Settings. Localized RU/EN. Dark theme with green accents.
