# Start llama-server with a config, measure decode throughput, stop. One run = one JSON row.
# Usage:
#   powershell -File scripts\probe.ps1 -Name "base-ncmoe36" -Args @("--n-cpu-moe","36") -Suite dialog,code -Tokens 96
param(
    [Parameter(Mandatory=$true)][string]$Name,
    [string[]]$Args = @(),
    [string]$Suite = 'dialog,code',
    [int]$Tokens = 96,
    [int]$Repeat = 1,
    [int]$Port = 8085,
    [string]$Model = 'E:\lolik LLM\models\ornith\Ornith-1.5-35B-A3B-Q4_K_M.gguf',
    [string]$Server = 'E:\lolik LLM\core\build\bin\llama-server.exe',
    [int]$Ctx = 4096,
    [int]$NGpuLayers = 99,
    [int]$Threads = 6,
    [int]$Batch = 2048,
    [int]$UBatch = 512,
    [int]$WaitSec = 240,
    # When set, run the coding-edit benchmark against this file instead of bench.mjs.
    [string]$EditContext = '',
    [string]$EditTask = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $logDir, (Join-Path $root 'results') | Out-Null
$log = Join-Path $logDir "srv-$Name.log"
Remove-Item $log -ErrorAction SilentlyContinue

$argv = @(
    '-m', $Model, '-c', "$Ctx", '-ngl', "$NGpuLayers", '-t', "$Threads",
    '-b', "$Batch", '-ub', "$UBatch", '--host', '127.0.0.1', '--port', "$Port",
    '--jinja', '--metrics', '--no-webui', '-fa', 'on'
) + $Args
$quoted = $argv | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }

Write-Host "== start $Name =="
$p = Start-Process -FilePath $Server -ArgumentList ($quoted -join ' ') -RedirectStandardOutput $log -RedirectStandardError "$log.err" -PassThru -WindowStyle Hidden
$ok = $false
for ($i = 0; $i -lt $WaitSec; $i++) {
    Start-Sleep -Seconds 1
    if ($p.HasExited) { break }
    try { $r = Invoke-RestMethod "http://127.0.0.1:$Port/health" -TimeoutSec 2; if ($r.status -eq 'ok') { $ok = $true; break } } catch {}
}
if (-not $ok) {
    if (-not $p.HasExited) { $p.Kill($true) }
    Write-Host "SERVER FAILED TO START"
    Get-Content "$log.err" -Tail 12
    throw "probe failed: server did not start"
}
$loadSec = $i + 1

# peak VRAM
$vram = (nvidia-smi --query-gpu=memory.used,memory.total --format=csv,noheader,nounits) -split ','
$row = [ordered]@{ name = $Name; ts = (Get-Date).ToString('o'); args = ($Args -join ' ');
                   ctx = $Ctx; ngl = $NGpuLayers; threads = $Threads; batch = $Batch; ubatch = $UBatch;
                   loadSec = $loadSec; vramUsedMb = [int]$vram[0]; vramTotalMb = [int]$vram[1] }

try {
    if ($EditContext) {
        $benchOut = & node "$root\benchmarks\bench_edit.mjs" --url "http://127.0.0.1:$Port/v1" --model ornith --profile $Name --tokens $Tokens --repeat $Repeat --context $EditContext --task $EditTask 2>&1
    } else {
        $benchOut = & node "$root\benchmarks\bench.mjs" --url "http://127.0.0.1:$Port/v1" --model ornith --profile $Name --tokens $Tokens --repeat $Repeat --suite $Suite 2>&1
    }
    $benchOut | ForEach-Object { Write-Host $_ }
    $jsonPath = ($benchOut | Where-Object { $_ -like 'written *' } | Select-Object -Last 1) -replace '^written\s+', ''
    if ($jsonPath -and (Test-Path (Join-Path $root $jsonPath))) {
        $j = Get-Content (Join-Path $root $jsonPath) -Raw | ConvertFrom-Json
        $row.benchFile = $jsonPath
        if ($EditContext) {
            # bench_edit writes a flat result instead of per-suite stats
            $row["decodeTps_edit"] = $j.decodeTps
            $row["acceptRate_edit"] = $j.acceptRate
            $row["genTokens_edit"] = $j.runs[0].genTokens
            $row["prefillTps_edit"] = $j.runs[0].prefillTps
        } else {
            foreach ($k in $j.suites.PSObject.Properties.Name) {
                $row["decodeTps_$k"] = $j.suites.$k.decodeTps.median
                $row["prefillTps_$k"] = $j.suites.$k.prefillTps.median
                $row["ttftMs_$k"] = $j.suites.$k.ttftMs.median
            }
        }
    }
} finally {
    if (-not $p.HasExited) { $p.Kill($true); $p.WaitForExit(10000) | Out-Null }
}

$line = ($row.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join '; '
Add-Content (Join-Path $root 'results\probe-log.txt') $line
$row | ConvertTo-Json -Compress | Add-Content (Join-Path $root 'results\probe.jsonl')
Write-Host $line
