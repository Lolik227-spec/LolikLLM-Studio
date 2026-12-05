using System.Diagnostics;
using System.Globalization;
using LolikBackend.Contracts;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.Modes;

/// <summary>Point-in-time device memory reading used by the fit planner.</summary>
public sealed record VramSnapshot(
    long? TotalMb,
    long? UsedMb,
    long? FreeMb,
    string? Name,
    string Source,
    bool TimedOut,
    DateTimeOffset SampledAt)
{
    public bool Available => FreeMb is > 0;

    public static readonly VramSnapshot Unknown =
        new(null, null, null, null, "unavailable", false, DateTimeOffset.MinValue);
}

/// <summary>
/// Queries free dedicated VRAM. nvidia-smi is the primary source because it is the only one that
/// reports *free* memory accurately on Windows; WMI is only a last-resort fallback for machines
/// without the NVIDIA tool and cannot report free memory.
/// </summary>
public sealed class VramProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RuntimeOptions _runtime;
    private (DateTime At, VramSnapshot Snapshot) _cache = (DateTime.MinValue, VramSnapshot.Unknown);

    public VramProbe(RuntimeOptions runtime)
    {
        _runtime = runtime;
    }

    public async Task<VramSnapshot> GetAsync(bool refresh = false, CancellationToken ct = default)
    {
        // Test mode must not spawn nvidia-smi or touch the GPU. A fixture value lets API smoke
        // tests verify planner decisions without a live device.
        if (_runtime.TestMode)
        {
            if (long.TryParse(Environment.GetEnvironmentVariable("LOLIK_TEST_VRAM_FREE_MB"),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var fixtureFree) &&
                fixtureFree > 0)
            {
                const long desktopUsedMb = 919; // matches the measured 7,088-free / 8,007-total box
                return new VramSnapshot(fixtureFree + desktopUsedMb, desktopUsedMb, fixtureFree,
                    "test-fixture", "test", false, DateTimeOffset.UtcNow);
            }

            return VramSnapshot.Unknown;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && DateTime.UtcNow - _cache.At < CacheTtl)
                return _cache.Snapshot;

            var nvidia = await QueryNvidiaAsync(ct).ConfigureAwait(false);

            // nvidia-smi is authoritative. Only fall back to WMI when the tool itself is absent;
            // a timeout means the GPU is busy, and a stale total would be worse than "unknown".
            var snapshot = nvidia.Snapshot;
            if (snapshot is null && !nvidia.TimedOut)
                snapshot = await QueryWmiAsync(ct).ConfigureAwait(false);

            if (snapshot is null)
                snapshot = nvidia.TimedOut
                    ? new VramSnapshot(null, null, null, null, "nvidia-smi", true, DateTimeOffset.UtcNow)
                    : VramSnapshot.Unknown;

            _cache = (DateTime.UtcNow, snapshot);
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Last reading without starting a probe (may be Unknown before the first query).</summary>
    public VramSnapshot Cached => _cache.Snapshot;

    /// <summary>
    /// Dedicated VRAM held by one process. Null when nvidia-smi cannot attribute memory
    /// (WDDM sometimes reports nothing for a process); the caller then falls back to a plan estimate.
    /// </summary>
    public async Task<long?> GetProcessUsedMbAsync(int pid, CancellationToken ct = default)
    {
        if (_runtime.TestMode || pid <= 0) return null;

        foreach (var candidate in NvidiaCandidates())
        {
            if (candidate.Contains(Path.DirectorySeparatorChar) && !File.Exists(candidate))
                continue;

            var result = await RunAsync(
                candidate,
                "--query-compute-apps=pid,used_memory --format=csv,noheader,nounits",
                Timeout,
                ct).ConfigureAwait(false);

            if (result.TimedOut) return null;
            if (string.IsNullOrWhiteSpace(result.Output)) continue;

            long total = 0;
            foreach (var row in result.Output.Split('\n',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = row.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length < 2) continue;
                if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rowPid) &&
                    rowPid == pid &&
                    TryParseLong(parts[1], out var used))
                    total += used;
            }

            return total > 0 ? total : null;
        }

        return null;
    }

    private static IEnumerable<string> NvidiaCandidates()
    {
        yield return "nvidia-smi";

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(system))
            yield return Path.Combine(system, "nvidia-smi.exe");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
            yield return Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
    }

    private static async Task<(VramSnapshot? Snapshot, bool TimedOut)> QueryNvidiaAsync(CancellationToken ct)
    {
        foreach (var candidate in NvidiaCandidates())
        {
            if (candidate.Contains(Path.DirectorySeparatorChar) && !File.Exists(candidate))
                continue;

            var result = await RunAsync(
                candidate,
                "--query-gpu=memory.total,memory.used,memory.free --format=csv,noheader,nounits",
                Timeout,
                ct).ConfigureAwait(false);

            if (result.TimedOut) return (null, true);
            if (string.IsNullOrWhiteSpace(result.Output)) continue;

            var line = result.Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (line is null) continue;

            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3) continue;
            if (!TryParseLong(parts[0], out var total) ||
                !TryParseLong(parts[1], out var used) ||
                !TryParseLong(parts[2], out var free))
                continue;

            return (new VramSnapshot(total, used, free, null, "nvidia-smi", false,
                DateTimeOffset.UtcNow), false);
        }

        return (null, false);
    }

    /// <summary>
    /// Last-resort fallback. Win32_VideoController.AdapterRAM is frequently capped or stale, so
    /// only the total is reported and free memory stays unknown. The planner then refuses to claim
    /// that a mode "fits" and lets the engine surface the real allocation error.
    /// </summary>
    private static async Task<VramSnapshot?> QueryWmiAsync(CancellationToken ct)
    {
        var result = await RunAsync(
            "powershell",
            "-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_VideoController | " +
            "Sort-Object AdapterRAM -Descending | Select-Object -First 1 -ExpandProperty AdapterRAM)\"",
            Timeout,
            ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(result.Output)) return null;
        var first = result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (first is null ||
            !ulong.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ||
            bytes == 0)
            return null;

        return new VramSnapshot((long)(bytes / (1024UL * 1024UL)), null, null,
            null, "wmi", false, DateTimeOffset.UtcNow);
    }

    private static async Task<(string? Output, bool TimedOut)> RunAsync(
        string fileName, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return (null, false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(linked.Token);
                var stderr = process.StandardError.ReadToEndAsync(linked.Token);
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                var output = await stdout.ConfigureAwait(false);
                _ = await stderr.ConfigureAwait(false);
                return (process.ExitCode == 0 ? output : null, false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (null, !ct.IsCancellationRequested);
            }
        }
        catch
        {
            return (null, false);
        }
    }

    private static bool TryParseLong(string value, out long result) =>
        long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result) &&
        result >= 0;
}

/// <summary>
/// Coarse VRAM planner for the switchable modes. It is deliberately conservative: the goal is to
/// avoid silently spilling CUDA allocations into Windows shared memory, not to predict throughput.
/// All numbers are approximate and every constant is documented.
/// </summary>
public static class ModeFitConstants
{
    /// <summary>
    /// Weights + compute buffer for the fully offloaded 9B Turbo, in MiB. This is calibrated from
    /// the verified free-after rows rather than the raw GGUF size (5,637 MiB), which overstates
    /// resident VRAM because not every mapped page stays on the device.
    ///
    /// Derivation (7,088 MiB free before load, 8 full-attention layers):
    ///   turbo-9b-long 64k q8_0, no draft: 7,088 - 875 = 6,213 MiB used, minus 1,088 MiB KV = 5,125
    ///   turbo-9b-xxl 131k q4_0, no draft: 7,088 - 557 = 6,531 MiB used, minus 1,152 MiB KV = 5,379
    /// 5,125 MiB reproduces the 64k row exactly and stays 254 MiB under the 128k row, which is the
    /// conservative direction. With the 300 MiB margin this still passes the measured Fast and
    /// Balanced draft rows (they leave 229/175 MiB after load, reported as tight by the post-load
    /// pressure check) and still refuses 128k q8_0 and 256k q4_0.
    /// </summary>
    public const double TurboResidentBaseMb = 5_125.0;

    /// <summary>0.68 GiB DFlash draft weights.</summary>
    public const double DraftWeightsMb = 696.0;

    /// <summary>0.15 GiB draft runtime (KV, graph, buffers).</summary>
    public const double DraftRuntimeMb = 153.6;

    /// <summary>Safety margin kept free after the estimate.</summary>
    public const double SafetyMarginMb = 300.0;

    /// <summary>
    /// Extra MiB the 35B Smart launch needs beyond its calibrated weights+KV. The CUDA context and
    /// the lazily initialised MMA/MMQ modules allocate on first use, after the weights are already
    /// resident; measured on this machine the 35B loads at ~7.4 GiB free but dies with
    /// <c>cudaErrorSharedObjectInitFailed</c> in <c>ggml_cuda_mul_mat_q</c> when the same launch
    /// starts at ~7.0 GiB free. The 300 MiB generic margin alone was not enough because the MoE
    /// calibration does not include a runtime context at all.
    /// </summary>
    public const double CudaRuntimeReserveMb = 350.0;

    /// <summary>Below this much free VRAM after launch the GUI is told <c>vram_tight</c>.</summary>
    public const long TightFreeMb = 300;

    /// <summary>Below this much free VRAM after launch the GUI is told <c>vram_pressure</c>.</summary>
    public const long PressureFreeMb = 150;

    /// <summary>
    /// KV cache size in MiB for the 9B (32 blocks, 8 full-attention layers at interval 4, 4 KV
    /// heads x 256 head dim -> 16,384 K/V values per token). q8_0 is 17,408 bytes/token,
    /// q4_0 is 9,216 bytes/token. q4_0 is only used by the experimental long modes.
    ///
    /// q8_0:  8k 136, 16k 272, 32k 544, 64k 1,088, 128k 2,176, 256k 4,352
    /// q4_0:  8k  72, 16k 144, 32k 288, 64k   576, 128k 1,152, 256k 2,304
    /// </summary>
    private static readonly (int Context, double Mb)[] KvQ8 =
    {
        (8_192, 136), (16_384, 272), (32_768, 544), (65_536, 1_088), (131_072, 2_176), (262_144, 4_352),
    };

    private static readonly (int Context, double Mb)[] KvQ4 =
    {
        (8_192, 72), (16_384, 144), (32_768, 288), (65_536, 576), (131_072, 1_152), (262_144, 2_304),
    };

    /// <summary>
    /// Context sizes the GUI may offer as an explicit reduction, largest first. Starts at 131,072
    /// so a 262,144 request is pointed at a context that is actually known to fit on 8 GB.
    /// </summary>
    public static readonly int[] ContextLadder =
    {
        131_072, 98_304, 65_536, 49_152, 32_768, 16_384, 8_192, 4_096,
    };

    public static double KvMb(string kvCacheType, int context)
    {
        var table = string.Equals(kvCacheType, "q4_0", StringComparison.OrdinalIgnoreCase) ? KvQ4 : KvQ8;
        return Interpolate(table, Math.Max(0, context));
    }

    private static double Interpolate((int Context, double Mb)[] table, int context)
    {
        if (context <= table[0].Context)
            return table[0].Mb * context / table[0].Context;

        if (context >= table[^1].Context)
        {
            var last = table[^1];
            var previous = table[^2];
            var slope = (last.Mb - previous.Mb) / (last.Context - previous.Context);
            return last.Mb + (context - last.Context) * slope;
        }

        for (var i = 0; i < table.Length - 1; i++)
        {
            var (lowContext, lowMb) = table[i];
            var (highContext, highMb) = table[i + 1];
            if (context < lowContext || context > highContext) continue;
            return lowMb + (context - lowContext) * (highMb - lowMb) / (highContext - lowContext);
        }

        return table[^1].Mb;
    }
}

/// <summary>The planner's decision for one requested mode/context/draft combination.</summary>
public sealed record ModeFit(
    bool? Fits,
    long? FreeMb,
    double RequiredMb,
    bool DraftEnabled,
    int EffectiveContext,
    string Reason,
    int SuggestedContext,
    bool ContextReduced,
    string? Message)
{
    /// <summary>Free VRAM the estimate expects to remain after loading.</summary>
    public long? FreeAfterMb => FreeMb is { } free ? (long)Math.Round(free - RequiredMb) : null;

    /// <summary>
    /// Always false: an automatic reduction never drops the draft silently in the refusal path;
    /// it is reported so the GUI can offer "retry without draft" as an explicit choice.
    /// </summary>
    public bool SuggestedDraft { get; init; }

    /// <summary>True when the estimate leaves less than the safety margin but still fits.</summary>
    public bool Tight => Fits == true && FreeAfterMb is { } after && after < ModeFitConstants.TightFreeMb;

    public static ModeFit Unknown(string reason, int context) =>
        new(null, null, 0, false, context, reason, context, false, null);
}

public static class ModeFitPlanner
{
    /// <summary>
    /// Plans a launch. <paramref name="requestedContext"/> is the context the caller explicitly
    /// asked for (explicit consent), or null for the mode's built-in default. A mode never grows
    /// past its own definition, and never truncates silently: an oversized request is reported as
    /// not fitting plus a suggested context.
    /// </summary>
    public static ModeFit Plan(
        ModeDefinition definition,
        Profile? profile,
        VramSnapshot vram,
        bool draftRequested,
        int? requestedContext)
    {
        var ceiling = definition.ContextSize;
        var baseline = Math.Min(definition.DefaultContextSize, ceiling);
        var requested = requestedContext ?? profile?.Args.ContextSize ?? baseline;
        var effective = Math.Clamp(Math.Min(requested, ceiling), 1_024, ceiling);

        if (!File.Exists(definition.ModelPath))
            return new ModeFit(false, vram.FreeMb, 0, false, effective, "model_missing",
                SuggestContext(definition, profile, vram, effective), false,
                $"Model file was not found at '{definition.ModelPath}'.");

        var draftWanted = definition.DraftAllowed && draftRequested;

        // An explicit request above the mode ceiling is never clamped silently: the caller asked
        // for a size this mode cannot serve, so refuse and point at the real maximum.
        if (requestedContext is { } explicitContext && explicitContext > ceiling)
        {
            return new ModeFit(false, vram.FreeMb,
                RequiredMb(definition, profile, ceiling, draftWanted), draftWanted, ceiling,
                "context_exceeds_mode_ceiling", ceiling, true,
                $"Requested context {explicitContext} tokens exceeds the {definition.Title} " +
                $"maximum of {ceiling} tokens.");
        }

        var required = RequiredMb(definition, profile, effective, draftWanted);

        if (vram.FreeMb is not { } freeMb || freeMb <= 0)
        {
            // Without a free-memory reading we never claim the mode fits. Activation is still
            // allowed; the engine's own allocation error is the authoritative answer.
            return new ModeFit(null, vram.FreeMb, required, draftWanted, effective, "vram_unavailable",
                effective, false,
                "Free VRAM is not available; the engine will report allocation errors.");
        }

        if (required <= freeMb)
        {
            // Safety policy: if keeping the draft would leave less than the safety margin, prefer
            // dropping the draft (cheap, no context loss) over running tight.
            if (draftWanted && freeMb - required < ModeFitConstants.SafetyMarginMb)
            {
                var withoutDraft = RequiredMb(definition, profile, effective, draftEnabled: false);
                if (withoutDraft <= freeMb &&
                    freeMb - withoutDraft >= ModeFitConstants.SafetyMarginMb)
                {
                    return new ModeFit(true, freeMb, withoutDraft, false, effective,
                        "draft_disabled_vram_tight",
                        SuggestContext(definition, profile, vram, effective), false,
                        "Draft model disabled: keeping it would leave less than the 300 MiB " +
                        "safety margin.");
                }
            }

            return new ModeFit(true, freeMb, required, draftWanted, effective, "ok",
                SuggestContext(definition, profile, vram, effective), false, null);
        }

        // Step 1: keep the context, drop the draft model. This is an automatic optimization, not a
        // context truncation, so it does not need consent.
        if (draftWanted)
        {
            var withoutDraft = RequiredMb(definition, profile, effective, draftEnabled: false);
            if (withoutDraft <= freeMb)
            {
                return new ModeFit(true, freeMb, withoutDraft, false, effective,
                    "draft_disabled_insufficient_vram",
                    SuggestContext(definition, profile, vram, effective), false,
                    "Draft model disabled: not enough free VRAM with the draft loaded.");
            }
        }

        // Step 2: never truncate automatically. Report the largest context that would fit and let
        // the caller re-request it explicitly.
        var suggested = SuggestContext(definition, profile, vram, effective);
        var contextReduced = suggested < effective;
        var reason = definition.Experimental ? "kv_does_not_fit" : "insufficient_vram";
        return new ModeFit(false, freeMb, required, false, effective, reason, suggested, contextReduced,
            $"Not enough free VRAM for {effective} tokens" +
            (contextReduced ? $"; the largest context that fits is {suggested}." : "."));
    }

    public static double RequiredMb(
        ModeDefinition definition, Profile? profile, int context, bool draftEnabled)
    {
        var args = profile?.Args ?? definition.Args;
        double baseMb;

        if (definition.Family == ModeCatalog.Smart || args.NCpuMoe is > 0)
        {
            // The 35B keeps most expert tensors in system RAM by design. A full-file estimate is
            // meaningless; reuse the measured MoE split calibration and only correct the KV delta.
            // That calibration contains 350 MiB of expert-stream headroom but no CUDA runtime
            // context, so add the measured lazy-module reserve on top; without it a 64k launch at
            // ~7.0 GiB free passes the check and then dies during module initialisation.
            var calibrated = VramBudget.EstimateModelVramMb(args.NCpuMoe ?? 33, 41, 65_536)
                             + ModeFitConstants.CudaRuntimeReserveMb;
            var kvDelta = ModeFitConstants.KvMb(definition.KvCacheType, context)
                          - ModeFitConstants.KvMb(definition.KvCacheType, 65_536);
            var estimate = Math.Max(1_200, calibrated + kvDelta);
            if (draftEnabled)
                estimate += ModeFitConstants.DraftWeightsMb + ModeFitConstants.DraftRuntimeMb;
            return Math.Round(estimate, 1);
        }
        else
        {
            // 9B Turbo: weights + compute are folded into the measured base (see
            // ModeFitConstants.TurboResidentBaseMb); only the KV share varies with context.
            baseMb = ModeFitConstants.TurboResidentBaseMb +
                     ModeFitConstants.KvMb(definition.KvCacheType, context);
        }

        var required = baseMb + ModeFitConstants.SafetyMarginMb;
        if (draftEnabled)
            required += ModeFitConstants.DraftWeightsMb + ModeFitConstants.DraftRuntimeMb;

        return Math.Round(required, 1);
    }

    /// <summary>
    /// Largest context at or below <paramref name="ceiling"/> that fits without a draft model.
    /// The ladder intentionally starts at 131,072 so a 256k request is pointed at a real next
    /// step instead of pretending 256k works on an 8 GB card.
    /// </summary>
    public static int SuggestContext(
        ModeDefinition definition, Profile? profile, VramSnapshot vram, int ceiling)
    {
        if (vram.FreeMb is not { } freeMb || freeMb <= 0)
            return Math.Min(ceiling, definition.DefaultContextSize);

        var limit = Math.Min(ceiling, definition.ContextSize);
        foreach (var candidate in ModeFitConstants.ContextLadder)
        {
            if (candidate > limit) continue;
            if (RequiredMb(definition, profile, candidate, draftEnabled: false) <= freeMb)
                return candidate;
        }

        return Math.Min(4_096, limit);
    }
}
