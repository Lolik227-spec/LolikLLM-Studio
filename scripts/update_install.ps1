# Update an existing portable LolikLLM install in place.
# Copies a freshly built bundle over the installed folder, keeps user data untouched (it lives in
# %LOCALAPPDATA%\LolikLLM) and repoints the desktop/start-menu shortcut if the folder name changes.
#
# Usage: pwsh -File scripts\update_install.ps1 -Dist dist\LolikLLM-1.0.1 -Install "E:\lolik LLM\dist\LolikLLM-1.0.0"

param(
    [Parameter(Mandatory = $true)][string]$Dist,
    [Parameter(Mandatory = $true)][string]$Install,
    [switch]$RepointShortcuts
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = (Resolve-Path $Dist).Path
$install = if (Test-Path $Install) { (Resolve-Path $Install).Path } else { $Install }

if (-not (Test-Path (Join-Path $dist 'LolikStudio.exe'))) { throw "not a bundle: $dist" }
New-Item -ItemType Directory -Force -Path $install | Out-Null

# Stop processes running from the target folder only.
$targets = Get-Process LolikStudio, LolikBackend, llama-server -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($install, [StringComparison]::OrdinalIgnoreCase) }
foreach ($proc in $targets) {
    Write-Host ("stopping {0} ({1})" -f $proc.ProcessName, $proc.Id)
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
}
Start-Sleep -Seconds 2

# Keep models and any local config the install may carry.
$preserve = @('models', 'config\settings.json')
$backup = Join-Path $env:TEMP ("lolik-update-" + [guid]::NewGuid().ToString('N').Substring(0, 6))
New-Item -ItemType Directory -Force -Path $backup | Out-Null
foreach ($rel in $preserve) {
    $src = Join-Path $install $rel
    if (-not (Test-Path $src)) { continue }
    $dst = Join-Path $backup $rel
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
    Copy-Item $src $dst -Recurse -Force
    Write-Host "preserved $rel"
}

Write-Host "copying $dist -> $install"
Copy-Item (Join-Path $dist '*') $install -Recurse -Force

foreach ($rel in $preserve) {
    $src = Join-Path $backup $rel
    if (-not (Test-Path $src)) { continue }
    $dst = Join-Path $install $rel
    if (Test-Path $dst) { continue }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
    Copy-Item $src $dst -Recurse -Force
    Write-Host "restored $rel"
}
Remove-Item -Recurse -Force $backup -ErrorAction SilentlyContinue

if ($RepointShortcuts) {
    $shell = New-Object -ComObject WScript.Shell
    $links = @(
        (Join-Path ([Environment]::GetFolderPath('Desktop')) 'LolikLLM Studio.lnk'),
        (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\LolikLLM Studio.lnk')
    )
    foreach ($lnk in $links) {
        if (-not (Test-Path $lnk)) { continue }
        $s = $shell.CreateShortcut($lnk)
        $s.TargetPath = Join-Path $install 'LolikLLM.cmd'
        $s.WorkingDirectory = $install
        $s.Save()
        Write-Host "repointed $lnk"
    }
}

$version = (Get-Item (Join-Path $install 'LolikStudio.exe')).VersionInfo.FileVersion
Write-Host ("install updated: {0} (file version {1})" -f $install, $version)
Write-Host 'user data in %LOCALAPPDATA%\LolikLLM was not touched'
