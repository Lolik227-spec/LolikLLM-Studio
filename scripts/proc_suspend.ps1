# Suspend or resume a running process tree by name without closing it.
# Usage: powershell -File scripts\proc_suspend.ps1 -Name opera -Suspend
#        powershell -File scripts\proc_suspend.ps1 -Name opera -Resume
param(
    [Parameter(Mandatory = $true)][string]$Name,
    [switch]$Suspend,
    [switch]$Resume
)

$ErrorActionPreference = 'Stop'
if ($Suspend -eq $Resume) { throw 'pass exactly one of -Suspend or -Resume' }

Add-Type -Namespace Native -Name Proc -MemberDefinition @'
[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr handle);
[DllImport("ntdll.dll")] public static extern int NtResumeProcess(IntPtr handle);
'@

$procs = Get-Process -Name $Name -ErrorAction SilentlyContinue
if (-not $procs) { Write-Host "no process named $Name"; exit 0 }

foreach ($p in $procs) {
    try {
        $h = $p.Handle
        if ($Suspend) { [void][Native.Proc]::NtSuspendProcess($h) }
        else { [void][Native.Proc]::NtResumeProcess($h) }
    } catch {
        Write-Host "skip pid $($p.Id): $($_.Exception.Message)"
    }
}
Write-Host ("{0} {1} process(es) named {2}" -f $(if ($Suspend) { 'suspended' } else { 'resumed' }), $procs.Count, $Name)
