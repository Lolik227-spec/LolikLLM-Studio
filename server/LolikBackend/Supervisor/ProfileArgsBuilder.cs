using System.Globalization;
using LolikBackend.Contracts;

namespace LolikBackend.Supervisor;

/// <summary>
/// Maps a profile argument object onto llama-server.exe command-line flags.
/// Every value is validated against the profile schema first; an invalid profile is rejected
/// (HTTP 400) instead of being silently dropped, so a typo cannot corrupt a launch.
/// </summary>
public static class ProfileArgsBuilder
{
    private const string SpecDraftDflash2 = "draft-dflash2";

    private static readonly HashSet<string> CacheTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "f16", "f32", "bf16", "q8_0", "q4_0", "q4_1", "q5_0", "q5_1", "iq4_nl",
    };

    private static readonly HashSet<string> FlashAttnValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "on", "off", "auto",
    };

    public static List<string> Build(string modelPath, ProfileArgs args, int port)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("A model path is required.", nameof(modelPath));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "llama-server port must be 1..65535.");
        if (args is null) throw new ArgumentNullException(nameof(args));

        Validate(args);

        var argv = new List<string>
        {
            "-m", modelPath,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--jinja",
            "--metrics",
            "--no-webui",
            // one slot: idle slots add a full expert pass each decode step and cut throughput 2-4x
            "--parallel", "1",
        };

        if (args.ContextSize is { } context)
        {
            argv.Add("-c");
            argv.Add(context.ToString(CultureInfo.InvariantCulture));
        }

        if (args.NGpuLayers is { } ngl)
        {
            argv.Add("-ngl");
            argv.Add(ngl.ToString(CultureInfo.InvariantCulture));
        }

        if (args.NCpuMoe is > 0)
        {
            argv.Add("--n-cpu-moe");
            argv.Add(args.NCpuMoe.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (args.ExpertCacheMb is > 0)
        {
            argv.Add("--moe-cache-mib");
            argv.Add(args.ExpertCacheMb.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (args.ExpertCacheCpuShare is { } share)
        {
            argv.Add("--moe-cache-cpu-share");
            argv.Add(share.ToString("0.###", CultureInfo.InvariantCulture));
        }

        if (args.Threads is { } threads)
        {
            argv.Add("-t");
            argv.Add(threads.ToString(CultureInfo.InvariantCulture));
        }

        if (args.Batch is { } batch)
        {
            argv.Add("-b");
            argv.Add(batch.ToString(CultureInfo.InvariantCulture));
        }

        if (args.Ubatch is { } ubatch)
        {
            argv.Add("-ub");
            argv.Add(ubatch.ToString(CultureInfo.InvariantCulture));
        }

        if (args.CacheTypeK is { Length: > 0 } ctk)
        {
            argv.Add("--cache-type-k");
            argv.Add(ctk.Trim().ToLowerInvariant());
        }

        if (args.CacheTypeV is { Length: > 0 } ctv)
        {
            argv.Add("--cache-type-v");
            argv.Add(ctv.Trim().ToLowerInvariant());
        }

        if (args.FlashAttn is { Length: > 0 } flashAttn)
        {
            argv.Add("-fa");
            argv.Add(flashAttn.Trim().ToLowerInvariant());
        }

        // This llama.cpp build has no --no-mmap; mmap is the default and an explicit
        // "none" loading mode is the supported opt-out.
        if (args.Mmap == false)
        {
            argv.Add("--load-mode");
            argv.Add("none");
        }

        if (!string.IsNullOrWhiteSpace(args.SpecType))
        {
            argv.Add("--spec-type");
            argv.Add(args.SpecType.Trim());

            if (!string.IsNullOrWhiteSpace(args.SpecDraftModelPath))
            {
                argv.Add("-md");
                argv.Add(args.SpecDraftModelPath.Trim());
            }

            if (args.SpecNMax is { } specNMax)
            {
                argv.Add("--spec-draft-n-max");
                argv.Add(specNMax.ToString(CultureInfo.InvariantCulture));
            }
        }

        return argv;
    }

    private static void Validate(ProfileArgs args)
    {
        RequireRange(args.NGpuLayers, 0, 512, "nGpuLayers");
        RequireRange(args.NCpuMoe, 0, 512, "nCpuMoe");
        RequireRange(args.Threads, 1, 256, "threads");
        RequireRange(args.Batch, 1, 16384, "batch");
        RequireRange(args.Ubatch, 1, 8192, "ubatch");
        RequireRange(args.ContextSize, 1, 8 * 1024 * 1024, "contextSize");
        RequireRange(args.SpecNMax, 1, 256, "specNMax");
        RequireRange(args.ExpertCacheMb, 0, 1024 * 1024, "expertCacheMb");

        if (args.Batch is { } batch && args.Ubatch is { } ubatch && ubatch > batch)
            throw new ArgumentException("ubatch must not exceed batch.");

        if (!string.IsNullOrWhiteSpace(args.CacheTypeK) && !CacheTypes.Contains(args.CacheTypeK.Trim()))
            throw new ArgumentException($"cacheTypeK '{args.CacheTypeK}' is not supported. Allowed: {string.Join(", ", CacheTypes)}.");
        if (!string.IsNullOrWhiteSpace(args.CacheTypeV) && !CacheTypes.Contains(args.CacheTypeV.Trim()))
            throw new ArgumentException($"cacheTypeV '{args.CacheTypeV}' is not supported. Allowed: {string.Join(", ", CacheTypes)}.");

        if (!string.IsNullOrWhiteSpace(args.FlashAttn) && !FlashAttnValues.Contains(args.FlashAttn.Trim()))
            throw new ArgumentException("flashAttn must be one of: on, off, auto.");

        if (args.ExpertCacheCpuShare is { } share && (share < 0 || share > 1))
            throw new ArgumentException("expertCacheCpuShare must be within 0..1.");

        if (!string.IsNullOrWhiteSpace(args.SpecType))
        {
            if (!string.Equals(args.SpecType.Trim(), SpecDraftDflash2, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"specType '{args.SpecType}' is not supported. Allowed: {SpecDraftDflash2}.");

            if (!string.IsNullOrWhiteSpace(args.SpecDraftModelPath))
            {
                var draft = args.SpecDraftModelPath.Trim();
                if (!File.Exists(draft))
                    throw new ArgumentException($"specDraftModelPath '{draft}' does not exist.");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(args.SpecDraftModelPath))
                throw new ArgumentException("specDraftModelPath requires specType to be set.");
            if (args.SpecNMax is not null)
                throw new ArgumentException("specNMax requires specType to be set.");
        }
    }

    private static void RequireRange(int? value, int min, int max, string name)
    {
        if (value is { } v && (v < min || v > max))
            throw new ArgumentOutOfRangeException(name, $"{name} must be within {min}..{max}.");
    }

    public static string FormatForLog(IEnumerable<string> argv)
    {
        // Quote only for display, never for execution.
        return string.Join(' ', argv.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
    }
}
