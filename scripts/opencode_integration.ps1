# Integrate LolikLLM local API with OpenCode (v2 config schema).
# Backs up the config, then adds/updates provider "lolik". Does not change the default model.
param(
    [string]$ConfigPath = "$env:USERPROFILE\.config\opencode\opencode.json",
    [string]$BaseUrl = 'http://127.0.0.1:8080/v1',
    [string]$ApiKey = '',
    [string]$ModelId = 'ornith-1.5-35b-a3b',
    [string]$ModelName = 'Ornith 1.5 35B A3B (local)',
    [switch]$Restore,
    [string]$BackupFile = ''
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $ConfigPath)) { throw "OpenCode config not found: $ConfigPath" }

if ($Restore) {
    $b = if ($BackupFile) { $BackupFile } else { Get-ChildItem "$ConfigPath.bak-lolik-*" | Sort-Object LastWriteTime -Descending | Select-Object -First 1 }
    if (-not $b) { throw 'no lolik backup found' }
    Copy-Item $b.FullName $ConfigPath -Force
    Write-Host "restored from $($b.FullName)"
    exit 0
}

$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = "$ConfigPath.bak-lolik-$ts"
Copy-Item $ConfigPath $backup
Write-Host "backup -> $backup"

if (-not $ApiKey) {
    $keyFile = Join-Path $env:LOCALAPPDATA 'LolikLLM\apikey.txt'
    if (Test-Path $keyFile) { $ApiKey = (Get-Content $keyFile -Raw).Trim() }
}
if (-not $ApiKey) { throw 'no API key: pass -ApiKey or start the Lolik API once (key is stored in %LOCALAPPDATA%\LolikLLM\apikey.txt)' }

$cfg = Get-Content $ConfigPath -Raw | ConvertFrom-Json
if (-not $cfg.provider) { $cfg | Add-Member -NotePropertyName provider -NotePropertyValue ([pscustomobject]@{}) -Force }

$prov = [ordered]@{
    name    = 'LolikLLM (local)'
    npm     = '@ai-sdk/openai-compatible'
    options = [ordered]@{ baseURL = $BaseUrl; apiKey = $ApiKey }
    models  = [ordered]@{ $ModelId = [ordered]@{ name = $ModelName; limit = [ordered]@{ context = 32768; output = 8192 } } }
}
$cfg.provider | Add-Member -NotePropertyName lolik -NotePropertyValue ([pscustomobject]$prov) -Force

$cfg | ConvertTo-Json -Depth 20 | Set-Content $ConfigPath -Encoding UTF8
Write-Host "provider 'lolik' configured at $BaseUrl (model: $ModelId)"
Write-Host "restore with: scripts\opencode_integration.ps1 -Restore"
