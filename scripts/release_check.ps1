# Minimal end-to-end release check for LolikLLM Studio.
# Starts the built backend, activates each mode through the real control API (so the shipped
# args and the draft verification are exercised), runs one warm-up and one short generation per
# mode, then reports the server's own timings.
#
# Usage: pwsh -NoProfile -File scripts\release_check.ps1 [-Tokens 128] [-Modes turbo-balanced,smart]

param(
    [int]$Tokens = 128,
    [string[]]$Modes = @('turbo-balanced', 'smart')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$base = 'http://127.0.0.1:8090'
$exe = Join-Path $root 'server\LolikBackend\bin\Debug\net10.0\LolikBackend.exe'

if (-not (Test-Path $exe)) { throw "backend not built: $exe" }
if (Get-NetTCPConnection -LocalPort 8090 -State Listen -ErrorAction SilentlyContinue) {
    throw 'port 8090 is already in use; stop the running backend first'
}

$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $logDir, (Join-Path $root 'results') | Out-Null
$log = Join-Path $logDir 'release-check-backend.log'

# Isolated data dir: the release check must not touch the installed app's settings or API key,
# and it must not require the user's API key for the loopback OpenAI endpoint.
$env:LOLIK_DATA_DIR = Join-Path $env:TEMP "lolik-release-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Force -Path $env:LOLIK_DATA_DIR | Out-Null

# The apphost resolves the shared runtime through DOTNET_ROOT; the login shell may point it at an
# older runtime root that has no .NET 10.
if (Test-Path 'C:\Program Files\dotnet\shared\Microsoft.NETCore.App') {
    $env:DOTNET_ROOT = 'C:\Program Files\dotnet'
}

$p = Start-Process -FilePath $exe -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput $log -RedirectStandardError "$log.err"

function Wait-Health([int]$seconds, [string]$path = '/api/health') {
    for ($i = 0; $i -lt $seconds * 2; $i++) {
        if ($script:p.HasExited) { return $false }
        Start-Sleep -Milliseconds 500
        try {
            $h = Invoke-RestMethod "$base$path" -TimeoutSec 2
            if ($null -ne $h) { return $true }
        } catch { }
    }
    return $false
}

function Activate([string]$id, [int]$context = 0) {
    $url = if ($context -gt 0) { "$base/api/modes/$id/activate?context=$context" } else { "$base/api/modes/$id/activate" }
    try {
        Invoke-RestMethod $url -Method Post -ContentType 'application/json' -Body '{}' -TimeoutSec 30 | Out-Null
    } catch {
        $detail = ''
        try { $detail = $_.ErrorDetails.Message } catch { }
        return @{ error = $_.Exception.Message; detail = $detail }
    }

    $deadline = (Get-Date).AddMinutes(12)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        $job = Invoke-RestMethod "$base/api/modes/job" -TimeoutSec 10
        if ($job.running) { continue }
        if ($job.error) { return @{ error = $job.error; detail = $job.phase } }
        if ($job.success -eq $true) { return $job }
        if ($job.success -eq $false) { return @{ error = 'activation reported failure'; detail = $job.phase } }
        # no job yet (Accepted but not started)
        if ($job.phase -ne 'idle') { continue }
    }
    return @{ error = 'activation timed out' }
}

function MeasureMode([string]$id, [string]$label) {
    $act = Activate $id
    if ($act.error) {
        # Same flow as the GUI: a mode whose declared context does not fit at the current VRAM
        # returns needs_user_choice with a suggested context; accept it once and retry.
        $suggested = 0
        try {
            $j = $act.detail | ConvertFrom-Json
            $code = if ($j.error.code) { $j.error.code } else { $j.code }
            if ($code -eq 'needs_user_choice' -and $j.suggestedContext) { $suggested = [int]$j.suggestedContext }
        } catch { }
        if ($suggested -gt 0) {
            Write-Host ("{0}: accepting suggested context {1}" -f $label, $suggested)
            $act = Activate $id $suggested
        }
    }
    if ($act.error) {
        Write-Host ("{0}: ACTIVATION FAILED - {1} {2}" -f $label, $act.error, $act.detail)
        return [ordered]@{ mode = $id; label = $label; error = "$($act.error) $($act.detail)" }
    }

    $rt = Invoke-RestMethod "$base/api/runtime" -TimeoutSec 10
    $mode = Invoke-RestMethod "$base/api/active" -TimeoutSec 10

    $keyFile = Join-Path $env:LOLIK_DATA_DIR 'apikey.txt'
    $apiKey = if (Test-Path $keyFile) { (Get-Content $keyFile -Raw).Trim() } else { '' }
    $auth = if ($apiKey) { @{ Authorization = "Bearer $apiKey" } } else { @{} }

    $warmBody = '{"model":"x","messages":[{"role":"user","content":"Say hi in one short sentence."}],"max_tokens":24,"temperature":0}'
    try { Invoke-RestMethod "$base/v1/chat/completions" -Method Post -ContentType 'application/json' -Headers $auth -Body $warmBody -TimeoutSec 900 | Out-Null } catch { }

    $vram = (nvidia-smi --query-gpu=memory.used,memory.free --format=csv,noheader,nounits) -split ','
    $bench = Join-Path $root 'benchmarks\bench.mjs'
    $benchArgs = @($bench, '--url', "$base/v1", '--model', 'x', '--profile', "release-$id", '--tokens', "$Tokens", '--suite', 'dialog')
    if ($apiKey) { $benchArgs += @('--key', $apiKey) }
    $out = & node @benchArgs 2>&1
    $benchFile = ($out | Select-String 'written (.+\.json)').Matches.Groups[1].Value
    if (-not $benchFile) { throw "bench did not write a file: $($out | Select-Object -Last 5)" }
    $j = Get-Content (Join-Path $root $benchFile) -Raw | ConvertFrom-Json
    $suite = $j.suites.dialog
    if ($null -eq $suite.decodeTps) { throw "bench produced no decode timing: $($suite.runs | ConvertTo-Json -Compress)" }

    $result = [ordered]@{
        mode           = $id
        label          = $label
        contextSize    = $mode.contextSize
        kvCacheType    = $mode.kvCacheType
        draftRequested = $mode.draftRequested
        draftActive    = $mode.draftActive
        draftFallback  = $mode.draftFallback
        draftReason    = $mode.draftReason
        decodeTps      = [math]::Round($suite.decodeTps.median, 1)
        prefillTps     = [math]::Round($suite.prefillTps.median, 0)
        vramUsedMb     = [int]$vram[0]
        vramFreeMb     = [int]$vram[1]
        runtimeDraft   = $rt.draftActive
    }
    Write-Host ("{0}: decode {1} t/s, prefill {2} t/s, draft requested={3} active={4} fallback={5}, VRAM {6}/{7} MiB" -f `
        $label, $result.decodeTps, $result.prefillTps, $result.draftRequested, $result.draftActive,
        $result.draftFallback, $result.vramUsedMb, $result.vramFreeMb)
    if (-not $result.draftActive -and $result.draftRequested) {
        Write-Host ("  draft reason: {0}" -f $result.draftReason)
    }
    return $result
}

try {
    if (-not (Wait-Health 60)) { throw "backend did not become healthy; see $log.err" }

    $rows = @()
    foreach ($m in $Modes) {
        $rows += MeasureMode $m $m
    }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $file = Join-Path $root "results\release-check-$stamp.json"
    $rows | ConvertTo-Json -Depth 6 | Set-Content $file -Encoding UTF8
    Write-Host "written $file"
}
finally {
    if (-not $p.HasExited) { $p.Kill($true); $p.WaitForExit(15000) | Out-Null }
}
