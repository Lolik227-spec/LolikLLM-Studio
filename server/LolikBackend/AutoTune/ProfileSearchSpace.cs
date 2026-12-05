using System.Text.Json;
using LolikBackend.Contracts;

namespace LolikBackend.AutoTune;

public sealed record TrialCandidate(string Mode, ProfileArgs Args, string Description);

/// <summary>
/// Data-driven AutoTune search space. The number of blocks whose experts stay on the CPU is
/// derived from the model size and the VRAM that is free right now, then perturbed by a couple
/// of blocks in both directions. Everything else is a small set of levers that were actually
/// measured to matter on this class of hardware (threads, batch/ubatch, KV type, flash-attn).
///
/// Measured on RTX 2060 SUPER 8 GiB + Ryzen 5 5500 (see docs/EXPERIMENTS.md):
///   - speculative decoding with the DFlash2 draft loses 15-30% here and is only probed once
///     in "experimental";
///   - the MoE expert cache loses 3-8x and is intentionally absent;
///   - 64k context costs only ~2 t/s versus 8k, so every non-lowmem mode uses 64k.
/// </summary>
public static class ProfileSearchSpace
{
    private const int ProductContext = 65536;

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
        var modelCtx = model.ContextLength is > 0 ? model.ContextLength.Value : ProductContext;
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
                    list.Add(C("stable", T(threads - 2), 2048, 512, "q8_0", false, true, Ctx(ProductContext), 0, "product default: 64k q8_0 KV, VRAM-fitted split"));
                    list.Add(C("stable", T(threads - 2), 2048, 512, "f16", false, true, Ctx(16384), 2, "f16 KV, extra CPU experts"));
                    break;

                case "balanced":
                    list.Add(C("balanced", T(threads - 2), 2048, 512, "q8_0", false, true, Ctx(ProductContext), -1, "one more GPU block"));
                    list.Add(C("balanced", T(threads - 2), 2048, 512, "q8_0", false, true, Ctx(ProductContext), 1, "one more CPU block"));
                    list.Add(C("balanced", T(threads - 2), 4096, 1024, "q8_0", false, true, Ctx(ProductContext), 0, "larger batch"));
                    break;

                case "turbo":
                    list.Add(C("turbo", T(threads - 2), 2048, 1024, "q8_0", false, true, Ctx(ProductContext), 0, "ubatch 1024"));
                    list.Add(C("turbo", T(threads), 2048, 512, "q8_0", false, true, Ctx(ProductContext), 0, "all logical threads"));
                    list.Add(C("turbo", T(threads - 2), 2048, 512, "q8_0", false, true, Ctx(ProductContext), -2, "two more GPU blocks"));
                    break;

                case "experimental":
                    list.Add(C("experimental", T(threads - 2), 2048, 512, "q8_0", hasDraft, true, Ctx(ProductContext), 0, "speculative DFlash2 probe"));
                    list.Add(C("experimental", T(threads - 2), 2048, 512, "q8_0", false, false, Ctx(ProductContext), 0, "flash-attention off probe"));
                    list.Add(C("experimental", T(8), 2048, 512, "q4_0", false, true, Ctx(ProductContext), 0, "q4_0 KV probe"));
                    break;

                case "lowmem":
                    list.Add(C("lowmem", T(threads - 2), 1024, 256, "q8_0", false, true, Ctx(16384), 4, "16k context, more CPU experts"));
                    list.Add(C("lowmem", T(6), 512, 128, "q8_0", false, true, Ctx(4096), 8, "minimum batch, aggressive CPU offload"));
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
    /// How many transformer blocks' MoE weights must stay on the CPU so that the model plus its
    /// KV cache still fits in the VRAM that is free right now. Delegates to the same calibrated
    /// budget used by the launcher (see <see cref="Supervisor.VramBudget"/>), so AutoTune never
    /// proposes a split that would spill into shared memory. Returns null for dense models.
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
        return Supervisor.VramBudget.SuggestNCpuMoe(layers, ProductContext, freeVramMb);
    }

    private static readonly JsonSerializerOptions JsonIoOptions = new(JsonSerializerDefaults.Web);
}
