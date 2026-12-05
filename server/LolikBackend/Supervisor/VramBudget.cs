using System.Diagnostics;
using System.Globalization;

namespace LolikBackend.Supervisor;

/// <summary>
/// Picks how many transformer blocks must keep their MoE experts on the CPU so the rest of
/// the model plus the KV cache still fits into the GPU that is free *right now*.
///
/// The numbers come from measured runs on this exact machine (RTX 2060 SUPER 8 GiB,
/// Ornith-1.5-35B-A3B Q4_K_M, 64k context, q8_0 KV):
///
///   nCpuMoe  model VRAM (64k)   measured decode
///   31       7000 MiB            36.3 t/s
///   32       6705 MiB            33.2 t/s
///   33       6163 MiB            34.4 t/s
///   34       5778 MiB            ~33 t/s
///
/// The curve is not linear because the model is hybrid (a full-attention layer every 4th
/// block), so a calibrated linear approximation is used and the result is clamped.
/// No model is allowed to be evicted to shared system memory: that silently drops
/// throughput by 3-5x, which is exactly what this guard prevents.
/// </summary>
public static class VramBudget
{
    /// <summary>Headroom kept free so the Windows desktop and a browser cannot push the model out of VRAM.</summary>
    private const long SafetyMarginMb = 450;

    /// <summary>Dense weights + output layer + compute buffers, MiB.</summary>
    private const double BaseMb = 2800.0;

    /// <summary>Expert weights per transformer block kept on the GPU, MiB (Q4_K_M, 256 experts).</summary>
    private const double PerGpuBlockMb = 420.0;

    private static readonly object Sync = new();
    private static (DateTime At, long? FreeMb) _cache = (DateTime.MinValue, null);

    /// <summary>Free device memory in MiB, cached for a few seconds; null when nvidia-smi is unavailable.</summary>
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

    /// <summary>Approximate VRAM needed by the model itself at a given layer split and context length.</summary>
    public static double EstimateModelVramMb(int nCpuMoe, int blockCount, int contextSize)
    {
        var layers = Math.Clamp(blockCount > 0 ? blockCount : 41, 1, 512);
        var gpuBlocks = Math.Clamp(layers - nCpuMoe, 0, layers);
        // 64k of q8_0 KV cache costs roughly 580 MiB on this model; scale down for smaller contexts.
        var kvMb = Math.Min(600.0, 600.0 * Math.Max(0, contextSize) / 65536.0);
        return BaseMb + gpuBlocks * PerGpuBlockMb + kvMb - 600.0;
    }

    /// <summary>
    /// Smallest number of CPU experts that still fits. Prefers more GPU layers only when there is
    /// provable free memory for them. Never returns a split that would spill into shared memory.
    /// </summary>
    public static int SuggestNCpuMoe(int blockCount, int contextSize, long? freeVramMb = null, int? fallback = null)
    {
        var layers = Math.Clamp(blockCount > 0 ? blockCount : 41, 1, 512);
        var fallbackValue = Math.Clamp(fallback ?? 33, 0, layers);
        var free = freeVramMb ?? QueryFreeVramMb();
        if (free is not { } freeMb || freeMb <= 0) return fallbackValue;

        var budget = freeMb - SafetyMarginMb;
        for (var nCpuMoe = 0; nCpuMoe <= layers; nCpuMoe++)
        {
            if (EstimateModelVramMb(nCpuMoe, layers, contextSize) <= budget)
                return nCpuMoe;
        }

        return layers;
    }
}
