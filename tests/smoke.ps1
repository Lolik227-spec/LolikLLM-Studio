# Smoke tests for LolikBackend control API.
# Usage: pwsh -File tests\smoke.ps1 [-Base http://127.0.0.1:8090] [-PublicPort 18099]
# Run against a --test-mode instance with LOLIK_DATA_DIR pointed at a throwaway folder.
param(
    [string]$Base = 'http://127.0.0.1:8090',
    [string]$PublicPort = ''
)

$ErrorActionPreference = 'Continue'
# Windows PowerShell 5.1 does not load System.Net.Http by default (used by the SSE check).
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch {}
$fail = 0

function Check($name, $script) {
    try {
        $r = & $script
        if ($null -eq $r) { throw 'empty response' }
        $json = $r | ConvertTo-Json -Compress -Depth 6
        if ($null -eq $json) { $json = [string]$r }
        Write-Host ("PASS  {0}  {1}" -f $name, $json.Substring(0, [Math]::Min(160, $json.Length)))
    } catch {
        Write-Host ("FAIL  {0}  {1}" -f $name, $_.Exception.Message)
        $script:fail++
    }
}

function ExpectStatus($name, $script, [int]$status) {
    try {
        & $script | Out-Null
        throw "expected HTTP $status, got success"
    } catch {
        $code = $null
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
        elseif ($_.Exception.Message -match '(\d{3})') { $code = [int]$Matches[1] }
        if ($code -ne $status) { throw "expected HTTP $status, got $code ($($_.Exception.Message))" }
        @{ status = $status }
    }
}

# --- Control API ---------------------------------------------------------
Check 'GET /api/health' { Invoke-RestMethod "$Base/api/health" -TimeoutSec 5 }
Check 'GET /api/system' { Invoke-RestMethod "$Base/api/system" -TimeoutSec 5 }
Check 'GET /api/models' { Invoke-RestMethod "$Base/api/models" -TimeoutSec 10 }
Check 'GET /api/profiles' { Invoke-RestMethod "$Base/api/profiles" -TimeoutSec 5 }
Check 'GET /api/settings' { Invoke-RestMethod "$Base/api/settings" -TimeoutSec 5 }
Check 'GET /api/server/status' { Invoke-RestMethod "$Base/api/server/status" -TimeoutSec 5 }
Check 'GET /api/download' { Invoke-RestMethod "$Base/api/download" -TimeoutSec 5 }
Check 'GET /api/autotune/status' { Invoke-RestMethod "$Base/api/autotune/status" -TimeoutSec 5 }
Check 'GET /api/bench/runs' { Invoke-RestMethod "$Base/api/bench/runs" -TimeoutSec 5 }
Check 'GET /api/logs' { Invoke-RestMethod "$Base/api/logs?limit=5" -TimeoutSec 5 }
Check 'GET /api/metrics' { Invoke-RestMethod "$Base/api/metrics" -TimeoutSec 5 }

Check 'GET /api/metrics/stream (SSE framing)' {
    $client = [System.Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromSeconds(8)
    try {
        $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$Base/api/metrics/stream")
        $resp = $client.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        if (-not $resp.IsSuccessStatusCode) { throw "HTTP $([int]$resp.StatusCode)" }
        $type = $resp.Content.Headers.ContentType.MediaType
        if ($type -ne 'text/event-stream') { throw "wrong content-type: $type" }
        $stream = $resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $reader = [System.IO.StreamReader]::new($stream)
        try {
            $line = $reader.ReadLine()
            if ($line -notlike 'data: *') { throw "first line is not an SSE data frame: $line" }
            $payload = ($line.Substring(5)).Trim() | ConvertFrom-Json
            if ($null -eq $payload.ts) { throw 'metric sample missing ts' }
            @{ firstLine = $line.Substring(0, [Math]::Min(80, $line.Length)); ts = [string]$payload.ts }
        } finally {
            $reader.Dispose(); $resp.Dispose()
        }
    } finally { $client.Dispose() }
}

Check 'POST /api/model/import missing file -> 404' {
    ExpectStatus 'import-missing' { Invoke-RestMethod "$Base/api/model/import" -Method Post -ContentType 'application/json' -Body '{"path":"Z:\\definitely-not-here.gguf"}' -TimeoutSec 5 } 404
}

Check 'POST /api/model/load unknown model -> 404' {
    ExpectStatus 'load-unknown' { Invoke-RestMethod "$Base/api/model/load" -Method Post -ContentType 'application/json' -Body '{"modelId":"no-such-model"}' -TimeoutSec 5 } 404
}

Check 'POST /api/model/load is blocked in test mode -> 409' {
    ExpectStatus 'load-testmode' { Invoke-RestMethod "$Base/api/model/load" -Method Post -ContentType 'application/json' -Body '{}' -TimeoutSec 5 } 409
}

Check 'POST /api/model/unload' {
    $r = Invoke-RestMethod "$Base/api/model/unload" -Method Post -TimeoutSec 10
    if (-not $r.ok) { throw 'unload did not return ok' }
    $r
}

# --- Profiles CRUD (throwaway data dir when run as documented) -----------
Check 'POST/GET/PUT/DELETE /api/profiles' {
    $body = @{
        modelId = 'smoke-model'
        name    = 'Smoke Balanced'
        mode    = 'balanced'
        args    = @{ nGpuLayers = 99; threads = 6; batch = 2048; ubatch = 512; contextSize = 8192; cacheTypeK = 'q8_0'; cacheTypeV = 'q8_0'; flashAttn = 'on'; mmap = $true }
    } | ConvertTo-Json -Depth 6
    $created = Invoke-RestMethod "$Base/api/profiles" -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 5
    if (-not $created.id) { throw 'profile create returned no id' }

    $putBody = @{ modelId = 'smoke-model'; name = 'Smoke Turbo'; mode = 'turbo'; args = @{ nGpuLayers = 99; threads = 8; batch = 2048; ubatch = 512; contextSize = 8192 } } | ConvertTo-Json -Depth 6
    $updated = Invoke-RestMethod "$Base/api/profiles/$($created.id)" -Method Put -ContentType 'application/json' -Body $putBody -TimeoutSec 5
    if ($updated.mode -ne 'turbo') { throw "profile did not update (mode=$($updated.mode))" }

    $list = Invoke-RestMethod "$Base/api/profiles" -TimeoutSec 5
    if (-not ($list.profiles | Where-Object { $_.id -eq $created.id })) { throw 'profile missing from list' }

    $deleted = Invoke-RestMethod "$Base/api/profiles/$($created.id)" -Method Delete -TimeoutSec 5
    if (-not $deleted.ok) { throw 'profile delete failed' }
    @{ id = $created.id; mode = $updated.mode; deleted = $deleted.ok }
}

# --- API key -------------------------------------------------------------
Check 'POST /api/apikey/rotate' {
    $r = Invoke-RestMethod "$Base/api/apikey/rotate" -Method Post -TimeoutSec 5
    if (-not $r.apiKey -or $r.apiKey.Length -lt 16) { throw 'bad key' }
    $global:LolikTestKey = $r.apiKey
    $r
}

Check 'GET /api/apikey returns mask only' {
    $r = Invoke-RestMethod "$Base/api/apikey" -TimeoutSec 5
    if (-not $r.masked) { throw 'empty mask' }
    if ($r.PSObject.Properties.Name -contains 'apiKey') { throw 'full key leaked by GET /api/apikey' }
    $r
}

Check 'GET /api/logs never contains the full API key' {
    $logs = Invoke-RestMethod "$Base/api/logs?limit=2000" -TimeoutSec 5
    $text = ($logs.entries | ForEach-Object { $_.msg }) -join "`n"
    if ($global:LolikTestKey -and $text.Contains($global:LolikTestKey)) { throw 'full key found in logs' }
    if ($text -match 'sk-lolik-[0-9a-fA-F]{16,}') { throw 'unmasked key pattern found in logs' }
    @{ entries = @($logs.entries).Count; redacted = $true }
}

if ($global:LolikTestKey) {
    $headers = @{ Authorization = "Bearer $($global:LolikTestKey)" }

    Check 'GET /v1/models with key' {
        Invoke-RestMethod "$Base/v1/models" -Headers $headers -TimeoutSec 10
    }
    Check 'GET /v1/models without key is 401' {
        ExpectStatus 'v1-noauth' { Invoke-RestMethod "$Base/v1/models" -TimeoutSec 5 } 401
    }
    Check 'GET /v1/models with wrong key is 401' {
        ExpectStatus 'v1-badkey' { Invoke-RestMethod "$Base/v1/models" -Headers @{ Authorization = 'Bearer sk-lolik-wrong' } -TimeoutSec 5 } 401
    }
    Check 'POST /v1/chat/completions with no model -> 503' {
        ExpectStatus 'v1-nomodel' {
            Invoke-RestMethod "$Base/v1/chat/completions" -Method Post -Headers $headers -ContentType 'application/json' `
                -Body '{"model":"smoke","messages":[{"role":"user","content":"hi"}]}' -TimeoutSec 10
        } 503
    }

    if ($PublicPort) {
        Check 'POST /api/server/start (public listener)' {
            Invoke-RestMethod "$Base/api/server/start" -Method Post -ContentType 'application/json' `
                -Body (@{ port = [int]$PublicPort; lan = $false; apiKey = $global:LolikTestKey } | ConvertTo-Json) -TimeoutSec 10
        }
        Check 'GET /v1/models on public listener with key' {
            Invoke-RestMethod "http://127.0.0.1:$PublicPort/v1/models" -Headers $headers -TimeoutSec 10
        }
        Check 'GET /v1/models on public listener without key is 401' {
            ExpectStatus 'public-noauth' { Invoke-RestMethod "http://127.0.0.1:$PublicPort/v1/models" -TimeoutSec 5 } 401
        }
        Check 'POST /api/server/stop' {
            Invoke-RestMethod "$Base/api/server/stop" -Method Post -TimeoutSec 10
        }
    }
}

Write-Host "`n$fail failure(s)"
exit $fail
