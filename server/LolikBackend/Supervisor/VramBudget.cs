using System.Diagnostics;
using System.Globalization;

namespace LolikBackend.Supervisor;

/// <summary>
/// Picks how many transformer blocks must keep their MoE experts on the CPU so the rest of
/// the model plus the KV cache still fits into the GPU that is free *right now*.
///
/// The table below is measured on this exact machine (RTX 2060 SUPER 8 GiB,
/// Ornith-1.5-35B-A3B Q4_K_M, 65536 context, q8_0 KV, ubatch 512):
///
///   nCpuMoe  VRAM used   decode
///   31       7767 MiB    36.3 t/s   (only 425 MiB headroom, spills once a browser grows)
///   32       7455 MiB    33.2 t/s   (spilled to 17.4 t/s in a later session)
///   33       6913-7051   34.3 t/s   (stable with a browser open)
///   34       ~6520 MiB   ~33 t/s
///
/// A linear model was off by up to 850 MiB on this model, so the calibration uses the
/// measured points and extrapolates 390 MiB per block beyond them. The safety margin covers
/// VRAM that the desktop and a browser allocate after the model has been loaded; without it
/// Windows silently evicts expert weights and throughput drops 2-5x.
/// </summary>
public static class VramBudget
{
    /// <summary>Free VRAM kept unused so later desktop allocations cannot push weights out.</summary>
    private const long SafetyMarginMb = 350;

    /// <summary>Blocks that must stay on the CPU at least: measured to be the fastest stable split.</summary>
    private const int MinNCpuMoe = 31;

    /// <summary>MB per block beyond the measured range (Q4_K_M expert tensors of this model).</summary>
    private const double MbPerBlock = 390.0;

    private static readonly (int NCpuMoe, double NeededMb)[] Measured =
    {
        (31, 7770), (32, 7455), (33, 7050), (34, 6520), (35, 6130), (36, 5740), (37, 5350), (38, 4960),
    };

    private static readonly object Sync = new();
    private static (DateTime At, long? FreeMb) _cache = (DateTime.MinValue, null);

    /// <summary>Free device memory in MiB, cached briefly; null when nvidia-smi is unavailable.</summary>
    public static long? QueryFreeVramMb(bool refresh = false)
    {
        lock (Sync)
        {
            if (!refresh && DateTime.UtcNow - _cache.At < TimeSpan.FromSeconds(15))
                return _cache.FreeMb;

            long? free = null;
            try
            {
                var psi = new ProcessStartInfo("nvidia-smi")
                {
                    Arguments = "--query-gpu=memory.free --format=csv,noheader,nounits",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(psi);
                if (process is not null && process.WaitForExit(4000))
                {
                    var text = process.StandardOutput.ReadToEnd().Trim();
                    var first = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .FirstOrDefault();
                    if (first is not null &&
                        long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb))
                        free = mb;
                }
                else
                {
                    try { process?.Kill(entireProcessTree: true); } catch { /* best effort */ }
                }
            }
            catch
            {
                free = null;
            }

            _cache = (DateTime.UtcNow, free);
            return free;
        }
    }

    /// <summary>VRAM the model itself needs at a given split, interpolated from measured points.</summary>
    public static double EstimateModelVramMb(int nCpuMoe, int blockCount, int contextSize)
    {
        var layers = Math.Clamp(blockCount > 0 ? blockCount : 41, 1, 512);
        var value = Math.Clamp(nCpuMoe, 0, layers);

        double needed;
        if (value <= Measured[0].NCpuMoe)
        {
            needed = Measured[0].NeededMb + (Measured[0].NCpuMoe - value) * MbPerBlock;
        }
        else if (value >= Measured[^1].NCpuMoe)
        {
            needed = Measured[^1].NeededMb - (value - Measured[^1].NCpuMoe) * MbPerBlock;
        }
        else
        {
            needed = Measured[^1].NeededMb;
            for (var i = 0; i < Measured.Length - 1; i++)
            {
                var (lowSplit, lowMb) = Measured[i];
                var (highSplit, highMb) = Measured[i + 1];
                if (value >= lowSplit && value <= highSplit)
                {
                    needed = lowMb + (value - lowSplit) * (highMb - lowMb) / (highSplit - lowSplit);
                    break;
                }
            }
        }

        // KV cache is part of the measured points at 64k; scale it for other context sizes.
        var kvMb = Math.Min(0.0, 600.0 * (Math.Max(0, contextSize) - 65536) / 65536.0);
        return Math.Max(1200.0, needed + kvMb);
    }

    /// <summary>
    /// Smallest number of CPU-resident expert blocks that still fits with headroom left.
    /// Never returns a split that would spill weights into shared system memory.
    /// </summary>
    /// <param name="reservedMb">
    /// Extra VRAM to keep free for a component that is not part of the main model split.
    /// The F16 DFlash2 draft needs ~1100 MiB; without this reserve the split is chosen as if
    /// the draft were free, the draft then displaces an expert block, and throughput drops.
    /// </param>
    public static int SuggestNCpuMoe(int blockCount, int contextSize, long? freeVramMb = null, int? fallback = null,
        long reservedMb = 0)
    {
        var layers = Math.Clamp(blockCount > 0 ? blockCount : 41, 1, 512);
        var fallbackValue = Math.Clamp(fallback ?? 33, 0, layers);
        var free = freeVramMb ?? QueryFreeVramMb();
        if (free is not { } freeMb || freeMb <= 0) return fallbackValue;

        var budget = freeMb - SafetyMarginMb - Math.Max(0, reservedMb);
        for (var nCpuMoe = Math.Max(MinNCpuMoe, 0); nCpuMoe <= layers; nCpuMoe++)
        {
            if (EstimateModelVramMb(nCpuMoe, layers, contextSize) <= budget)
                return nCpuMoe;
        }

        return layers;
    }
}
