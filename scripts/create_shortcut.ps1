# Create a desktop shortcut to the portable LolikLLM Studio launcher.
# Usage: powershell -File scripts\create_shortcut.ps1 [-Target <path to LolikLLM.cmd>] [-Name "LolikLLM Studio"]
param(
    [string]$Target = '',
    [string]$Name = 'LolikLLM Studio'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Target) {
    $candidates = Get-ChildItem (Join-Path $root 'dist') -Directory -Filter 'LolikLLM-*' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending
    foreach ($c in $candidates) {
        $cmd = Join-Path $c.FullName 'LolikLLM.cmd'
        if (Test-Path $cmd) { $Target = $cmd; break }
    }
}
if (-not $Target -or -not (Test-Path $Target)) { throw 'LolikLLM.cmd not found; build the portable bundle first' }

$desktop = [Environment]::GetFolderPath('Desktop')
$lnk = Join-Path $desktop "$Name.lnk"
$dir = Split-Path -Parent $Target
$icon = Join-Path $dir 'LolikStudio.exe'
if (-not (Test-Path $icon)) { $icon = "$env:SystemRoot\System32\shell32.dll" }

$wsh = New-Object -ComObject WScript.Shell
$s = $wsh.CreateShortcut($lnk)
$s.TargetPath = $Target
$s.WorkingDirectory = $dir
$s.IconLocation = "$icon,0"
$s.Description = 'LolikLLM Studio - local LLM workstation'
$s.WindowStyle = 1
$s.Save()
Write-Host "shortcut -> $lnk"
