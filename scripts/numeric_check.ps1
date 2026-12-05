# Greedy equivalence check: the same prompt must produce the same tokens on the old and new engine.
# Numeric changes in a kernel path (MMQ vs MMVQ) are acceptable only when they do not change the
# greedy continuation. Two loads, no benchmark.
param(
    [string]$Prompt = "List the numbers from 1 to 60, one per line, no other text.",
    [int]$MaxTokens = 96
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$new = Join-Path $root 'core\build\bin\llama-server.exe'
$old = Join-Path $root 'dist\LolikLLM-1.0.0\engine\llama-server.exe'
if (-not (Test-Path $old)) { throw "old engine not found: $old" }

$model = Join-Path $root 'models\ornith9b\Ornith-1.5-9B-Q4_K_M.gguf'
$draft = Join-Path $root 'models\dflash9b\Ornith-1.5-9B-DFlash-Q4_K_M.gguf'

function RunOne([string]$exe, [string]$tag, [int]$port) {
    $log = Join-Path $root "logs\numeric-$tag.log"
    # Paths contain a space ("E:\lolik LLM"), so the argument list must be a quoted string.
    $argLine = ('-m "{0}" -c 8192 -ngl 99 -t 6 -b 2048 -ub 256 ' +
        '--host 127.0.0.1 --port {1} --no-webui --metrics -fa on ' +
        '--parallel 1 --cache-type-k q8_0 --cache-type-v q8_0 ' +
        '--no-context-shift --spec-type draft-dflash -md "{2}" --spec-draft-n-max 3') -f $model, $port, $draft
    $p = Start-Process -FilePath $exe -ArgumentList $argLine -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    try {
        $ok = $false
        for ($i = 0; $i -lt 300; $i++) {
            Start-Sleep -Milliseconds 500
            try { Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 2 | Out-Null; $ok = $true; break } catch { }
        }
        if (-not $ok) { throw "engine $tag did not start; see $log.err" }

        $body = @{
            model = 'x'
            messages = @(@{ role = 'user'; content = $Prompt })
            max_tokens = $MaxTokens
            temperature = 0
            chat_template_kwargs = @{ enable_thinking = $false }
        } | ConvertTo-Json -Depth 6
        $r = Invoke-RestMethod "http://127.0.0.1:$port/v1/chat/completions" -Method Post `
            -ContentType 'application/json' -Body $body -TimeoutSec 600
        return $r.choices[0].message.content
    }
    finally {
        if (-not $p.HasExited) { $p.Kill($true); $p.WaitForExit(15000) | Out-Null }
        Start-Sleep -Seconds 3
    }
}

$newText = RunOne $new 'new' 8087
$oldText = RunOne $old 'old' 8088

Set-Content (Join-Path $root 'logs\numeric-new.txt') $newText -Encoding UTF8
Set-Content (Join-Path $root 'logs\numeric-old.txt') $oldText -Encoding UTF8

$same = [string]::Equals($newText, $oldText, [StringComparison]::Ordinal)
Write-Host ("new engine chars={0}" -f $newText.Length)
Write-Host ("old engine chars={0}" -f $oldText.Length)
Write-Host ("greedy outputs identical: {0}" -f $same)
if (-not $same) {
    $n = [Math]::Min($newText.Length, $oldText.Length)
    $i = 0
    while ($i -lt $n -and $newText[$i] -eq $oldText[$i]) { $i++ }
    Write-Host ("first difference at char {0}" -f $i)
    Write-Host ("new: ...{0}..." -f $newText.Substring([Math]::Max(0, $i - 30), [Math]::Min(80, $newText.Length - [Math]::Max(0, $i - 30))))
    Write-Host ("old: ...{0}..." -f $oldText.Substring([Math]::Max(0, $i - 30), [Math]::Min(80, $oldText.Length - [Math]::Max(0, $i - 30))))
}
if (-not $same) { exit 2 }
