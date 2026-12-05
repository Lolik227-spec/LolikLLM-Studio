using System.Text.Json;
using LolikBackend.Contracts;

namespace LolikBackend.AutoTune;

public sealed record TrialCandidate(string Mode, ProfileArgs Args, string Description);

/// <summary>
/// Data-driven AutoTune search space. The number of experts kept on CPU is estimated from
/// the GGUF size and currently free VRAM, then perturbed; the rest of the candidates are
/// bounded combinations of threads, batch/ubatch, KV cache type, flash-attention and
/// speculative decoding. No random numbers, no fabricated measurements.
/// </summary>
public static class ProfileSearchSpace
{
    private const double Mb = 1024.0 * 1024.0;

    public static List<TrialCandidate> Build(
        ModelInfo model,
        IReadOnlyList<string> modes,
        long? freeVramMb,
        string? draftModelPath,
        int logicalThreads,
        int maxPerMode = 4)
    {
        var candidates = new List<TrialCandidate>();
        var estimate = EstimateCpuMoe(model, freeVramMb);
        var isMoe = estimate is not null;
        var modelCtx = model.ContextLength is > 0 ? model.ContextLength.Value : 8192;
        var threads = logicalThreads > 0 ? logicalThreads : Environment.ProcessorCount;
        var hasDraft = !string.IsNullOrWhiteSpace(draftModelPath) && File.Exists(draftModelPath);
        var layerCap = long.TryParse(model.BlockCount, out var blockCount) && blockCount > 0
            ? (int)Math.Min(blockCount, 512)
            : 128;

        int T(int wanted) => Math.Clamp(Math.Min(wanted, threads), 1, 64);
        int Ctx(int wanted) => Math.Min(modelCtx, wanted);
        int? Moe(int delta) => isMoe ? Math.Clamp((estimate ?? 0) + delta, 0, layerCap) : null;

        foreach (var mode in modes)
        {
            var list = new List<TrialCandidate>();
            switch (mode)
            {
                case "stable":
                    list.Add(C("stable", T(6), 1024, 256, "f16", false, true, Ctx(8192), 0, "conservative f16 KV, single batch"));
                    list.Add(C("stable", T(8), 2048, 512, "f16", false, true, Ctx(8192), 0, "8 threads, larger batch"));
                    break;

                case "balanced":
                    list.Add(C("balanced", T(6), 2048, 512, "q8_0", false, true, Ctx(8192), 0, "q8_0 KV, 6 threads"));
                    list.Add(C("balanced", T(8), 2048, 512, "q8_0", false, true, Ctx(8192), 0, "q8_0 KV, 8 threads"));
                    list.Add(C("balanced", T(6), 1024, 256, "f16", false, true, Ctx(8192), 0, "f16 KV fallback"));
                    break;

                case "turbo":
                    list.Add(C("turbo", T(8), 4096, 1024, "q8_0", hasDraft, true, Ctx(8192), -4, "large batch, speculative if draft present"));
                    list.Add(C("turbo", T(12), 2048, 512, "q8_0", hasDraft, true, Ctx(8192), -4, "12 threads, speculative if draft present"));
                    list.Add(C("turbo", T(8), 4096, 1024, "q8_0", false, true, Ctx(8192), 0, "large batch, no speculation"));
                    break;

                case "experimental":
                    list.Add(C("experimental", T(4), 2048, 512, "q8_0", hasDraft, true, Ctx(8192), 4, "4 threads, extra CPU experts"));
                    list.Add(C("experimental", T(8), 4096, 1024, "q8_0", hasDraft, false, Ctx(8192), 0, "flash-attention off probe"));
                    list.Add(C("experimental", T(8), 2048, 512, "f16", hasDraft, true, Ctx(8192), 8, "f16 KV, extra CPU experts"));
                    break;

                case "lowmem":
                    list.Add(C("lowmem", T(4), 1024, 256, "q8_0", false, true, Ctx(4096), 8, "small context, more experts on CPU"));
                    list.Add(C("lowmem", T(6), 512, 128, "q8_0", false, true, Ctx(4096), 12, "minimum batch, aggressive CPU offload"));
                    break;
            }

            // Deduplicate and cap.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = 0;
            foreach (var candidate in list)
            {
                var key = JsonSerializer.Serialize(candidate.Args, JsonIoOptions);
                if (!seen.Add(key)) continue;
                candidates.Add(candidate);
                if (++kept >= maxPerMode) break;
            }
        }

        return candidates;

        TrialCandidate C(string mode, int threadCount, int batch, int ubatch, string kv, bool spec, bool fa,
            int context, int moeDelta, string description)
        {
            var args = new ProfileArgs
            {
                NGpuLayers = 99,
                NCpuMoe = Moe(moeDelta),
                Threads = threadCount,
                Batch = batch,
                Ubatch = ubatch,
                ContextSize = context,
                CacheTypeK = kv,
                CacheTypeV = kv,
                FlashAttn = fa ? "on" : "off",
                Mmap = true,
                SpecType = spec ? "draft-dflash2" : null,
                SpecNMax = spec ? 7 : null,
                SpecDraftModelPath = spec ? draftModelPath : null,
                ExpertCacheMb = 0,
            };
            return new TrialCandidate(mode, args, description);
        }
    }

    /// <summary>
    /// Rough but honest estimate of how many transformer blocks' MoE weights must stay on the
    /// CPU so the rest fits in ~90% of free VRAM. nCpuMoe is a layer count, not an expert count.
    /// Returns null for dense models.
    /// </summary>
    public static int? EstimateCpuMoe(ModelInfo model, long? freeVramMb)
    {
        var arch = (model.Arch ?? "").ToLowerInvariant();
        var isMoe = arch.Contains("moe") || arch.Contains("mixtral")
                    || (long.TryParse(model.ExpertCount, out var ec) && ec > 1);
        if (!isMoe) return null;

        var layers = long.TryParse(model.BlockCount, out var blockCount) && blockCount > 0
            ? (int)Math.Min(blockCount, 512)
            : 32;
        var modelMb = Math.Max(1.0, model.SizeBytes / Mb);
        var usable = Math.Max(0.0, (freeVramMb ?? 0) * 0.90);
        var excess = Math.Max(0.0, modelMb - usable);

        // MoE expert weights are the bulk of a MoE model; per-layer share is ~60% of total.
        var perLayerMb = Math.Max(8.0, modelMb * 0.60 / layers);
        var estimate = (int)Math.Round(excess / perLayerMb);
        return Math.Clamp(estimate, 0, layers);
    }

    private static readonly JsonSerializerOptions JsonIoOptions = new(JsonSerializerDefaults.Web);
}
