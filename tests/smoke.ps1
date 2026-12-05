# Smoke tests for LolikBackend control API. Usage: powershell -File tests\smoke.ps1 [-Base http://127.0.0.1:8090]
param([string]$Base = 'http://127.0.0.1:8090')
$ErrorActionPreference = 'Continue'
$fail = 0
function Check($name, $script) {
    try {
        $r = & $script
        if ($null -eq $r) { throw 'empty response' }
        Write-Host ("PASS  {0}  {1}" -f $name, ($r | ConvertTo-Json -Compress -Depth 4).Substring(0, [Math]::Min(160, ($r | ConvertTo-Json -Compress -Depth 4).Length)))
    } catch {
        Write-Host ("FAIL  {0}  {1}" -f $name, $_.Exception.Message)
        $script:fail++
    }
}

Check 'GET /api/health' { Invoke-RestMethod "$Base/api/health" -TimeoutSec 5 }
Check 'GET /api/system' { Invoke-RestMethod "$Base/api/system" -TimeoutSec 5 }
Check 'GET /api/models' { Invoke-RestMethod "$Base/api/models" -TimeoutSec 10 }
Check 'GET /api/profiles' { Invoke-RestMethod "$Base/api/profiles" -TimeoutSec 5 }
Check 'GET /api/settings' { Invoke-RestMethod "$Base/api/settings" -TimeoutSec 5 }
Check 'GET /api/server/status' { Invoke-RestMethod "$Base/api/server/status" -TimeoutSec 5 }
Check 'GET /api/download' { Invoke-RestMethod "$Base/api/download" -TimeoutSec 5 }

# key rotation returns a full key once
Check 'POST /api/apikey/rotate' {
    $r = Invoke-RestMethod "$Base/api/apikey/rotate" -Method Post -TimeoutSec 5
    if (-not $r.apiKey -or $r.apiKey.Length -lt 16) { throw 'bad key' }
    $global:LolikTestKey = $r.apiKey
    $r
}

if ($global:LolikTestKey) {
    Check 'GET /v1/models with key' {
        Invoke-RestMethod "$Base/v1/models" -Headers @{ Authorization = "Bearer $($global:LolikTestKey)" } -TimeoutSec 10
    }
    Check 'GET /v1/models without key is 401' {
        try { Invoke-RestMethod "$Base/v1/models" -TimeoutSec 5 | Out-Null; throw 'expected 401' }
        catch { if ($_.Exception.Response.StatusCode.value__ -ne 401) { throw "got $($_.Exception.Response.StatusCode.value__)" } ; @{ status = 401 } }
    }
}

Write-Host "`n$fail failure(s)"
exit $fail
