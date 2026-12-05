using LolikBackend.Contracts;
using LolikBackend.Storage;

namespace LolikBackend.Modes;

/// <summary>
/// Immutable definition of one switchable main model ("mode"). The profile id doubles as the
/// OpenAI-compatible model id so OpenCode/other clients can select a mode by name.
/// </summary>
public sealed record ModeDefinition(
    string Id,
    string Family,
    string Title,
    string ModelId,
    string ModelPath,
    string ProfileMode,
    int Revision,
    int ContextSize,
    ProfileArgs Args,
    string? DraftModelPath,
    bool DraftAllowed,
    bool Experimental,
    ModeGenerationSettings Generation)
{
    public string ProfileId => ModelId;

    /// <summary>
    /// Context the built-in profile launches with. Normally equal to <see cref="ContextSize"/>;
    /// turbo-9b-xxl keeps a 262144 definition but launches at the verified 131072.
    /// </summary>
    public int DefaultContextSize { get; init; } = ContextSize;

    /// <summary>Draft model state shipped in the built-in profile.</summary>
    public bool DefaultDraftEnabled { get; init; }

    /// <summary>Verified DFlash n-max for the built-in profile (3 is the measured optimum).</summary>
    public int? DefaultDraftNMax { get; init; }

    /// <summary>Measured figures shown in the GUI; null for unmeasured modes.</summary>
    public Measured? MeasuredDefaults { get; init; }

    /// <summary>KV cache element type requested for this mode (both K and V).</summary>
    public string KvCacheType =>
        (Args.CacheTypeK ?? Args.CacheTypeV ?? "q8_0").Trim().ToLowerInvariant();

    public bool DraftAvailable =>
        DraftAllowed && !string.IsNullOrWhiteSpace(DraftModelPath) && File.Exists(DraftModelPath);
}

/// <summary>
/// Product definitions for the switchable main modes. Paths follow the portable model root
/// (E:\lolik LLM\models in the development tree).
/// </summary>
public static class ModeCatalog
{
    public const string Smart = "smart";
    public const string Turbo = "turbo";

    /// <summary>Fresh installs (and settings without a saved mode) start Turbo Balanced.</summary>
    public const string DefaultModeId = "turbo-balanced";

    private static readonly string ModelRoot = AppPaths.DefaultModelDir;
    private static readonly string SmartPath = Path.Combine(
        ModelRoot, "ornith", "Ornith-1.5-35B-A3B-Q4_K_M.gguf");
    private static readonly string TurboPath = Path.Combine(
        ModelRoot, "ornith9b", "Ornith-1.5-9B-Q4_K_M.gguf");
    private static readonly string TurboDraftPath = Path.Combine(
        ModelRoot, "dflash9b", "Ornith-1.5-9B-DFlash-Q4_K_M.gguf");

    private static ProfileArgs TurboArgs(int context, string kvCacheType) => new()
    {
        NGpuLayers = 99,
        Batch = 2048,
        // Measured: ub 256 frees the compute buffer for the 32k+draft variant and is the
        // safer choice for every Turbo mode on this class of GPU.
        Ubatch = 256,
        ContextSize = context,
        CacheTypeK = kvCacheType,
        CacheTypeV = kvCacheType,
        FlashAttn = "on",
        Mmap = true,
    };

    public static readonly ModeDefinition[] All =
    {
        new(
            Id: Smart,
            Family: Smart,
            Title: "Smart",
            ModelId: "smart-35b",
            ModelPath: SmartPath,
            ProfileMode: "stable",
            Revision: 2,
            ContextSize: 65536,
            Args: new ProfileArgs
            {
                NGpuLayers = 99,
                NCpuMoe = 33,
                Threads = 10,
                Batch = 2048,
                Ubatch = 512,
                ContextSize = 65536,
                CacheTypeK = "q8_0",
                CacheTypeV = "q8_0",
                FlashAttn = "on",
                // Measured on this machine: the 35B MoE keeps expert tensors on the CPU, and
                // --load-mode none (no mmap) gave 39.2 t/s vs ~30-32 t/s with mmap.
                Mmap = false,
            },
            DraftModelPath: null,
            DraftAllowed: false,
            Experimental: false,
            Generation: new ModeGenerationSettings
            {
                Temperature = 0.7,
                TopP = 0.95,
                MaxTokens = 4096,
                SystemPrompt = null,
            }),
        new(
            Id: Turbo,
            Family: Turbo,
            Title: "Turbo (Fast)",
            ModelId: "turbo-9b",
            ModelPath: TurboPath,
            ProfileMode: "turbo",
            Revision: 2,
            ContextSize: 8192,
            Args: TurboArgs(8192, "q8_0"),
            DraftModelPath: TurboDraftPath,
            DraftAllowed: true,
            Experimental: false,
            Generation: new ModeGenerationSettings
            {
                Temperature = 0.6,
                TopP = 0.95,
                MaxTokens = 2048,
                SystemPrompt = null,
            })
        {
            DefaultContextSize = 8192,
            DefaultDraftEnabled = true,
            DefaultDraftNMax = 3,
            MeasuredDefaults = new Measured
            {
                DecodeTps = 73.7,
                PrefillTps = 368,
                PeakVramMb = 7963,
            },
        },
        new(
            Id: "turbo-balanced",
            Family: Turbo,
            Title: "Turbo (Balanced)",
            ModelId: "turbo-9b-balanced",
            ModelPath: TurboPath,
            ProfileMode: "turbo",
            Revision: 2,
            ContextSize: 32768,
            Args: TurboArgs(32768, "q8_0"),
            DraftModelPath: TurboDraftPath,
            DraftAllowed: true,
            Experimental: false,
            Generation: new ModeGenerationSettings
            {
                Temperature = 0.6,
                TopP = 0.95,
                MaxTokens = 4096,
                SystemPrompt = null,
            })
        {
            DefaultContextSize = 32768,
            DefaultDraftEnabled = true,
            DefaultDraftNMax = 3,
            MeasuredDefaults = new Measured
            {
                DecodeTps = 73.4,
                PrefillTps = 373,
                PeakVramMb = 7832,
            },
        },
        new(
            Id: "turbo-long",
            Family: Turbo,
            Title: "Turbo (Long)",
            ModelId: "turbo-9b-long",
            ModelPath: TurboPath,
            ProfileMode: "turbo",
            Revision: 2,
            ContextSize: 65536,
            Args: TurboArgs(65536, "q8_0"),
            DraftModelPath: TurboDraftPath,
            DraftAllowed: true,
            Experimental: false,
            Generation: new ModeGenerationSettings
            {
                Temperature = 0.6,
                TopP = 0.95,
                MaxTokens = 4096,
                SystemPrompt = null,
            })
        {
            DefaultContextSize = 65536,
            DefaultDraftEnabled = false,
            DefaultDraftNMax = 3,
            MeasuredDefaults = new Measured
            {
                DecodeTps = 53.0,
                PrefillTps = 438,
                PeakVramMb = 7132,
            },
        },
        new(
            Id: "turbo-xl",
            Family: Turbo,
            Title: "Turbo (XL, experimental)",
            ModelId: "turbo-9b-xl",
            ModelPath: TurboPath,
            ProfileMode: "turbo",
            Revision: 2,
            ContextSize: 131072,
            Args: TurboArgs(131072, "q8_0"),
            DraftModelPath: null,
            DraftAllowed: false,
            Experimental: true,
            Generation: new ModeGenerationSettings
            {
                Temperature = 0.6,
                TopP = 0.95,
                MaxTokens = 4096,
                SystemPrompt = null,
            })
        {
            DefaultContextSize = 131072,
            DefaultDraftEnabled = false,
        },
        new(
            Id: "turbo-xxl",
            Family: Turbo,
            Title: "Turbo (XXL, experimental, Q4 KV)",
            ModelId: "turbo-9b-xxl",
            ModelPath: TurboPath,
            ProfileMode: "turbo",
            Revision: 2,
            // The definition stays at 262144 so the planner can report fits:false and suggest
            // 131072. The built-in profile launches at the verified 131072 q4_0 configuration.
            ContextSize: 262144,
            Args: TurboArgs(262144, "q4_0"),
            DraftModelPath: null,
            DraftAllowed: false,
            Experimental: true,
            Generation: new ModeGenerationSettings
            {
                Temperature = 0.6,
                TopP = 0.95,
                MaxTokens = 4096,
                SystemPrompt = null,
            })
        {
            DefaultContextSize = 131072,
            DefaultDraftEnabled = false,
            MeasuredDefaults = new Measured
            {
                DecodeTps = 53.4,
                PrefillTps = 405,
                PeakVramMb = 7450,
            },
        },
    };

    /// <summary>Resolves a mode by internal id ("smart"), OpenAI model id ("smart-35b"), or profile id.</summary>
    public static ModeDefinition? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var needle = key.Trim();
        return All.FirstOrDefault(d =>
            string.Equals(d.Id, needle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(d.ModelId, needle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(d.ProfileId, needle, StringComparison.OrdinalIgnoreCase));
    }

    public static ModeDefinition? ForProfile(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        return All.FirstOrDefault(d =>
            string.Equals(d.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Best-effort path lookup. Several Turbo variants share one GGUF, so callers that have the
    /// running profile id must prefer <see cref="ForProfile"/> to tell Fast/Balanced/Long/XXL apart.
    /// </summary>
    public static ModeDefinition? ForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return All.FirstOrDefault(d =>
            string.Equals(d.ModelPath, path, StringComparison.OrdinalIgnoreCase));
    }

    public static ModeGenerationSettings GenerationDefaults(string modeId) =>
        Find(modeId)?.Generation ?? new ModeGenerationSettings();

    /// <summary>Clamps a generation settings object and substitutes mode defaults for invalid values.</summary>
    public static ModeGenerationSettings NormalizeGeneration(string modeId, ModeGenerationSettings? value)
    {
        var defaults = GenerationDefaults(modeId);
        var source = value ?? new ModeGenerationSettings();
        var result = new ModeGenerationSettings
        {
            Temperature = ClampFinite(source.Temperature, 0, 2, defaults.Temperature),
            TopP = ClampFinite(source.TopP, 0, 1, defaults.TopP),
            MaxTokens = Math.Clamp(source.MaxTokens <= 0 ? defaults.MaxTokens : source.MaxTokens, 1, 1_048_576),
            SystemPrompt = string.IsNullOrWhiteSpace(source.SystemPrompt)
                ? null
                : source.SystemPrompt.Trim(),
        };

        if (result.SystemPrompt is { Length: > 32_768 })
            result.SystemPrompt = result.SystemPrompt[..32_768];

        return result;
    }

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        Math.Clamp(double.IsFinite(value) ? value : fallback, min, max);
}

