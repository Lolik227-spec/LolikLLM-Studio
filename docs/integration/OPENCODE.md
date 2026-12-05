# OpenCode + LolikLLM

How to point [OpenCode](https://opencode.ai) at the local LolikLLM API, with limits that match
what the backend really serves and compaction that does not fight LolikLLM Studio.

Verified against **OpenCode 2.4.4** on Windows. Nothing here changes the backend; it is config
only.

Files:

- `docs/integration/opencode.local.json` - ready-to-use config (provider, five models, limits).
- `docs/integration/check_api_models.ps1` - compares `/v1/models` with that config.
- `scripts/opencode_integration.ps1` - merges the provider into your existing OpenCode config,
  with a timestamped backup, `-WhatIf` and `-Restore`.

## 1. Endpoint and auth

| What | Value |
|---|---|
| Base URL (recommended) | `http://127.0.0.1:8090/v1` |
| Base URL (Public API, optional) | `http://127.0.0.1:8080/v1` |
| API key | contents of `%LOCALAPPDATA%\LolikLLM\apikey.txt` |
| Config file | `%USERPROFILE%\.config\opencode\opencode.json` |

- `/v1` is mapped on the control listener (**8090**) as well as on the separate public API
  listener. The public listener is off by default (`publicApi.enabled=false`), so use 8090
  unless you enabled it in Studio.
- **Auth is on by default** (`authRequired=true`) and covers every `/v1` path, `/v1/models`
  included. A dummy key gets `401 invalid_api_key`. Use the real key.
- The key is local-only (`sk-lolik-...`). Keep it out of git; the ready-made config reads it from
  the `LOLIK_API_KEY` environment variable instead of hard-coding it.

Set the variable once (new terminals pick it up):

```powershell
setx LOLIK_API_KEY (Get-Content "$env:LOCALAPPDATA\LolikLLM\apikey.txt" -Raw).Trim()
```

## 2. Models and limits

The backend derives its model list from `server/LolikBackend/Modes/ModeCatalog.cs`. All five
modes share the same Ornith weights, so switching models between tasks reloads the engine; keep
one model per session.

| Model ID | Context | Input | Output (max) | Notes |
|---|---:|---:|---:|---|
| `turbo-9b-balanced` | 32768 | 28672 | 4096 | **Default.** ~73 t/s decode, DFlash on |
| `turbo-9b` | 8192 | 6144 | 2048 | Fastest, smallest window |
| `turbo-9b-long` | 65536 | 61440 | 4096 | ~53 t/s, DFlash off |
| `smart-35b` | 65536 | 61440 | 4096 | MoE, experts on CPU, much slower to load |
| `turbo-9b-xxl` | 131072 | 126976 | 4096 | Experimental, q4_0 KV; enable in Studio first |

Rules:

- `limit.context` is the mode's real context. Never set it higher "for room".
- `limit.input` = context - output. OpenCode sizes prompts against
  `min(limit.input, limit.context)`, so the reply keeps its room. Omitting it makes OpenCode
  fill the whole window and the backend then rejects the request with
  `context_length_exceeded` (the engine runs with `--no-context-shift`).
- `turbo-9b-xxl` is defined at 262144 in the catalog so the fit planner can report
  `fits:false`; the built-in profile actually launches at **131072**. Advertise and configure
  131072, never 262144.
- `turbo-9b-xl` also exists (experimental, 131072, q8_0 KV). It is not in the sample config; if
  you enable it in Studio, add it with the same 131072 limits.

## 3. Config

`docs/integration/opencode.local.json` is a complete file. The important part:

```jsonc
{
  "providers": {
    "lolik": {
      "name": "LolikLLM (local)",
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": {
        "baseURL": "http://127.0.0.1:8090/v1",
        "apiKey": "{env:LOLIK_API_KEY}",
        "headerTimeout": 600000,
        "chunkTimeout": 900000,
        "compaction": { "type": "summary" }
      },
      "models": {
        "turbo-9b-balanced": {
          "name": "Turbo 9B Balanced (32k)",
          "capabilities": { "tools": true, "input": ["text"], "output": ["text"] },
          "body": { "temperature": 0.6, "top_p": 0.95 },
          "limit": { "context": 32768, "input": 28672, "output": 4096 }
        }
        // ... smart-35b, turbo-9b, turbo-9b-long, turbo-9b-xxl
      }
    }
  }
}
```

Why these keys:

- `providers` + `package` + `settings` is the v2 schema (`npm`/`options`/`provider` are still
  accepted and normalized, but do not mix both styles for one provider).
- `capabilities.tools = true` is correct: the Ornith chat template ships a `<tool_call>` section
  (checked in the GGUF metadata), and llama-server parses it.
- `body` matches the mode's measured sampling (0.7 for Smart, 0.6 for Turbo). The proxy forwards
  `/v1` bodies verbatim, so sampling must come from the client.
- `headerTimeout` covers the first cold load, which can take minutes for `smart-35b` on 8 GB.
- No `limit` on tokens/cost: everything is local, there is nothing to bill.

Apply it:

```powershell
# recommended: additive merge, keeps your current default model and plugins
powershell -ExecutionPolicy Bypass -File scripts\opencode_integration.ps1 -WhatIf
powershell -ExecutionPolicy Bypass -File scripts\opencode_integration.ps1

# or as the only config, on a machine with no existing OpenCode setup
Copy-Item docs\integration\opencode.local.json "$env:USERPROFILE\.config\opencode\opencode.json"
```

The script writes `opencode.json.bak-lolik-<timestamp>` before any change, skips the write when
the provider is already identical, and rolls back with `-Restore`. It removes the legacy
`provider.lolik` entry written by older versions of the script. It does **not** change your
default model unless you pass `-SetDefault`.

The script copies the key from `apikey.txt` into the config, because OpenCode resolves
`{env:...}` when its background server starts and would miss a variable set later. The sample
file keeps `{env:LOLIK_API_KEY}` so the file itself is safe to commit; pick one style, do not
rely on both.

The script edits strict JSON. If your `opencode.json` is really JSONC (comments or trailing
commas), merge the provider block by hand instead, then run the check script.

## 4. Compaction (and why it does not run twice)

OpenCode v2 settings, defaults shown:

| Setting | Default | Meaning |
|---|---|---|
| `compaction.auto` | `true` | Compact automatically near the window, and retry once on a "too long" rejection |
| `compaction.background` | `true` | Pre-write the summary as the window fills (costs extra requests) |
| `compaction.keep.tokens` | `15000` | Recent conversation kept verbatim beside the summary |
| `compaction.buffer` | `"15%"` | Room kept free before compacting |

The trigger is `min(limit.input, limit.context) - buffer`. On small windows the reserve shrinks
below 16k, so an 8k model does not compact at token 0. `keep.tokens` larger than the window is
handled: only the latest exchange is kept beside the summary. For an 8k window that means most
of the conversation is summarized, which is expected; prefer `turbo-9b-balanced` for agent
work.

`settings.compaction.type = "summary"` forces OpenCode's own summarizer. `native` asks the
provider for a compaction endpoint, which llama.cpp does not expose, so `native` would fail.

There is no double compaction, by design:

- LolikLLM Compact (`studio/.../Services/Context/CompactionService.cs`) only rewrites Studio's
  *derived* context for Studio chats. It is not wired into `/v1`; `/v1` bodies are forwarded
  verbatim (`docs/CONTEXT_ENGINE.md`, principle 2).
- OpenCode sessions live in OpenCode's database. Studio never sees them and cannot compact
  them. OpenCode compacts its own history with its own summary.
- So: leave `compaction.auto` on for OpenCode, and do not add backend-side auto-compaction to
  `/v1` later without turning one of the two off.

`background: true` on a local model buys latency at the cost of an extra generation every time
it runs. If the machine is busy, set `"background": false` and accept a pause when the window
fills.

## 5. Cache and token accounting

- Do not invent cached tokens. The sample config enables no explicit caching; OpenCode only
  displays numbers the provider actually reports.
- llama.cpp reuses the longest common prefix automatically and reports real numbers in
  `usage.prompt_tokens_details.cached_tokens`. Those totals are not comparable with Studio's
  per-chat counters; do not add the two.
- Prompt-prefix reuse is why the config keeps a stable system prompt and a fixed temperature;
  editing early messages invalidates the prefix and makes the next turn slow.
- Switching model mid-session changes the loaded mode, drops the runner's prefix cache and can
  take minutes on this GPU. Start a new session instead.

## 6. Verification

1. Start LolikLLM Studio and load a mode (any of the five). First load is slow.

2. Compare the API with the config:

   ```powershell
   powershell -ExecutionPolicy Bypass -File docs\integration\check_api_models.ps1
   ```

   It prints `id`, `x-lolik-context`, `x-lolik-max-context`, loaded/active flags, and fails on
   missing models or context mismatches. Experimental modes only appear when enabled in Studio
   and the fit planner accepts them.

3. OpenCode sees the provider:

   ```powershell
   opencode models | findstr lolik
   ```

4. One tiny end-to-end call (safe, short):

   ```powershell
   opencode run -m lolik/turbo-9b-balanced "Reply with exactly: ok"
   ```

   If it answers `ok`, streaming, auth and the model ID all work. A full agent task is the real
   test after that.

If the backend was started with `--test-mode`, the proxy accepts requests but refuses to load a
model (`Model loading is disabled in test mode`). That is a test instance, not a config problem:
start the normal backend before running the smoke test.

`/v1/models` currently advertises limits only in vendor fields (`x-lolik-context`,
`x-lolik-max-context`, `x-lolik-kv-cache`). Generic clients ignore them, which is why the limits
are duplicated in the OpenCode config. Adding standard `context_length` and `max_model_len`
fields would remove that duplication; that is a backend change, not done here.

## 7. Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `401 invalid_api_key` | Key differs from `apikey.txt`, or another backend instance holds 8090 with its own key (a dev build started with `--urls`). Stop it or use its key. |
| Connection refused | Backend not running. Start LolikLLM Studio; 8090 is the control listener. |
| Model missing in `opencode models` | Provider not applied, or config JSON invalid (`opencode debug config`). |
| Model listed but request fails `model_not_found` | Mode disabled in Studio, or experimental mode not enabled/fitting. |
| `context_length_exceeded` | `limit.context` above the mode's real context; re-run the check script. |
| Compaction fails or repeats | Window too small for the summary (`turbo-9b`), or `compaction.type` set to `native`. Use `summary` and `turbo-9b-balanced`. |
| Very slow first token | Cold model load, especially `smart-35b`. Increase `headerTimeout`; do not retry, a second request queues behind the first. |
| Tokens counted twice in stats | Studio stats and OpenCode stats are separate counters. Studio shows `/v1` traffic too; compare one of them, not their sum. |
