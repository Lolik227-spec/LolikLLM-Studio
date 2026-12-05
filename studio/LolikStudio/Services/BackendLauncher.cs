using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using LolikStudio.Infrastructure;

namespace LolikStudio.Services;

/// <summary>
/// Starts LolikBackend automatically when the studio is launched from a desktop shortcut.
///
/// Only a backend that this process started is ever stopped, so a backend started by the
/// user (or another instance) is left untouched. To avoid orphan processes if the GUI
/// crashes, the child is assigned to a Job Object with KILL_ON_JOB_CLOSE: the OS closes
/// the job handle when this process dies (including a hard crash), which terminates the
/// backend and any child processes it owns (llama-server). Note: LolikBackend additionally
/// manages llama-server through its own job object, so this covers only the backend itself.
/// </summary>
internal static class BackendLauncher
{
    private const string ExecutableName = "LolikBackend.exe";

    private static Process? _process;
    private static IntPtr _job;

    /// <summary>True when this process owns a backend it launched.</summary>
    public static bool StartedByUs => _process is { HasExited: false };

    /// <summary>
    /// Locates LolikBackend.exe:
    /// (a) portable layout: &lt;app dir&gt;\backend\LolikBackend.exe,
    /// (b) dev layout: &lt;app dir&gt;\..\server\LolikBackend\bin\Release\net10.0\LolikBackend.exe
    ///     (also probed from a few ancestor folders so it works from bin\Release\...),
    /// (c) the LOLIK_BACKEND_PATH environment variable.
    /// </summary>
    public static string? Locate()
    {
        var appDir = AppContext.BaseDirectory;

        var portable = Path.Combine(appDir, "backend", ExecutableName);
        if (File.Exists(portable)) return portable;

        var relative = Path.Combine("server", "LolikBackend", "bin", "Release", "net10.0", ExecutableName);
        var dir = new DirectoryInfo(appDir);
        for (var depth = 0; depth < 6 && dir != null; depth++)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        var literal = Path.Combine(appDir, "..", relative);
        if (File.Exists(literal)) return Path.GetFullPath(literal);

        var envPath = Environment.GetEnvironmentVariable("LOLIK_BACKEND_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            try
            {
                if (File.Exists(envPath)) return Path.GetFullPath(envPath);
                var inDir = Path.Combine(envPath, ExecutableName);
                if (File.Exists(inDir)) return inDir;
            }
            catch (Exception ex)
            {
                Log.Warn("LOLIK_BACKEND_PATH is not usable: " + ex.Message);
            }
        }

        return null;
    }

    /// <summary>Starts the backend hidden on the given control port. Returns false on failure.</summary>
    public static bool TryStart(string exePath, int controlPort)
    {
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add("--control-port");
            psi.ArgumentList.Add(controlPort.ToString(System.Globalization.CultureInfo.InvariantCulture));

            var process = Process.Start(psi);
            if (process == null) return false;

            _process = process;
            AttachToKillOnCloseJob(process);
            Log.Info($"Started LolikBackend (pid {process.Id}) on control port {controlPort}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Failed to start LolikBackend", ex);
            _process = null;
            return false;
        }
    }

    /// <summary>Polls <c>GET /api/health</c> until the backend answers or the timeout elapses.</summary>
    public static async Task<bool> WaitHealthyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var health = await ControlApi.Instance.CheckHealthAsync(cts.Token);
                if (health != null) return true;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn("Backend health probe failed: " + ex.Message);
            }

            try { await Task.Delay(400, cts.Token); }
            catch (OperationCanceledException) { break; }
        }
        return false;
    }

    /// <summary>Stops the backend only when this process launched it. Safe to call multiple times.</summary>
    public static void StopIfOwned()
    {
        var process = _process;
        _process = null;
        if (process != null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                    Log.Info("Stopped the backend started by the studio");
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Failed to stop the backend: " + ex.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }
    }

    // ---------------- Job object (kill child if the GUI dies) ----------------

    private static void AttachToKillOnCloseJob(Process process)
    {
        try
        {
            if (_job == IntPtr.Zero) _job = CreateJobObject(IntPtr.Zero, null);
            if (_job == IntPtr.Zero)
            {
                Log.Warn("Could not create a job object; the backend may outlive a GUI crash");
                return;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ptr, (uint)length))
                    Log.Warn("Could not configure the backend job object");
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            if (!AssignProcessToJobObject(_job, process.Handle))
                Log.Warn("Could not attach the backend to the job object");
        }
        catch (Exception ex)
        {
            Log.Warn("Job object setup failed: " + ex.Message);
        }
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
