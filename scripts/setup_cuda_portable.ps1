# Assemble a portable CUDA toolkit in tools\cuda-13.5 from NVIDIA redist archives.
# No system changes: everything stays under the repo and can be deleted.
param([string]$CudaVersion = '13.5')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$zipDir = Join-Path $root 'tools\cuda-zips'
$dest = Join-Path $root "tools\cuda-$CudaVersion"
New-Item -ItemType Directory -Force -Path $dest | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem
$tmp = Join-Path $root 'tools\cuda-extract'
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

Get-ChildItem $zipDir -Filter '*-archive.zip' | ForEach-Object {
    Write-Host "extract $($_.Name)"
    $out = Join-Path $tmp $_.BaseName
    [System.IO.Compression.ZipFile]::ExtractToDirectory($_.FullName, $out)
    $inner = Get-ChildItem $out -Directory | Select-Object -First 1
    if ($inner) {
        Copy-Item (Join-Path $inner.FullName '*') $dest -Recurse -Force
    }
}

Remove-Item -Recurse -Force $tmp
$nvcc = Join-Path $dest 'bin\nvcc.exe'
if (-not (Test-Path $nvcc)) { throw "nvcc missing after extraction: $nvcc" }
& $nvcc --version | Select-Object -Last 2
$size = [math]::Round((Get-ChildItem $dest -Recurse -File | Measure-Object Length -Sum).Sum / 1GB, 2)
Write-Host "portable CUDA -> $dest ($size GB)"
