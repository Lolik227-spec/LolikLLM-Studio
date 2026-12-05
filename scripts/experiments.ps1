# LolikLLM staged experiment runner.
# Stage A: find the best CPU/GPU expert split (--n-cpu-moe) with a fixed VRAM budget.
# Stage B: tune the MoE cache (size + CPU share) at the best split.
# Stage C: tune threads, KV cache type, mmap.
# Stage D: speculative decoding with DFlash2 (only if it actually helps).
#
# Usage:
#   powershell -File scripts\experiments.ps1 -Stage a
#   powershell -File scripts\experiments.ps1 -Stage b -BestNcmoe 34
#   powershell -File scripts\experiments.ps1 -Stage c -BestNcmoe 34 -CacheMib 2560
#   powershell -File scripts\experiments.ps1 -Stage d -BestNcmoe 34 -CacheMib 2560
param(
    [Parameter(Mandatory=$true)][ValidateSet('a','b','c','d')][string]$Stage,
    [int]$BestNcmoe = 34,
    [int]$CacheMib = 2560,
    [int]$Tokens = 128,
    [string]$Suite = 'dialog',
    [string]$Only = ''
)
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$probe = Join-Path $root 'scripts\probe.ps1'
$draft = 'E:\lolik LLM\models\dflash2\Ornith-DFlash2-F16.gguf'

function Run($name, [string[]]$extra, [int]$threads = 6, [int]$batch = 2048, [int]$ubatch = 512) {
    if ($Only -and $name -notlike "*$Only*") { return }
    Write-Host "`n===== $name ====="
    try {
        & $probe -Name $name -Args $extra -Tokens $Tokens -Repeat 1 -Suite $Suite -Threads $threads -Batch $batch -UBatch $ubatch -WaitSec 300
    } catch {
        Write-Host "FAILED ${name}: $($_.Exception.Message)"
        Add-Content (Join-Path $root 'results\probe-log.txt') "name=$name;FAILED=$($_.Exception.Message)"
    }
    Start-Sleep -Seconds 4
}

switch ($Stage) {
    'a' {
        # Experts are ~0.48 GB per layer. 40 = every layer on CPU (max cache room).
        foreach ($n in 40, 38, 36, 34, 32, 30, 28) {
            Run "a-ncmoe$n" @('--n-cpu-moe', "$n", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5')
        }
    }
    'b' {
        foreach ($mib in 0, 1536, 2560, 3584, 4608) {
            Run "b-ncmoe$BestNcmoe-cache$mib" @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$mib")
        }
        foreach ($share in 0.0, 0.5, 0.9) {
            Run "b-ncmoe$BestNcmoe-cache$CacheMib-share$share" @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', "$share")
        }
    }
    'c' {
        foreach ($t in 6, 8, 12) {
            Run "c-threads$t" @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5') -threads $t
        }
        Run "c-kv-q8"  @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5', '--cache-type-k', 'q8_0', '--cache-type-v', 'q8_0')
        Run "c-kv-f16" @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5', '--cache-type-k', 'f16', '--cache-type-v', 'f16')
        Run "c-mmap-on"  @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5')
        Run "c-mmap-off" @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5', '--load-mode', 'none')
    }
    'd' {
        if (-not (Test-Path $draft)) { throw "draft model missing: $draft" }
        foreach ($nmax in 3, 5, 7) {
            Run "d-dflash-nmax$nmax" @('--n-cpu-moe', "$BestNcmoe", '--moe-cache-mib', "$CacheMib", '--moe-cache-cpu-share', '0.5',
                '--spec-type', 'draft-dflash2', '-md', $draft, '--spec-draft-n-max', "$nmax", '-ngld', '99', '--spec-draft-ngl', '99')
        }
    }
}
Write-Host "`nstage $Stage done"
