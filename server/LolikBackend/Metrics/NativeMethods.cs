using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LolikBackend.Metrics;

internal static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        [Out] byte[]? buffer,
        ref uint returnedLength);

    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;
    private const int ErrorInsufficientBuffer = 122;

    public static (ulong TotalMb, ulong FreeMb, ulong CommitMb)? GetMemory()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return null;
            const ulong mb = 1024UL * 1024UL;
            var commit = status.TotalPageFile > status.AvailPageFile
                ? status.TotalPageFile - status.AvailPageFile
                : 0;
            return (status.TotalPhys / mb, status.AvailPhys / mb, commit / mb);
        }
        catch
        {
            return null;
        }
    }

    public static (int Cores, int Threads, int L3Mb) GetCpuTopology()
    {
        var threads = Environment.ProcessorCount;
        var cores = Math.Max(1, threads / 2);
        var l3mb = 0;

        try
        {
            var coresFound = CountRelationships(RelationProcessorCore);
            if (coresFound > 0) cores = coresFound;
            l3mb = GetL3CacheMb();
        }
        catch
        {
            // keep conservative defaults
        }

        return (cores, threads, l3mb);
    }

    public static string? GetCpuName()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static int CountRelationships(int relationship)
    {
        var buffer = GetRelationshipBuffer(relationship);
        if (buffer is null) return 0;

        var count = 0;
        var offset = 0;
        while (offset + 8 <= buffer.Length)
        {
            var size = BitConverter.ToInt32(buffer, offset + 4);
            if (size <= 0 || offset + size > buffer.Length) break;
            count++;
            offset += size;
        }
        return count;
    }

    private static int GetL3CacheMb()
    {
        var buffer = GetRelationshipBuffer(RelationCache);
        if (buffer is null) return 0;

        long bytes = 0;
        var offset = 0;
        while (offset + 20 <= buffer.Length)
        {
            var size = BitConverter.ToInt32(buffer, offset + 4);
            if (size <= 0 || offset + size > buffer.Length) break;

            var level = buffer[offset + 8];
            var cacheSize = BitConverter.ToInt32(buffer, offset + 12);
            var cacheType = BitConverter.ToInt32(buffer, offset + 16);
            if (level == 3 && cacheType == 0 && cacheSize > 0) bytes += cacheSize;
            offset += size;
        }

        return (int)Math.Round(bytes / (1024.0 * 1024.0));
    }

    private static byte[]? GetRelationshipBuffer(int relationship)
    {
        uint length = 0;
        GetLogicalProcessorInformationEx(relationship, null, ref length);
        if (length == 0) return null;

        var buffer = new byte[length];
        if (!GetLogicalProcessorInformationEx(relationship, buffer, ref length))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorInsufficientBuffer) return null;
            buffer = new byte[length];
            if (!GetLogicalProcessorInformationEx(relationship, buffer, ref length)) return null;
        }

        return buffer;
    }
}
