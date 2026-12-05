# Build a portable LolikLLM Studio bundle: GUI (self-contained), backend, engine, configs.
# Usage: powershell -File scripts\build_portable.ps1 [-Version 0.1.0]
param([string]$Version = '0.1.0')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist\LolikLLM-$Version"
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force -Path $dist, "$dist\backend", "$dist\engine", "$dist\config", "$dist\models" | Out-Null

Write-Host '== publish backend =='
dotnet publish (Join-Path $root 'server\LolikBackend\LolikBackend.csproj') -c Release -r win-x64 --self-contained false -o "$dist\backend" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'backend publish failed' }

Write-Host '== publish GUI =='
dotnet publish (Join-Path $root 'studio\LolikStudio\LolikStudio.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $dist | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'gui publish failed' }

Write-Host '== copy engine =='
$bin = Join-Path $root 'core\build\bin'
if (-not (Test-Path (Join-Path $bin 'llama-server.exe'))) { throw 'engine not built' }
Copy-Item "$bin\*.exe" "$dist\engine\" -Force
Copy-Item "$bin\*.dll" "$dist\engine\" -Force

Write-Host '== configs =='
Copy-Item (Join-Path $root 'optimizer\search_space.json') "$dist\config\" -Force
Copy-Item (Join-Path $root 'docs\CONTRACT.md') "$dist\config\" -Force
Copy-Item (Join-Path $root 'README.md') $dist -Force

@'
@echo off
setlocal
rem Portable launcher: starts the backend, then the GUI. Closing the GUI stops everything via the backend.
set HERE=%~dp0
start "" "%HERE%backend\LolikBackend.exe" --urls http://127.0.0.1:8090
timeout /t 2 /nobreak >nul
start "" "%HERE%LolikStudio.exe"
'@ | Set-Content "$dist\LolikLLM.cmd" -Encoding ASCII

$readme = @"
LolikLLM Studio $Version (portable)

Запуск / Run:  LolikLLM.cmd  (или LolikStudio.exe, если backend уже запущен)

- Engine:     engine\llama-server.exe
- Backend:    backend\LolikBackend.exe  (Control API 127.0.0.1:8090, OpenAI /v1 127.0.0.1:8080)
- Models:     положите .gguf в models\ или укажите путь в Настройках
- Данные:     %LOCALAPPDATA%\LolikLLM  (чаты, профили, ключи)

Полностью офлайн после загрузки моделей. API слушает только localhost.
"@
Set-Content "$dist\README.txt" $readme -Encoding UTF8

$size = (Get-ChildItem $dist -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("portable bundle: {0} ({1:N0} MB)" -f $dist, $size)
