using System.Globalization;
using LolikBackend.Contracts;

namespace LolikBackend.Supervisor;

/// <summary>
/// Maps a profile argument object onto llama-server.exe command-line flags.
/// Only known flags are emitted so a typo in a profile cannot silently corrupt a launch.
/// </summary>
public static class ProfileArgsBuilder
{
    public static List<string> Build(string modelPath, ProfileArgs args, int port)
    {
        var argv = new List<string>
        {
            "-m", modelPath,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--jinja",
            "--metrics",
            "--no-webui",
        };

        if (args.ContextSize is > 0) { argv.Add("-c"); argv.Add(args.ContextSize.Value.ToString(CultureInfo.InvariantCulture)); }
        if (args.NGpuLayers is >= 0) { argv.Add("-ngl"); argv.Add(args.NGpuLayers.Value.ToString(CultureInfo.InvariantCulture)); }
        if (args.NCpuMoe is > 0) { argv.Add("--n-cpu-moe"); argv.Add(args.NCpuMoe.Value.ToString(CultureInfo.InvariantCulture)); }
        if (args.Threads is > 0) { argv.Add("-t"); argv.Add(args.Threads.Value.ToString(CultureInfo.InvariantCulture)); }
        if (args.Batch is > 0) { argv.Add("-b"); argv.Add(args.Batch.Value.ToString(CultureInfo.InvariantCulture)); }
        if (args.Ubatch is > 0) { argv.Add("-ub"); argv.Add(args.Ubatch.Value.ToString(CultureInfo.InvariantCulture)); }

        if (IsCacheType(args.CacheTypeK)) { argv.Add("-ctk"); argv.Add(args.CacheTypeK!); }
        if (IsCacheType(args.CacheTypeV)) { argv.Add("-ctv"); argv.Add(args.CacheTypeV!); }

        var fa = args.FlashAttn?.Trim().ToLowerInvariant();
        if (fa is "on" or "off" or "auto") { argv.Add("-fa"); argv.Add(fa); }

        if (args.Mmap == false) argv.Add("--no-mmap");
        else if (args.Mmap == true) argv.Add("--mmap");

        if (!string.IsNullOrWhiteSpace(args.SpecType))
        {
            argv.Add("--spec-type");
            argv.Add(args.SpecType!);
            if (!string.IsNullOrWhiteSpace(args.SpecDraftModelPath))
            {
                argv.Add("-md");
                argv.Add(args.SpecDraftModelPath!);
            }
            if (args.SpecNMax is > 0)
            {
                argv.Add("--spec-draft-n-max");
                argv.Add(args.SpecNMax.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        return argv;
    }

    public static string FormatForLog(IEnumerable<string> argv)
    {
        // Quote only for display, never for execution.
        return string.Join(' ', argv.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
    }

    private static bool IsCacheType(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Trim().ToLowerInvariant() is "f16" or "f32" or "bf16" or "q8_0" or "q4_0" or "q4_1" or "q5_0" or "q5_1" or "iq4_nl";
}
