# Check what the LolikLLM /v1/models endpoint advertises against docs/integration/opencode.local.json.
#
#   powershell -File docs\integration\check_api_models.ps1
#   powershell -File docs\integration\check_api_models.ps1 -BaseUrl http://127.0.0.1:8080/v1
#
# Reads the API key from %LOCALAPPDATA%\LolikLLM\apikey.txt unless -ApiKey is given.
# The backend requires a key by default (authRequired=true), including for /v1/models.
[CmdletBinding()]
param(
    [string]$BaseUrl = 'http://127.0.0.1:8090/v1',
    [string]$ApiKey = '',
    [int]$TimeoutSec = 10
)
$ErrorActionPreference = 'Stop'

# Mirrors server/LolikBackend/Modes/ModeCatalog.cs and docs/integration/opencode.local.json.
$expected = [ordered]@{
    'smart-35b'         = 65536
    'turbo-9b'          = 8192
    'turbo-9b-balanced' = 32768
    'turbo-9b-long'     = 65536
    'turbo-9b-xxl'      = 131072
}

if (-not $ApiKey) {
    $keyFile = Join-Path $env:LOCALAPPDATA 'LolikLLM\apikey.txt'
    if (Test-Path $keyFile) { $ApiKey = (Get-Content $keyFile -Raw).Trim() }
}
if (-not $ApiKey) { throw 'no API key: pass -ApiKey or start LolikLLM once (key is in %LOCALAPPDATA%\LolikLLM\apikey.txt)' }

$uri = ($BaseUrl.TrimEnd('/')) + '/models'
Write-Host "GET $uri"
try {
    $resp = Invoke-RestMethod -Uri $uri -Headers @{ Authorization = "Bearer $ApiKey" } -TimeoutSec $TimeoutSec
} catch {
    $msg = $_.Exception.Message
    if ($msg -match '401|Unauthorized') {
        Write-Host 'ERROR: 401. The key does not match the running backend.' -ForegroundColor Red
        Write-Host 'Check:  curl http://127.0.0.1:8090/api/apikey  shows the key suffix the backend holds.' -ForegroundColor Red
        Write-Host 'If it differs from apikey.txt, another backend instance holds port 8090. Stop it, or rotate the key.' -ForegroundColor Red
    } elseif ($msg -match 'refused|actively refused|No connection') {
        Write-Host 'ERROR: nothing is listening. Start LolikLLM Studio (or the backend) first.' -ForegroundColor Red
    } else {
        Write-Host "ERROR: $msg" -ForegroundColor Red
    }
    exit 2
}

$rows = @()
foreach ($m in $resp.data) {
    $rows += [pscustomobject]@{
        id          = $m.id
        context     = $m.'x-lolik-context'
        max_context = $m.'x-lolik-max-context'
        kv_cache    = $m.'x-lolik-kv-cache'
        loaded      = [bool]$m.'x-lolik-loaded'
        active      = [bool]$m.'x-lolik-active'
        experimental = [bool]$m.'x-lolik-experimental'
    }
}

if (-not $rows) {
    Write-Host 'ERROR: /v1/models returned no models.' -ForegroundColor Red
    exit 1
}

$rows | Sort-Object id | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

$bad = 0
foreach ($id in $expected.Keys) {
    $row = $rows | Where-Object { $_.id -eq $id } | Select-Object -First 1
    if (-not $row) {
        Write-Host "MISSING  $id (mode disabled in Studio, or not downloaded)" -ForegroundColor Yellow
        $bad++
        continue
    }
    if ($row.context -ne $expected[$id]) {
        Write-Host ("MISMATCH {0}: /v1/models says x-lolik-context={1}, config says {2}" -f $id, $row.context, $expected[$id]) -ForegroundColor Yellow
        $bad++
        continue
    }
    Write-Host "OK       $id ($($row.context) tokens)"
}

if ($bad -gt 0) {
    Write-Host ''
    Write-Host "$bad model(s) differ from docs/integration/opencode.local.json. OpenCode can still start," -ForegroundColor Yellow
    Write-Host 'but the context limits in its config must match what the backend really serves.' -ForegroundColor Yellow
    exit 1
}

Write-Host ''
Write-Host 'All advertised models match the OpenCode config.'
