using System.Runtime.InteropServices;

namespace LolikBackend.Supervisor;

/// <summary>
/// Physical RAM budget, used only to decide whether the whole model can be pinned in RAM
/// (<c>--load-mode none</c>) instead of memory-mapped.
///
/// `--load-mode none` avoids file-backed page re-faults while streaming 445 MiB of expert
/// weights per token and was measured to raise prefill from ~156 to ~305 t/s. It is only safe
/// when the full model fits in free physical memory without touching the page file, so the
/// caller must check <see cref="CanResideInRam"/> first. When in doubt, keep mmap.
/// </summary>
public static class MemoryBudget
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    /// <summary>Total and available physical memory in MiB, or null when the query fails.</summary>
    public static (long TotalMb, long AvailableMb)? Query()
    {
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return null;
            return ((long)(status.ullTotalPhys / (1024 * 1024)),
                    (long)(status.ullAvailPhys / (1024 * 1024)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when a model of <paramref name="modelBytes"/> can be fully resident with a healthy
    /// headroom left for Windows and the running applications. The headroom keeps Windows from
    /// falling back to the page file while the model streams weights every token.
    /// </summary>
    public static bool CanResideInRam(long modelBytes, long headroomMb = 6144)
    {
        var q = Query();
        if (q is not { } mem) return false;
        var modelMb = modelBytes / (1024 * 1024);
        return mem.AvailableMb >= modelMb + headroomMb;
    }
}
