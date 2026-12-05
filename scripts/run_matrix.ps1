# Stage-1 exploration matrix: find the best offload/thread/batch configuration.
# Each row is a probe run; results append to results/probe.jsonl.
param(
    [string]$Only = '',
    [int]$Tokens = 96,
    [int]$Repeat = 1,
    [string]$Suite = 'dialog,code'
)
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot

$configs = @(
    @{ n='e0-base-ncmoe40';   a=@('--n-cpu-moe','40'); t=6;  b=2048; ub=512 },
    @{ n='e1-ncmoe36';        a=@('--n-cpu-moe','36'); t=6;  b=2048; ub=512 },
    @{ n='e2-ncmoe32';        a=@('--n-cpu-moe','32'); t=6;  b=2048; ub=512 },
    @{ n='e3-ncmoe30';        a=@('--n-cpu-moe','30'); t=6;  b=2048; ub=512 },
    @{ n='e4-ncmoe40-t8';     a=@('--n-cpu-moe','40'); t=8;  b=2048; ub=512 },
    @{ n='e5-ncmoe40-t12';    a=@('--n-cpu-moe','40'); t=12; b=2048; ub=512 },
    @{ n='e6-ncmoe40-nommap'; a=@('--n-cpu-moe','40','--load-mode','none'); t=6; b=2048; ub=512 },
    @{ n='e7-ncmoe36-nommap'; a=@('--n-cpu-moe','36','--load-mode','none'); t=6; b=2048; ub=512 }
)

foreach ($c in $configs) {
    if ($Only -and $c.n -notlike "*$Only*") { continue }
    Write-Host "`n===== $($c.n) ====="
    $argList = @($c.a)
    try {
        & (Join-Path $root 'scripts\probe.ps1') -Name $c.n -Args $argList -Tokens $Tokens -Repeat $Repeat -Suite $Suite -Threads $c.t -Batch $c.b -UBatch $c.ub
    } catch {
        Write-Host "FAILED $($c.n): $($_.Exception.Message)"
        Add-Content (Join-Path $root 'results\probe-log.txt') "name=$($c.n);FAILED=$($_.Exception.Message)"
    }
    Start-Sleep -Seconds 3
}
Write-Host "`nmatrix done"
