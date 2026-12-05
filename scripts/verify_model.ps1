# Verify downloaded GGUF: size and sha256 against Hugging Face LFS oid.
param(
    [string]$Path = 'E:\lolik LLM\models\ornith\Ornith-1.5-35B-A3B-Q4_K_M.gguf',
    [string]$ExpectedSha256 = '12d8d5c01bae7f23ea4822b2f96ba069d531f827d02a57c31002f2f95e72614a',
    [long]$ExpectedBytes = 21864081056
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Path)) { throw "missing: $Path" }
$fi = Get-Item $Path
"file: $($fi.FullName)"
"size: $($fi.Length) bytes (expected $ExpectedBytes)"
if ($ExpectedBytes -and $fi.Length -ne $ExpectedBytes) { Write-Warning 'size mismatch'; exit 2 }

# GGUF magic + version
$fs = [System.IO.File]::OpenRead($Path)
$hdr = New-Object byte[] 8
$null = $fs.Read($hdr, 0, 8)
$fs.Close()
$magic = [System.Text.Encoding]::ASCII.GetString($hdr, 0, 4)
$ver = [BitConverter]::ToUInt32($hdr, 4)
"header: $magic v$ver"
if ($magic -ne 'GGUF') { throw 'not a GGUF file' }

if ($ExpectedSha256) {
    Write-Host 'hashing (this takes ~1 min for 20 GB)...'
    $h = (Get-FileHash $Path -Algorithm SHA256).Hash.ToLower()
    "sha256: $h"
    if ($h -ne $ExpectedSha256.ToLower()) { Write-Warning 'CHECKSUM MISMATCH'; exit 3 }
    Write-Host 'CHECKSUM OK'
}
