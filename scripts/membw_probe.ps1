# Sequential read bandwidth probe for DDR4 (rough, single-threaded + multi-threaded).
# Not a synthetic benchmark suite: it measures the achievable streaming read rate of a large
# array, which is the relevant figure for the 35B CPU expert path.
param([int]$SizeMb = 2048)

$src = @"
using System;
using System.Diagnostics;
using System.Threading.Tasks;

public static class MemBw
{
    public static double Run(long bytes, int threads)
    {
        long n = bytes / 8;
        var buf = new long[n];
        var rnd = new Random(12345);
        for (long i = 0; i < n; i += 4096) buf[i] = rnd.NextInt64();
        // warm-up touch
        long sink = 0;
        for (long i = 0; i < n; i += 64) sink += buf[i];
        var sw = Stopwatch.StartNew();
        long chunk = n / threads;
        var tasks = new Task[threads];
        for (int t = 0; t < threads; t++)
        {
            int tt = t;
            tasks[t] = Task.Run(() =>
            {
                // 8 independent accumulators break the add-latency chain so the loop is limited
                // by memory bandwidth rather than by ALU dependencies.
                long s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0, s6 = 0, s7 = 0;
                long start = tt * chunk;
                long end = (tt == threads - 1) ? n : start + chunk;
                long i = start;
                long stop8 = start + ((end - start) / 8) * 8;
                for (; i < stop8; i += 8)
                {
                    s0 += buf[i];
                    s1 += buf[i + 1];
                    s2 += buf[i + 2];
                    s3 += buf[i + 3];
                    s4 += buf[i + 4];
                    s5 += buf[i + 5];
                    s6 += buf[i + 6];
                    s7 += buf[i + 7];
                }
                for (; i < end; i++) s0 += buf[i];
                long s = s0 + s1 + s2 + s3 + s4 + s5 + s6 + s7;
                if (s == long.MinValue) Console.Write("");
            });
        }
        Task.WaitAll(tasks);
        sw.Stop();
        GC.KeepAlive(buf);
        return bytes / (sw.Elapsed.TotalSeconds * 1e9);
    }
}
"@
Add-Type -TypeDefinition $src -Language CSharp
$bytes = [long]$SizeMb * 1MB
$one = [MemBw]::Run($bytes, 1)
$many = [MemBw]::Run($bytes, 6)
"threads=1  : {0:N1} GB/s" -f $one
"threads=6  : {0:N1} GB/s" -f $many
"threads=12 : {0:N1} GB/s" -f ([MemBw]::Run($bytes, 12))
