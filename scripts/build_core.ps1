# Build LolikLLM Core (llama.cpp + our patches) with CUDA for Turing SM 7.5 on Windows.
# Usage: powershell -File scripts\build_core.ps1 [-Clean] [-NoCuda] [-Target <target>]
param(
    [switch]$Clean,
    [switch]$NoCuda,
    [switch]$Tests,
    [string]$Target = 'llama-server'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src  = Join-Path $root 'core\llama.cpp'
$build = Join-Path $root 'core\build'
$tools = Join-Path $root 'tools'

# --- toolchain -------------------------------------------------------------
$vsPath = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw 'MSVC Build Tools with C++ workload not found' }
$vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'

$cmake = @(
    (Get-ChildItem (Join-Path $tools 'cmake\cmake-*\bin\cmake.exe') -ErrorAction SilentlyContinue | Select-Object -First 1).FullName,
    'C:\Program Files\CMake\bin\cmake.exe'
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $cmake) { throw 'cmake not found' }

$ninja = Join-Path $tools 'ninja.exe'
if (-not (Test-Path $ninja)) {
    Invoke-WebRequest 'https://github.com/ninja-build/ninja/releases/latest/download/ninja-win.zip' -OutFile (Join-Path $tools 'ninja.zip') -UseBasicParsing
    Expand-Archive (Join-Path $tools 'ninja.zip') -DestinationPath $tools -Force
}
if (-not (Test-Path $ninja)) { throw 'ninja not found' }

# --- apply patches ---------------------------------------------------------
$patchDir = Join-Path $root 'core\patches'
if ((Test-Path $patchDir) -and $env:LOLIK_SKIP_PATCHES -ne '1') {
    Push-Location $src
    try {
        git diff --quiet
        $clean = ($LASTEXITCODE -eq 0)
        if (-not $clean) {
            Write-Host 'core/llama.cpp already patched; resetting to upstream'
            git checkout -- .
        }
        Get-ChildItem $patchDir -Filter '*.patch' | Sort-Object Name | ForEach-Object {
            git apply --check $_.FullName
            if ($LASTEXITCODE -ne 0) { throw "patch failed: $($_.Name)" }
            git apply $_.FullName
            Write-Host "applied $($_.Name)"
        }
    } finally { Pop-Location }
}

if ($Clean -and (Test-Path $build)) { Remove-Item -Recurse -Force $build }

$cfg = @(
    '-DCMAKE_BUILD_TYPE=Release',
    '-DLLAMA_CURL=OFF',
    '-DGGML_NATIVE=ON',
    '-DLLAMA_BUILD_TESTS=OFF',
    '-DLLAMA_BUILD_EXAMPLES=ON',
    '-DLLAMA_BUILD_SERVER=ON'
)
if ($Tests) { $cfg = $cfg -replace '^-DLLAMA_BUILD_TESTS=OFF$', '-DLLAMA_BUILD_TESTS=ON' }
if (-not $NoCuda) {
    $cfg += @('-DGGML_CUDA=ON', '-DCMAKE_CUDA_ARCHITECTURES=75', '-DGGML_CUDA_F16=ON')
} else {
    $cfg += '-DGGML_CUDA=OFF'
}

# --- CUDA toolkit ----------------------------------------------------------
if (-not $NoCuda) {
    # prefer the portable toolkit unpacked from NVIDIA redist archives (no system changes)
    $portable = Join-Path $tools 'cuda-13.5'
    $cudaRoot = @(
        $(if (Test-Path (Join-Path $portable 'bin\nvcc.exe')) { $portable }),
        (Get-ChildItem 'C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v*' -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1).FullName,
        $env:CUDA_PATH
    ) | Where-Object { $_ -and (Test-Path (Join-Path $_ 'bin\nvcc.exe')) } | Select-Object -First 1
    if (-not $cudaRoot) { throw 'CUDA toolkit not found (nvcc.exe missing)' }
    $env:CUDA_PATH = $cudaRoot
    $env:CUDAToolkit_ROOT = $cudaRoot
    $env:PATH = "$cudaRoot\bin;$env:PATH"
    Write-Host "CUDA: $cudaRoot"
}

$env:PATH = "$tools;$env:PATH"
$cmd = "call `"$vcvars`" >nul 2>&1 && `"$cmake`" -S `"$src`" -B `"$build`" -G Ninja $($cfg -join ' ') && `"$cmake`" --build `"$build`" --target $Target -j 8"
Write-Host "== configure+build =="
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }

Get-ChildItem (Join-Path $build 'bin') -Filter '*.exe' | ForEach-Object { "{0}  {1:N0} KB" -f $_.Name, ($_.Length/1KB) }

# CUDA runtime DLLs must sit next to the binaries in a portable layout
if (-not $NoCuda -and $cudaRoot) {
    $rtDirs = @((Join-Path $cudaRoot 'bin\x64'), (Join-Path $cudaRoot 'bin')) | Where-Object { Test-Path $_ }
    $rtDlls = foreach ($d in $rtDirs) { Get-ChildItem $d -Filter '*.dll' -ErrorAction SilentlyContinue }
    $rtDlls | Sort-Object Name -Unique | ForEach-Object {
        try { Copy-Item $_.FullName (Join-Path $build 'bin') -Force -ErrorAction Stop }
        catch { Write-Warning "skipped locked runtime DLL $($_.Name): $($_.Exception.Message)" }
    }
    Write-Host ("runtime DLLs: " + (($rtDlls | Sort-Object Name -Unique | ForEach-Object Name) -join ', '))
}
Write-Host "OK -> $(Join-Path $build 'bin')"
