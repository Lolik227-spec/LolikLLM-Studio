using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Storage;
using LolikBackend.Supervisor;

namespace LolikBackend.AutoTune;

public sealed class TrialOptions
{
    public int MaxTokens { get; set; } = 96;
    public double TimeoutSec { get; set; } = 180;
    public string Prompt { get; set; } = TrialHarness.DefaultPrompt;
}

public sealed class TrialMeasurement
{
    public bool Success { get; set; }
    public bool StartupFailed { get; set; }
    public string? Stage { get; set; }
    public double? DecodeTps { get; set; }
    public double? PrefillTps { get; set; }
    public double? TtftMs { get; set; }
    public double? AcceptRate { get; set; }
    public long? PeakVramMb { get; set; }
    public long? PredictedTokens { get; set; }
    public double DurationMs { get; set; }
    public string? Error { get; set; }
}

public sealed class TrialOutcome
{
    public bool Success => Measurement.Success;
    public TrialMeasurement Measurement { get; set; } = new();
    public string LogTail { get; set; } = "";
}

/// <summary>
/// Shared trial harness used by AutoTune and Benchmarks: start one configuration,
/// send a deterministic short generation, read real timings, then unload.
/// </summary>
public sealed class TrialHarness : IDisposable
{
    public const string DefaultPrompt =
        "Explain in one dense paragraph why memory bandwidth, not FLOPs, limits token decoding for a quantized mixture-of-experts model running on a single consumer GPU.";

    private readonly LlamaSupervisor _supervisor;
    private readonly MetricsCollector _metrics;
    private readonly GpuSampler _gpu;
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly HttpClient _http;

    public TrialHarness(
        LlamaSupervisor supervisor,
        MetricsCollector metrics,
        GpuSampler gpu,
        SettingsStore settings,
        LogHub log)
    {
        _supervisor = supervisor;
        _metrics = metrics;
        _gpu = gpu;
        _settings = settings;
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<TrialOutcome> RunTrialAsync(
        string modelId,
        string modelPath,
        ProfileArgs args,
        TrialOptions options,
        CancellationToken ct)
    {
        var measurement = new TrialMeasurement { Stage = "start" };
        var sw = Stopwatch.StartNew();
        _metrics.ResetPeakVram();
        var startupFailed = false;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSec, 10, 900)));

            try
            {
                await _supervisor.StartAsync(modelPath, args, modelId, null, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                startupFailed = true;
                throw new TimeoutException($"Trial start timed out after {options.TimeoutSec:0}s.");
            }
            catch
            {
                startupFailed = true;
                throw;
            }

            measurement.Stage = "generate";
            var generated = await GenerateAsync(options, timeout.Token).ConfigureAwait(false);
            measurement.DecodeTps = generated.DecodeTps;
            measurement.PrefillTps = generated.PrefillTps;
            measurement.TtftMs = generated.TtftMs;
            measurement.AcceptRate = generated.AcceptRate;
            measurement.PredictedTokens = generated.PredictedTokens;
            measurement.Success = generated.DecodeTps is > 0;

            if (!measurement.Success)
                measurement.Error = generated.Error ?? "Generation produced no decode throughput; trial rejected.";

            var overflow = await IsVramOverflowAsync(ct).ConfigureAwait(false);
            if (overflow)
            {
                measurement.Success = false;
                measurement.Error = "VRAM overflow: nvidia-smi reports >95% of total dedicated memory used.";
            }
        }
        catch (Exception ex)
        {
            measurement.Success = false;
            measurement.StartupFailed = startupFailed;
            measurement.Error = ex.Message;
        }
        finally
        {
            measurement.PeakVramMb = _metrics.ResetPeakVram();
            measurement.DurationMs = sw.Elapsed.TotalMilliseconds;
            try { await _supervisor.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }

        var tail = _supervisor.LogTail(30);
        if (LooksLikeOom(tail) && measurement.Success)
        {
            measurement.Success = false;
            measurement.Error = "OOM signature found in llama-server log.";
        }

        if (!measurement.Success) measurement.Stage ??= "generate";
        return new TrialOutcome { Measurement = measurement, LogTail = tail };
    }

    public async Task<TrialMeasurement> GenerateAsync(TrialOptions options, CancellationToken ct)
    {
        var measurement = new TrialMeasurement { Stage = "generate" };
        var sw = Stopwatch.StartNew();
        try
        {
            var before = await ReadCountersAsync(ct).ConfigureAwait(false);
            var payload = new
            {
                model = "local",
                messages = new[] { new { role = "user", content = options.Prompt } },
                max_tokens = options.MaxTokens,
                temperature = 0,
                top_p = 1,
                seed = 42,
                stream = false,
                timings = true,
                cache_prompt = false,
            };
            var json = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{_supervisor.BaseUrl}/v1/chat/completions")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                measurement.Error = $"HTTP {(int)response.StatusCode}: {Truncate(body, 500)}";
                return measurement;
            }

            measurement.DurationMs = sw.Elapsed.TotalMilliseconds;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object)
            {
                if (timings.TryGetProperty("predicted_per_second", out var dps) && dps.TryGetDouble(out var decode))
                    measurement.DecodeTps = decode;
                if (timings.TryGetProperty("prompt_per_second", out var pps) && pps.TryGetDouble(out var prefill))
                    measurement.PrefillTps = prefill;
                if (timings.TryGetProperty("prompt_ms", out var pms) && pms.TryGetDouble(out var ttft))
                    measurement.TtftMs = ttft;
                if (timings.TryGetProperty("predicted_n", out var pn) && pn.TryGetInt64(out var predicted))
                    measurement.PredictedTokens = predicted;
                if (timings.TryGetProperty("draft_n", out var dn) && dn.TryGetDouble(out var draftN) && draftN > 0 &&
                    timings.TryGetProperty("draft_n_accepted", out var da) && da.TryGetDouble(out var accepted))
                    measurement.AcceptRate = Math.Clamp(accepted / draftN, 0, 1);
            }

            if (measurement.DecodeTps is null)
            {
                var after = await ReadCountersAsync(ct).ConfigureAwait(false);
                if (before is { } b && after is { } a)
                {
                    var dTokens = a.PredictedTokens - b.PredictedTokens;
                    var dSeconds = a.PredictedSeconds - b.PredictedSeconds;
                    var wall = Math.Max(0.001, (a.At - b.At).TotalSeconds);
                    if (dTokens > 0 && (dSeconds > 0.0001 || wall > 0))
                        measurement.DecodeTps = dSeconds > 0.0001 ? dTokens / dSeconds : dTokens / wall;

                    var dPrompt = a.PromptTokens - b.PromptTokens;
                    var dPromptSeconds = a.PromptSeconds - b.PromptSeconds;
                    if (measurement.PrefillTps is null && dPrompt > 0 && dPromptSeconds > 0.0001)
                        measurement.PrefillTps = dPrompt / dPromptSeconds;
                }
            }

            if (measurement.PredictedTokens is null &&
                root.TryGetProperty("usage", out var usage) &&
                usage.TryGetProperty("completion_tokens", out var ctok) &&
                ctok.TryGetInt64(out var completionTokens))
                measurement.PredictedTokens = completionTokens;

            measurement.Success = measurement.DecodeTps is > 0;
            if (!measurement.Success) measurement.Error = "No decode timing in response or /metrics.";
        }
        catch (Exception ex)
        {
            measurement.Success = false;
            measurement.Error = ex.Message;
        }
        return measurement;
    }

    public async Task<bool> IsVramOverflowAsync(CancellationToken ct)
    {
        var gpu = await _gpu.QueryAsync(ct).ConfigureAwait(false);
        if (gpu.VramTotalMb is not > 0 || gpu.VramUsedMb is not { } used) return false;
        var peak = _metrics.PeakVramMb;
        var busiest = Math.Max(used, peak);
        return busiest > gpu.VramTotalMb.Value * 0.95;
    }

    public static bool LooksLikeOom(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lower = text.ToLowerInvariant();
        return lower.Contains("out of memory") ||
               lower.Contains("failed to allocate") ||
               lower.Contains("cuda error") ||
               lower.Contains("cuda out of memory") ||
               lower.Contains("ggml_backend_cuda_buffer_type_alloc_buffer") ||
               lower.Contains("oom");
    }

    private async Task<Counters?> ReadCountersAsync(CancellationToken ct)
    {
        try
        {
            var text = await _http.GetStringAsync($"{_supervisor.BaseUrl}/metrics", ct).ConfigureAwait(false);
            var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var space = line.LastIndexOf(' ');
                if (space <= 0) continue;
                var name = line[..space];
                var brace = name.IndexOf('{');
                if (brace >= 0) name = name[..brace];
                if (double.TryParse(line[(space + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    values[name] = values.TryGetValue(name, out var existing) ? existing + value : value;
            }

            return new Counters
            {
                PredictedTokens = Find(values, "tokens_predicted_total", "predicted_tokens_total") ?? 0,
                PredictedSeconds = Find(values, "predicted_seconds_total", "tokens_predicted_seconds_total") ?? 0,
                PromptTokens = Find(values, "prompt_tokens_total") ?? 0,
                PromptSeconds = Find(values, "prompt_seconds_total") ?? 0,
                At = DateTime.UtcNow,
            };
        }
        catch
        {
            return null;
        }
    }

    private static double? Find(Dictionary<string, double> values, params string[] suffixes)
    {
        foreach (var suffix in suffixes)
            foreach (var kv in values)
                if (kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private sealed class Counters
    {
        public double PredictedTokens { get; set; }
        public double PredictedSeconds { get; set; }
        public double PromptTokens { get; set; }
        public double PromptSeconds { get; set; }
        public DateTime At { get; set; }
    }

    public void Dispose() => _http.Dispose();
}
