using System.Runtime.Intrinsics.X86;

namespace LolikBackend.Metrics;

public sealed class SystemInfoProvider
{
    private readonly GpuSampler _gpu;
    private readonly string? _cpuName = NativeMethods.GetCpuName();
    private readonly (int Cores, int Threads, int L3Mb) _topology = NativeMethods.GetCpuTopology();
    private readonly object _lock = new();
    private (DateTime At, object Value)? _cache;

    public SystemInfoProvider(GpuSampler gpu)
    {
        _gpu = gpu;
    }

    public int LogicalThreads => _topology.Threads;
    public int PhysicalCores => _topology.Cores;

    public async Task<object> GetAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_cache is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(2))
                return cached.Value;
        }

        var gpu = await _gpu.QueryAsync(ct).ConfigureAwait(false);
        var memory = NativeMethods.GetMemory();
        var disks = new List<object>();

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    disks.Add(new
                    {
                        path = drive.RootDirectory.FullName,
                        freeGb = Math.Round(drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 1),
                    });
                }
                catch
                {
                    // skip unreadable drives
                }
            }
        }
        catch
        {
            // no disk info
        }

        var value = new
        {
            cpu = new
            {
                name = _cpuName,
                cores = _topology.Cores,
                threads = _topology.Threads,
                l3Mb = _topology.L3Mb,
            },
            ram = new
            {
                totalMb = memory?.TotalMb,
                freeMb = memory?.FreeMb,
            },
            gpu = new
            {
                name = gpu.Name,
                vramTotalMb = gpu.VramTotalMb,
                vramUsedMb = gpu.VramUsedMb,
                vramSharedMb = gpu.SharedMb,
                tempC = gpu.TempC,
                utilPct = gpu.UtilPct,
                driver = gpu.Driver,
            },
            disks,
            available = new
            {
                avx2 = Avx2.IsSupported,
                cuda = gpu.Available,
                cudaVersion = gpu.CudaVersion,
            },
        };

        lock (_lock) _cache = (DateTime.UtcNow, value);
        return value;
    }
}
