# Integrate the LolikLLM local API with OpenCode v2.
#
# Adds or updates provider "lolik" in the user's OpenCode config and leaves
# everything else untouched (default model, other providers, plugins).
# A timestamped backup is written before the first change.
#
#   scripts\opencode_integration.ps1                 # apply
#   scripts\opencode_integration.ps1 -WhatIf         # show what would change
#   scripts\opencode_integration.ps1 -SetDefault     # also make turbo-9b-balanced the default
#   scripts\opencode_integration.ps1 -Restore        # roll back to the newest backup
#
# The API key is read from %LOCALAPPDATA%\LolikLLM\apikey.txt unless -ApiKey is given,
# because the backend has authRequired=true by default.
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ConfigPath = "$env:USERPROFILE\.config\opencode\opencode.json",
    [string]$BaseUrl = 'http://127.0.0.1:8090/v1',
    [string]$ApiKey = '',
    [switch]$SetDefault,
    [switch]$Restore,
    [string]$BackupFile = ''
)
$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ConfigPath)) {
    throw "OpenCode config not found: $ConfigPath (start OpenCode once, or pass -ConfigPath)"
}

if ($Restore) {
    $b = if ($BackupFile) {
        Get-Item $BackupFile
    } else {
        Get-ChildItem "$ConfigPath.bak-lolik-*" -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
    }
    if (-not $b) { throw "no lolik backup found next to $ConfigPath" }
    Copy-Item $b.FullName $ConfigPath -Force
    Write-Host "restored $ConfigPath from $($b.FullName)"
    exit 0
}

if (-not $ApiKey) {
    $keyFile = Join-Path $env:LOCALAPPDATA 'LolikLLM\apikey.txt'
    if (Test-Path $keyFile) { $ApiKey = (Get-Content $keyFile -Raw).Trim() }
}
if (-not $ApiKey) {
    throw 'no API key: pass -ApiKey or start the Lolik API once (key is stored in %LOCALAPPDATA%\LolikLLM\apikey.txt)'
}

# Model ids and limits mirror server/LolikBackend/Modes/ModeCatalog.cs.
# context = mode ContextSize, output = mode MaxTokens, input = context - output.
$models = [ordered]@{
    'smart-35b'         = @{ ctx = 65536;  output = 4096; input = 61440;  temp = 0.7; name = 'Smart 35B (64k)' }
    'turbo-9b'          = @{ ctx = 8192;   output = 2048; input = 6144;   temp = 0.6; name = 'Turbo 9B (8k, fast)' }
    'turbo-9b-balanced' = @{ ctx = 32768;  output = 4096; input = 28672;  temp = 0.6; name = 'Turbo 9B Balanced (32k)' }
    'turbo-9b-long'     = @{ ctx = 65536;  output = 4096; input = 61440;  temp = 0.6; name = 'Turbo 9B Long (64k)' }
    'turbo-9b-xxl'      = @{ ctx = 131072; output = 4096; input = 126976; temp = 0.6; name = 'Turbo 9B XXL (128k, experimental)' }
}

$modelTable = [ordered]@{}
foreach ($id in $models.Keys) {
    $m = $models[$id]
    $modelTable[$id] = [ordered]@{
        name         = $m.name
        capabilities = [ordered]@{ tools = $true; input = @('text'); output = @('text') }
        body         = [ordered]@{ temperature = $m.temp; top_p = 0.95 }
        limit        = [ordered]@{ context = $m.ctx; input = $m.input; output = $m.output }
    }
}

$provider = [ordered]@{
    name     = 'LolikLLM (local)'
    package  = '@opencode/ai/providers/openai-compatible'
    settings = [ordered]@{
        baseURL       = $BaseUrl
        apiKey        = $ApiKey
        headerTimeout = 600000
        chunkTimeout  = 900000
        compaction    = [ordered]@{ type = 'summary' }
    }
    models   = $modelTable
}

$cfg = Get-Content $ConfigPath -Raw | ConvertFrom-Json

# Older versions of this script wrote the legacy `provider.lolik`. Drop it so two
# definitions of the same provider cannot disagree.
$legacyRemoved = $false
if ($cfg.provider -and $cfg.provider.PSObject.Properties.Name -contains 'lolik') {
    $legacyRemoved = $true
}

if (-not $cfg.providers) {
    $cfg | Add-Member -NotePropertyName providers -NotePropertyValue ([pscustomobject]@{}) -Force
}

$existing = $cfg.providers.lolik
$changed = $true
if ($existing) {
    $changed = ($existing | ConvertTo-Json -Depth 30 -Compress) -ne ($provider | ConvertTo-Json -Depth 30 -Compress)
}
$defaultChanged = $false
if ($SetDefault) {
    $defaultChanged = $cfg.model -ne 'lolik/turbo-9b-balanced'
}

if (-not $changed -and -not $defaultChanged -and -not $legacyRemoved) {
    Write-Host "provider 'lolik' is already up to date in $ConfigPath"
    exit 0
}

Write-Host "target : $ConfigPath"
Write-Host "baseURL: $BaseUrl"
Write-Host "models : $($models.Keys -join ', ')"
if ($legacyRemoved) { Write-Host 'change : remove legacy provider.lolik' }
if ($changed) { Write-Host 'change : add/update providers.lolik' }
if ($defaultChanged) { Write-Host 'change : default model -> lolik/turbo-9b-balanced' }

if (-not $PSCmdlet.ShouldProcess($ConfigPath, 'write OpenCode config')) {
    exit 0
}

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = "$ConfigPath.bak-lolik-$ts"
Copy-Item $ConfigPath $backup
Write-Host "backup -> $backup"

if ($legacyRemoved) { $cfg.provider.PSObject.Properties.Remove('lolik') }
$cfg.providers | Add-Member -NotePropertyName lolik -NotePropertyValue ([pscustomobject]$provider) -Force
if ($SetDefault) { $cfg.model = 'lolik/turbo-9b-balanced' }

$json = $cfg | ConvertTo-Json -Depth 30
$json | Set-Content $ConfigPath -Encoding utf8NoBOM

# Fail loudly rather than leave a broken config behind.
$check = Get-Content $ConfigPath -Raw | ConvertFrom-Json
if (-not $check.providers.lolik) { throw "config written but providers.lolik is missing: $ConfigPath" }

Write-Host "provider 'lolik' configured at $BaseUrl"
Write-Host "default model: $($check.model)"
Write-Host "roll back with: scripts\opencode_integration.ps1 -Restore"
