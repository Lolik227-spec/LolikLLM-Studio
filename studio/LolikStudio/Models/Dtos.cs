using System.Text.Json;
using System.Text.Json.Serialization;

namespace LolikStudio.Models;

// ---------------- Health / status ----------------

public sealed class HealthResponse
{
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("uptimeSec")] public double? UptimeSec { get; set; }
    [JsonPropertyName("llama")] public LlamaStatus? Llama { get; set; }
    [JsonPropertyName("queue")] public QueueStatus? Queue { get; set; }
    [JsonPropertyName("publicApi")] public PublicApiStatus? PublicApi { get; set; }
}

public sealed class LlamaStatus
{
    [JsonPropertyName("running")] public bool Running { get; set; }
    [JsonPropertyName("pid")] public int? Pid { get; set; }
    [JsonPropertyName("port")] public int? Port { get; set; }
    [JsonPropertyName("modelPath")] public string? ModelPath { get; set; }
    [JsonPropertyName("contextSize")] public int? ContextSize { get; set; }
    [JsonPropertyName("loadedAt")] public DateTime? LoadedAt { get; set; }
}

public sealed class QueueStatus
{
    [JsonPropertyName("active")] public int Active { get; set; }
    [JsonPropertyName("waiting")] public int Waiting { get; set; }
    [JsonPropertyName("limit")] public int Limit { get; set; }
}

public sealed class PublicApiStatus
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("lan")] public bool Lan { get; set; }
    [JsonPropertyName("authRequired")] public bool AuthRequired { get; set; }
}

public sealed class ServerStatusResponse
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("lan")] public bool Lan { get; set; }
    [JsonPropertyName("authRequired")] public bool AuthRequired { get; set; }
}

public sealed class ApiKeyResponse
{
    [JsonPropertyName("apiKey")] public string? ApiKey { get; set; }
    [JsonPropertyName("masked")] public string? Masked { get; set; }
}

// ---------------- System ----------------

public sealed class SystemResponse
{
    [JsonPropertyName("cpu")] public CpuInfo? Cpu { get; set; }
    [JsonPropertyName("ram")] public RamInfo? Ram { get; set; }
    [JsonPropertyName("gpu")] public GpuInfo? Gpu { get; set; }
    [JsonPropertyName("disks")] public List<DiskInfo>? Disks { get; set; }
    [JsonPropertyName("available")] public AvailableInfo? Available { get; set; }
}

public sealed class CpuInfo
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("cores")] public int? Cores { get; set; }
    [JsonPropertyName("threads")] public int? Threads { get; set; }
    [JsonPropertyName("l3Mb")] public int? L3Mb { get; set; }
}

public sealed class RamInfo
{
    [JsonPropertyName("totalMb")] public double? TotalMb { get; set; }
    [JsonPropertyName("freeMb")] public double? FreeMb { get; set; }
}

public sealed class GpuInfo
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("vramTotalMb")] public double? VramTotalMb { get; set; }
    [JsonPropertyName("vramUsedMb")] public double? VramUsedMb { get; set; }
    [JsonPropertyName("vramSharedMb")] public double? VramSharedMb { get; set; }
    [JsonPropertyName("tempC")] public double? TempC { get; set; }
    [JsonPropertyName("utilPct")] public double? UtilPct { get; set; }
    [JsonPropertyName("driver")] public string? Driver { get; set; }
}

public sealed class DiskInfo
{
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("freeGb")] public double? FreeGb { get; set; }
}

public sealed class AvailableInfo
{
    [JsonPropertyName("avx2")] public bool? Avx2 { get; set; }
    [JsonPropertyName("cuda")] public bool? Cuda { get; set; }
    [JsonPropertyName("cudaVersion")] public string? CudaVersion { get; set; }
}

// ---------------- Models ----------------

public sealed class ModelsResponse
{
    [JsonPropertyName("models")] public List<ModelDto>? Models { get; set; }
}

public sealed class ModelDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("sizeBytes")] public long? SizeBytes { get; set; }
    [JsonPropertyName("quant")] public string? Quant { get; set; }
    [JsonPropertyName("arch")] public string? Arch { get; set; }
    [JsonPropertyName("contextLength")] public int? ContextLength { get; set; }
    [JsonPropertyName("multimodal")] public bool Multimodal { get; set; }
    [JsonPropertyName("downloaded")] public bool Downloaded { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("license")] public string? License { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
}

public sealed class LoadModelRequest
{
    [JsonPropertyName("modelId")] public string ModelId { get; set; } = "";
    [JsonPropertyName("profileId")] public string? ProfileId { get; set; }
}

public sealed class ImportModelRequest
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
}

// ---------------- Profiles ----------------

public sealed class ProfileDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("modelId")] public string? ModelId { get; set; }
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("args")] public ProfileArgs? Args { get; set; }
    [JsonPropertyName("measured")] public MeasuredDto? Measured { get; set; }
    [JsonPropertyName("createdAt")] public DateTime? CreatedAt { get; set; }
}

public sealed class ProfileArgs
{
    [JsonPropertyName("nGpuLayers")] public int? NGpuLayers { get; set; }
    [JsonPropertyName("nCpuMoe")] public int? NCpuMoe { get; set; }
    [JsonPropertyName("threads")] public int? Threads { get; set; }
    [JsonPropertyName("batch")] public int? Batch { get; set; }
    [JsonPropertyName("ubatch")] public int? Ubatch { get; set; }
    [JsonPropertyName("contextSize")] public int? ContextSize { get; set; }
    [JsonPropertyName("cacheTypeK")] public string? CacheTypeK { get; set; }
    [JsonPropertyName("cacheTypeV")] public string? CacheTypeV { get; set; }
    [JsonPropertyName("flashAttn")] public string? FlashAttn { get; set; }
    [JsonPropertyName("mmap")] public bool? Mmap { get; set; }
    [JsonPropertyName("specType")] public string? SpecType { get; set; }
    [JsonPropertyName("specNMax")] public int? SpecNMax { get; set; }
    [JsonPropertyName("specDraftModelPath")] public string? SpecDraftModelPath { get; set; }
    [JsonPropertyName("expertCacheMb")] public int? ExpertCacheMb { get; set; }
}

public sealed class MeasuredDto
{
    [JsonPropertyName("decodeTps")] public double? DecodeTps { get; set; }
    [JsonPropertyName("prefillTps")] public double? PrefillTps { get; set; }
    [JsonPropertyName("ttftMs")] public double? TtftMs { get; set; }
    [JsonPropertyName("acceptRate")] public double? AcceptRate { get; set; }
    [JsonPropertyName("peakVramMb")] public double? PeakVramMb { get; set; }
}

public sealed class ProfilesResponse
{
    [JsonPropertyName("profiles")] public List<ProfileDto>? Profiles { get; set; }
}

public sealed class AutoTuneStartRequest
{
    [JsonPropertyName("modelId")] public string ModelId { get; set; } = "";
    [JsonPropertyName("modes")] public List<string> Modes { get; set; } = new();
    [JsonPropertyName("budgetShortSec")] public int BudgetShortSec { get; set; } = 90;
}

public sealed class AutoTuneStatus
{
    [JsonPropertyName("running")] public bool Running { get; set; }
    [JsonPropertyName("phase")] public string? Phase { get; set; }
    [JsonPropertyName("trialIndex")] public int? TrialIndex { get; set; }
    [JsonPropertyName("trialTotal")] public int? TrialTotal { get; set; }
    [JsonPropertyName("current")] public AutoTuneCandidate? Current { get; set; }
    [JsonPropertyName("bestSoFar")] public AutoTuneCandidate? BestSoFar { get; set; }
    [JsonPropertyName("log")] public List<string>? Log { get; set; }
}

public sealed class AutoTuneCandidate
{
    [JsonPropertyName("profileId")] public string? ProfileId { get; set; }
    [JsonPropertyName("decodeTps")] public double? DecodeTps { get; set; }
}

// ---------------- Metrics ----------------

public sealed class MetricPoint
{
    [JsonPropertyName("ts")] public DateTime? Ts { get; set; }
    [JsonPropertyName("decodeTps")] public double? DecodeTps { get; set; }
    [JsonPropertyName("prefillTps")] public double? PrefillTps { get; set; }
    [JsonPropertyName("ttftMs")] public double? TtftMs { get; set; }
    [JsonPropertyName("vramDedicatedMb")] public double? VramDedicatedMb { get; set; }
    [JsonPropertyName("vramSharedMb")] public double? VramSharedMb { get; set; }
    [JsonPropertyName("ramWorkingSetMb")] public double? RamWorkingSetMb { get; set; }
    [JsonPropertyName("commitMb")] public double? CommitMb { get; set; }
    [JsonPropertyName("cpuPct")] public double? CpuPct { get; set; }
    [JsonPropertyName("gpuPct")] public double? GpuPct { get; set; }
    [JsonPropertyName("gpuTempC")] public double? GpuTempC { get; set; }
    [JsonPropertyName("ctxTokens")] public int? CtxTokens { get; set; }
    [JsonPropertyName("ctxSize")] public int? CtxSize { get; set; }
    [JsonPropertyName("genTokens")] public int? GenTokens { get; set; }
    [JsonPropertyName("acceptRate")] public double? AcceptRate { get; set; }
    [JsonPropertyName("expertHitRate")] public double? ExpertHitRate { get; set; }
    [JsonPropertyName("serverStatus")] public string? ServerStatus { get; set; }
}

// ---------------- Downloads ----------------

public sealed class DownloadStartRequest
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("dest")] public string Dest { get; set; } = "";
    [JsonPropertyName("expectedBytes")] public long? ExpectedBytes { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
}

public sealed class DownloadStartResponse
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
}

public sealed class DownloadsResponse
{
    [JsonPropertyName("items")] public List<DownloadItem>? Items { get; set; }
}

public sealed class DownloadItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("file")] public string? File { get; set; }
    [JsonPropertyName("bytes")] public long? Bytes { get; set; }
    [JsonPropertyName("totalBytes")] public long? TotalBytes { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("mbps")] public double? Mbps { get; set; }
}

// ---------------- Server / keys ----------------

public sealed class ServerStartRequest
{
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("lan")] public bool Lan { get; set; }
    [JsonPropertyName("apiKey")] public string ApiKey { get; set; } = "";
}

// ---------------- Benchmarks ----------------

public sealed class BenchRunRequest
{
    [JsonPropertyName("modelId")] public string ModelId { get; set; } = "";
    [JsonPropertyName("profiles")] public List<string> Profiles { get; set; } = new();
    [JsonPropertyName("promptSet")] public string PromptSet { get; set; } = "code";
    [JsonPropertyName("maxTokens")] public int MaxTokens { get; set; } = 128;
    [JsonPropertyName("contextTargets")] public List<int> ContextTargets { get; set; } = new();
}

public sealed class BenchRunResponse
{
    [JsonPropertyName("runId")] public string RunId { get; set; } = "";
}

public sealed class BenchRunsResponse
{
    [JsonPropertyName("runs")] public List<JsonElement>? Runs { get; set; }
}

public sealed class BenchRunDetail
{
    [JsonPropertyName("results")] public List<JsonElement>? Results { get; set; }
    [JsonPropertyName("csv")] public string? Csv { get; set; }
}

public sealed class BenchExportRequest
{
    [JsonPropertyName("runId")] public string RunId { get; set; } = "";
    [JsonPropertyName("format")] public string Format { get; set; } = "json";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
}

// ---------------- Main modes (Turbo / Smart) ----------------

public sealed class ModesResponse
{
    [JsonPropertyName("activeMode")] public string? ActiveMode { get; set; }
    [JsonPropertyName("activeFamily")] public string? ActiveFamily { get; set; }
    [JsonPropertyName("modes")] public List<ModeDto>? Modes { get; set; }
    [JsonPropertyName("job")] public ModeJobDto? Job { get; set; }
    [JsonPropertyName("vram")] public VramSnapshotDto? Vram { get; set; }
    [JsonPropertyName("lastFit")] public LastFitDto? LastFit { get; set; }
    [JsonPropertyName("defaultMode")] public string? DefaultMode { get; set; }
    [JsonPropertyName("autoAdapt")] public bool? AutoAdapt { get; set; }
    [JsonPropertyName("vramPressure")] public bool? VramPressure { get; set; }
    [JsonPropertyName("vramWarning")] public string? VramWarning { get; set; }
    /// <summary>Supervisor-verified: speculation actually initialized in the running engine.</summary>
    [JsonPropertyName("draftActive")] public bool? DraftActive { get; set; }
}

public sealed class ModeDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("family")] public string? Family { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("modelId")] public string? ModelId { get; set; }
    [JsonPropertyName("apiModelId")] public string? ApiModelId { get; set; }
    [JsonPropertyName("profileId")] public string? ProfileId { get; set; }
    [JsonPropertyName("loaded")] public bool Loaded { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("experimental")] public bool Experimental { get; set; }
    [JsonPropertyName("modelExists")] public bool ModelExists { get; set; }
    [JsonPropertyName("contextSize")] public int? ContextSize { get; set; }
    [JsonPropertyName("maxContextSize")] public int? MaxContextSize { get; set; }
    [JsonPropertyName("suggestedContext")] public int? SuggestedContext { get; set; }
    [JsonPropertyName("kvCacheType")] public string? KvCacheType { get; set; }
    [JsonPropertyName("draftEnabled")] public bool DraftEnabled { get; set; }
    [JsonPropertyName("draftRequested")] public bool DraftRequested { get; set; }
    [JsonPropertyName("draftActive")] public bool? DraftActive { get; set; }
    [JsonPropertyName("draftReason")] public string? DraftReason { get; set; }
    [JsonPropertyName("draftFallback")] public bool DraftFallback { get; set; }
    [JsonPropertyName("isDefault")] public bool IsDefault { get; set; }
    [JsonPropertyName("measured")] public MeasuredDto? Measured { get; set; }
    [JsonPropertyName("fit")] public ModeFitDto? Fit { get; set; }
    [JsonPropertyName("launchFit")] public ModeFitDto? LaunchFit { get; set; }
    [JsonPropertyName("warning")] public string? Warning { get; set; }
}

public sealed class ModeFitDto
{
    [JsonPropertyName("fits")] public bool? Fits { get; set; }
    [JsonPropertyName("freeMb")] public long? FreeMb { get; set; }
    [JsonPropertyName("requiredMb")] public double? RequiredMb { get; set; }
    [JsonPropertyName("draftEnabled")] public bool DraftEnabled { get; set; }
    [JsonPropertyName("effectiveContext")] public int? EffectiveContext { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("suggestedContext")] public int? SuggestedContext { get; set; }
    [JsonPropertyName("contextReduced")] public bool ContextReduced { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("freeAfterMb")] public long? FreeAfterMb { get; set; }
    [JsonPropertyName("tight")] public bool Tight { get; set; }
}

public sealed class ModeJobDto
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("modeId")] public string? ModeId { get; set; }
    [JsonPropertyName("phase")] public string? Phase { get; set; }
    [JsonPropertyName("percent")] public int? Percent { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("success")] public bool? Success { get; set; }
    [JsonPropertyName("running")] public bool Running { get; set; }
    [JsonPropertyName("previousModeId")] public string? PreviousModeId { get; set; }
    [JsonPropertyName("restoredPrevious")] public bool RestoredPrevious { get; set; }
    [JsonPropertyName("startedAt")] public DateTime? StartedAt { get; set; }
    [JsonPropertyName("finishedAt")] public DateTime? FinishedAt { get; set; }
    [JsonPropertyName("warning")] public string? Warning { get; set; }
}

public sealed class ModeActivationStartDto
{
    [JsonPropertyName("jobId")] public string? JobId { get; set; }
    [JsonPropertyName("modeId")] public string? ModeId { get; set; }
    [JsonPropertyName("phase")] public string? Phase { get; set; }
    [JsonPropertyName("statusUrl")] public string? StatusUrl { get; set; }
    [JsonPropertyName("fit")] public ModeFitDto? Fit { get; set; }
}

public sealed class VramSnapshotDto
{
    [JsonPropertyName("available")] public bool? Available { get; set; }
    [JsonPropertyName("totalMb")] public long? TotalMb { get; set; }
    [JsonPropertyName("usedMb")] public long? UsedMb { get; set; }
    [JsonPropertyName("freeMb")] public long? FreeMb { get; set; }
}

public sealed class LastFitDto
{
    [JsonPropertyName("modeId")] public string? ModeId { get; set; }
    [JsonPropertyName("fit")] public ModeFitDto? Fit { get; set; }
    [JsonPropertyName("at")] public DateTime? At { get; set; }
}

// ---------------- Runtime strip ----------------

/// <summary>
/// Live counters for the chat performance strip. The server contract is
/// <c>GET /api/runtime</c> (top-level mode/VRAM state plus the last <c>last</c> sample); the
/// legacy/alias members keep older builds and <c>/api/metrics</c> working.
/// </summary>
public sealed class RuntimeStatsDto
{
    // Current /api/runtime contract.
    [JsonPropertyName("activeMode")] public string? ActiveMode { get; set; }
    [JsonPropertyName("pipeline")] public string? Pipeline { get; set; }
    [JsonPropertyName("last")] public RuntimeSampleDto? Last { get; set; }
    [JsonPropertyName("history")] public List<RuntimeSampleDto>? History { get; set; }
    [JsonPropertyName("stale")] public bool? Stale { get; set; }
    [JsonPropertyName("promptPerSecond")] public double? PromptPerSecond { get; set; }
    [JsonPropertyName("predictedPerSecond")] public double? PredictedPerSecond { get; set; }
    [JsonPropertyName("cacheN")] public long? CacheN { get; set; }
    [JsonPropertyName("promptN")] public long? PromptN { get; set; }
    [JsonPropertyName("reusedTokens")] public long? ReusedTokens { get; set; }
    [JsonPropertyName("contextTokens")] public long? ContextTokens { get; set; }
    [JsonPropertyName("contextSize")] public long? ContextSize { get; set; }
    [JsonPropertyName("freeVramMb")] public long? FreeVramMb { get; set; }
    [JsonPropertyName("vramPressure")] public bool? VramPressure { get; set; }
    [JsonPropertyName("vramWarning")] public string? VramWarning { get; set; }
    [JsonPropertyName("autoAdapt")] public bool? AutoAdapt { get; set; }

    /// <summary>Verified by the backend supervisor, not inferred from the requested mode.</summary>
    [JsonPropertyName("draftActive")] public bool? DraftActive { get; set; }
    [JsonPropertyName("draftReason")] public string? DraftReason { get; set; }
    [JsonPropertyName("draftWarning")] public string? DraftWarning { get; set; }
    [JsonPropertyName("updatedAt")] public DateTime? UpdatedAt { get; set; }

    // Aliases from /api/metrics and earlier drafts of the runtime endpoint.
    [JsonPropertyName("live")] public bool? Live { get; set; }
    [JsonPropertyName("decodeTps")] public double? DecodeTps { get; set; }
    [JsonPropertyName("prefillTps")] public double? PrefillTps { get; set; }
    [JsonPropertyName("ttftMs")] public double? TtftMs { get; set; }
    [JsonPropertyName("vramUsedMb")] public double? VramUsedMb { get; set; }
    [JsonPropertyName("vramTotalMb")] public double? VramTotalMb { get; set; }
    [JsonPropertyName("vramFreeMb")] public double? VramFreeMb { get; set; }
    [JsonPropertyName("contextUsed")] public int? ContextUsed { get; set; }
    [JsonPropertyName("cachedTokens")] public int? CachedTokens { get; set; }
    [JsonPropertyName("promptTokens")] public int? PromptTokens { get; set; }
    [JsonPropertyName("generatedTokens")] public int? GeneratedTokens { get; set; }
    [JsonPropertyName("modelId")] public string? ModelId { get; set; }
    [JsonPropertyName("running")] public bool? Running { get; set; }
    [JsonPropertyName("ts")] public DateTime? Ts { get; set; }
}

public sealed class RuntimeSampleDto
{
    [JsonPropertyName("promptPerSecond")] public double? PromptPerSecond { get; set; }
    [JsonPropertyName("predictedPerSecond")] public double? PredictedPerSecond { get; set; }
    [JsonPropertyName("cacheN")] public long? CacheN { get; set; }
    [JsonPropertyName("promptN")] public long? PromptN { get; set; }
    [JsonPropertyName("predictedN")] public long? PredictedN { get; set; }
    [JsonPropertyName("usagePromptTokens")] public long? UsagePromptTokens { get; set; }
    [JsonPropertyName("completionTokens")] public long? CompletionTokens { get; set; }
    [JsonPropertyName("cachedTokens")] public long? CachedTokens { get; set; }
    [JsonPropertyName("reusedTokens")] public long? ReusedTokens { get; set; }
    [JsonPropertyName("contextTokens")] public long? ContextTokens { get; set; }
    [JsonPropertyName("ttftMs")] public double? TtftMs { get; set; }
    [JsonPropertyName("pipeline")] public string? Pipeline { get; set; }
    [JsonPropertyName("at")] public DateTime? At { get; set; }
    [JsonPropertyName("stale")] public bool? Stale { get; set; }
}

// ---------------- SSE chat ----------------

public sealed class ChatStreamChunk
{
    public string? Content { get; set; }
    public string? Reasoning { get; set; }
    public string? FinishReason { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? TotalTokens { get; set; }
    public double? PredictedPerSecond { get; set; }
    public double? PromptPerSecond { get; set; }
    public double? PredictedMs { get; set; }
    public double? PromptMs { get; set; }
    public double? DraftN { get; set; }
    public double? DraftNAccepted { get; set; }
}
