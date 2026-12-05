namespace LolikBackend.Contracts;

public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "dark";
    public string ModelDir { get; set; } = Storage.AppPaths.DefaultModelDir;
    public string LlamaPath { get; set; } = Storage.AppPaths.DefaultLlamaPath;
    public int ControlPort { get; set; } = 8090;
    public int PublicApiPort { get; set; } = 8080;
    public int LlamaPort { get; set; } = 8081;
    public bool LanExposure { get; set; }
    public bool AuthRequired { get; set; } = true;
    public bool AutoGenerateApiKey { get; set; } = true;
    public int IdleUnloadMinutes { get; set; }
    public PrivacySettings Privacy { get; set; } = new();
    public DefaultPorts DefaultPorts { get; set; } = new();
    public string? ActiveProfileId { get; set; }
    public string? ActiveModelId { get; set; }
    public double HealthTimeoutSec { get; set; } = 180;
    public double TrialRequestTimeoutSec { get; set; } = 180;
}

public sealed class PrivacySettings
{
    public bool Telemetry { get; set; }
    public bool StorePrompts { get; set; } = true;
    public bool RedactLogs { get; set; } = true;
}

public sealed class DefaultPorts
{
    public int Control { get; set; } = 8090;
    public int Public { get; set; } = 8080;
    public int Llama { get; set; } = 8081;
}

public sealed class ProfileArgs
{
    public int? NGpuLayers { get; set; }
    public int? NCpuMoe { get; set; }
    public int? Threads { get; set; }
    public int? Batch { get; set; }
    public int? Ubatch { get; set; }
    public int? ContextSize { get; set; }
    public string? CacheTypeK { get; set; }
    public string? CacheTypeV { get; set; }
    public string? FlashAttn { get; set; }
    public bool? Mmap { get; set; }
    public string? SpecType { get; set; }
    public int? SpecNMax { get; set; }
    public string? SpecDraftModelPath { get; set; }
    public int? ExpertCacheMb { get; set; }
    public double? ExpertCacheCpuShare { get; set; }
}

public sealed class Measured
{
    public double? DecodeTps { get; set; }
    public double? PrefillTps { get; set; }
    public double? TtftMs { get; set; }
    public double? AcceptRate { get; set; }
    public double? PeakVramMb { get; set; }
}

public sealed class Profile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string Mode { get; set; } = "balanced";
    public ProfileArgs Args { get; set; } = new();
    public Measured Measured { get; set; } = new();
    public string CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string? UpdatedAt { get; set; }
    public bool AutoTuned { get; set; }
}

public sealed class ModelInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? Quant { get; set; }
    public string? Arch { get; set; }
    public int? ContextLength { get; set; }
    public bool Multimodal { get; set; }
    public bool Downloaded { get; set; } = true;
    public string? Sha256 { get; set; }
    public string? License { get; set; }
    public string? Source { get; set; }
    public string? BlockCount { get; set; }
    public string? ExpertCount { get; set; }
    public string? EmbeddingLength { get; set; }
    public string? GeneralName { get; set; }
    public string? ScannedAt { get; set; }
}

public sealed class MetricSample
{
    public string Ts { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public double? DecodeTps { get; set; }
    public double? PrefillTps { get; set; }
    public double? TtftMs { get; set; }
    public long? VramDedicatedMb { get; set; }
    public long? VramSharedMb { get; set; }
    public long? RamWorkingSetMb { get; set; }
    public long? CommitMb { get; set; }
    public double? CpuPct { get; set; }
    public double? GpuPct { get; set; }
    public double? GpuTempC { get; set; }
    public int? CtxTokens { get; set; }
    public int? CtxSize { get; set; }
    public long? GenTokens { get; set; }
    public double? AcceptRate { get; set; }
    public double? ExpertHitRate { get; set; }
    public string ServerStatus { get; set; } = "stopped";
    public long? VramTotalMb { get; set; }
    public double? RequestsProcessing { get; set; }
}

public sealed class DownloadItem
{
    public string Id { get; set; } = "";
    public string File { get; set; } = "";
    public long Bytes { get; set; }
    public long TotalBytes { get; set; }
    public string State { get; set; } = "running";
    public double Mbps { get; set; }
    public string? Url { get; set; }
    public string? Sha256 { get; set; }
    public string? Error { get; set; }
    public string CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

public sealed class DownloadRequest
{
    public string Url { get; set; } = "";
    public string Dest { get; set; } = "";
    public long? ExpectedBytes { get; set; }
    public string? Sha256 { get; set; }
}

public sealed class LoadModelRequest
{
    public string? ModelId { get; set; }
    public string? ProfileId { get; set; }
}

public sealed class StartServerRequest
{
    public int? Port { get; set; }
    public bool? Lan { get; set; }
    public string? ApiKey { get; set; }
}

public sealed class AutoTuneStartRequest
{
    public string? ModelId { get; set; }
    public List<string>? Modes { get; set; }
    public int? BudgetShortSec { get; set; }
    public int? MaxTrials { get; set; }
}

public sealed class BenchRunRequest
{
    public string? ModelId { get; set; }
    public List<string>? Profiles { get; set; }
    public string? PromptSet { get; set; } = "code";
    public int? MaxTokens { get; set; } = 128;
    public List<int>? ContextTargets { get; set; }
}

public sealed class BenchExportRequest
{
    public string RunId { get; set; } = "";
    public string Format { get; set; } = "json";
    public string Path { get; set; } = "";
}
