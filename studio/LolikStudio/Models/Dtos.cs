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
}
