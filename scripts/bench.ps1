param(
    [string]$Name = 'bench',
    [int]$Ngl = 99,
    [int]$NCmoe = 32,
    [int]$Cache = 2560,
    [double]$Share = 0.5,
    [string]$LoadMode = 'auto',
    [string]$FlashAttn = 'on',
    [int]$Threads = 6,
    [int]$Tokens = 128,
    [int]$Depth = 0,
    [int]$Reps = 2,
    [string]$KvType = 'f16',
    [string[]]$Extra = @()
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin  = Join-Path $root 'core\build\bin'
$model = Join-Path $root 'models\ornith\Ornith-1.5-35B-A3B-Q4_K_M.gguf'
$resDir = Join-Path $root 'results'
New-Item -ItemType Directory -Force -Path $resDir | Out-Null

$env:LOLIK_MOE_CACHE_MIB = "$Cache"
$env:LOLIK_MOE_CACHE_CPU_SHARE = "$Share"

$args = @(
    '-m', $model,
    '-ngl', "$Ngl",
    '-ncmoe', "$NCmoe",
    '-n', "$Tokens",
    '-p', '0',
    '-d', "$Depth",
    '-r', "$Reps",
    '-t', "$Threads",
    '-fa', $FlashAttn,
    '-ctk', $KvType, '-ctv', $KvType,
    '-lm', $LoadMode,
    '--no-warmup',
    '-o', 'jsonl'
) + $Extra

$out = & (Join-Path $bin 'llama-bench.exe') @args 2> (Join-Path $root "logs\bench-$Name.err")
$json = ($out | Where-Object { $_ -match '^\s*\{' }) -join "`n"
if (-not $json) { throw "no json output; see logs\bench-$Name.err" }
$rows = $json -split "`n" | ForEach-Object { $_ | ConvertFrom-Json }
$record = [ordered]@{
    name    = $Name
    at      = (Get-Date).ToString('s')
    ngl     = $Ngl
    ncmoe   = $NCmoe
    cacheMb = $Cache
    share   = $Share
    load    = $LoadMode
    fa      = $FlashAttn
    threads = $Threads
    tokens  = $Tokens
    depth   = $Depth
    kv      = $KvType
    tests   = @()
}
foreach ($r in $rows) {
    $record.tests += [ordered]@{ test = $r.test; n_prompt = $r.n_prompt; n_gen = $r.n_gen; avg_ts = $r.avg_ts; std_ts = $r.std_ts }
}
$line = ($record | ConvertTo-Json -Depth 5 -Compress)
Add-Content -Path (Join-Path $resDir 'bench.jsonl') -Value $line -Encoding utf8

$tg = $rows | Where-Object { $_.n_gen -gt 0 } | Select-Object -First 1
if ($tg) { "{0,-28} tg={1,7:N2} t/s  (std {2:N2})" -f $Name, $tg.avg_ts, $tg.std_ts } else { "$Name : no gen result" }
