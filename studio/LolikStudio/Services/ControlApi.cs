using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LolikStudio.Infrastructure;
using LolikStudio.Models;

namespace LolikStudio.Services;

public sealed class ControlApiException : Exception
{
    public HttpStatusCode? Status { get; }
    public string? Body { get; }
    public ControlApiException(string message, HttpStatusCode? status = null, string? body = null) : base(message)
    {
        Status = status;
        Body = body;
    }
}

/// <summary>HTTP client for the LolikBackend control API and the proxied OpenAI endpoint.</summary>
public sealed class ControlApi
{
    public static ControlApi Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions RequestOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly HttpClient _streamHttp;

    public event EventHandler<bool>? OnlineChanged;

    private bool? _online;

    public bool IsOnline => _online == true;

    public string BaseUrl => (SettingsService.Instance.Current.BackendUrl ?? "http://127.0.0.1:8090").TrimEnd('/');

    private ControlApi()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Add("User-Agent", "LolikStudio/0.1");
        _streamHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _streamHttp.DefaultRequestHeaders.Add("User-Agent", "LolikStudio/0.1");
    }

    private void SetOnline(bool value)
    {
        if (_online == value) return;
        _online = value;
        OnlineChanged?.Invoke(this, value);
    }

    public void NoteOnline() => SetOnline(true);

    // ---------------- Local API key ----------------

    // Resolved key cache (in memory only). Never written to logs or shown in the UI.
    private static string? _apiKey;

    /// <summary>
    /// Stores a freshly rotated key returned by <c>POST /api/apikey/rotate</c> and
    /// persists it so the GUI can keep authenticating after a restart.
    /// </summary>
    public static void SetApiKey(string? key)
    {
        _apiKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        if (_apiKey == null) return;
        if (!string.Equals(SettingsService.Instance.Current.LocalApiKey, _apiKey, StringComparison.Ordinal))
        {
            SettingsService.Instance.Current.LocalApiKey = _apiKey;
            SettingsService.Instance.Save();
        }
    }

    /// <summary>Drops the cached key so the next request re-reads it from disk/settings.</summary>
    public static void InvalidateApiKey() => _apiKey = null;

    /// <summary>
    /// The backend writes the authoritative key to <c>%LOCALAPPDATA%\LolikLLM\apikey.txt</c>
    /// and <c>GET /api/apikey</c> only returns a masked value, so the file (or the key we
    /// persisted after a rotation) is the only usable source.
    /// </summary>
    private static string? ResolveApiKey()
    {
        if (!string.IsNullOrEmpty(_apiKey)) return _apiKey;

        var fromFile = ReadLocalApiKey();
        if (!string.IsNullOrEmpty(fromFile))
        {
            _apiKey = fromFile;
            if (!string.Equals(SettingsService.Instance.Current.LocalApiKey, fromFile, StringComparison.Ordinal))
            {
                SettingsService.Instance.Current.LocalApiKey = fromFile;
                SettingsService.Instance.Save();
            }
            return _apiKey;
        }

        var stored = SettingsService.Instance.Current.LocalApiKey;
        if (!string.IsNullOrWhiteSpace(stored)) _apiKey = stored.Trim();
        return _apiKey;
    }

    private static bool IsProxyPath(string path)
        => path.StartsWith("/v1", StringComparison.OrdinalIgnoreCase);

    private static void ApplyApiKey(HttpRequestMessage req)
    {
        var key = ResolveApiKey();
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, BaseUrl + path);
        try
        {
            if (body != null) req.Content = JsonContent.Create(body, options: RequestOpts);
            if (IsProxyPath(path)) ApplyApiKey(req);
            return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        finally
        {
            req.Dispose();
        }
    }

    // ---------------- Generic JSON ----------------

    public async Task<T?> GetAsync<T>(string path, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Get, path, null, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                InvalidateApiKey();
                Log.Warn($"GET {path} -> 401 (local API key rejected)");
                return default;
            }
            if (!resp.IsSuccessStatusCode) return default;
            SetOnline(true);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            SetOnline(false);
            return default;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            SetOnline(false);
            Log.Warn($"GET {path} failed: {ex.Message}");
            return default;
        }
    }

    public async Task<T?> PostAsync<T>(string path, object? body = null, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Post, path, body, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"POST {path} -> {(int)resp.StatusCode}: {Truncate(text, 400)}");
                throw new ControlApiException($"HTTP {(int)resp.StatusCode}", resp.StatusCode, text);
            }
            SetOnline(true);
            if (string.IsNullOrWhiteSpace(text)) return default;
            return JsonSerializer.Deserialize<T>(text, JsonOpts);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            SetOnline(false);
            throw new ControlApiException(ex.Message, null, null);
        }
    }

    public async Task<bool> PostAsync(string path, object? body = null, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Post, path, body, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                Log.Warn($"POST {path} -> {(int)resp.StatusCode}: {Truncate(text, 400)}");
                return false;
            }
            SetOnline(true);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            SetOnline(false);
            Log.Warn($"POST {path} failed: {ex.Message}");
            return false;
        }
    }

    public async Task<T?> PutAsync<T>(string path, object? body = null, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Put, path, body, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"PUT {path} -> {(int)resp.StatusCode}: {Truncate(text, 400)}");
                return default;
            }
            SetOnline(true);
            if (string.IsNullOrWhiteSpace(text)) return default;
            return JsonSerializer.Deserialize<T>(text, JsonOpts);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            SetOnline(false);
            return default;
        }
    }

    public async Task<bool> PutAsync(string path, object? body = null, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Put, path, body, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            if (!resp.IsSuccessStatusCode) return false;
            SetOnline(true);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            SetOnline(false);
            return false;
        }
    }

    public async Task<bool> DeleteAsync(string path, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Delete, path, null, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            SetOnline(resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            SetOnline(false);
            return false;
        }
    }

    public async Task<HealthResponse?> CheckHealthAsync(CancellationToken ct = default)
    {
        var health = await GetAsync<HealthResponse>("/api/health", ct);
        return health;
    }

    // ---------------- Main modes / runtime ----------------

    public Task<ModesResponse?> GetModesAsync(CancellationToken ct = default)
        => GetAsync<ModesResponse>("/api/modes", ct);

    public Task<ModeActivationStartDto?> ActivateModeAsync(string modeId, CancellationToken ct = default)
    {
        var path = "/api/modes/" + Uri.EscapeDataString(modeId) + "/activate";
        return PostAsync<ModeActivationStartDto>(path, null, ct);
    }

    public Task<ModeJobDto?> GetModeJobAsync(CancellationToken ct = default)
        => GetAsync<ModeJobDto>("/api/modes/job", ct);

    /// <summary>Best-effort cancel; older backends do not expose it, so failure is non-fatal.</summary>
    public Task<bool> CancelModeSwitchAsync(CancellationToken ct = default)
        => PostAsync("/api/modes/cancel", null, ct);

    /// <summary>
    /// Reads the chat performance strip. Prefers <c>GET /api/runtime</c>; when that endpoint is not
    /// available yet it degrades to the existing <c>/api/metrics</c> snapshot and leaves cache
    /// counters empty rather than inventing values.
    /// </summary>
    public async Task<RuntimeStatsDto?> GetRuntimeStatsAsync(CancellationToken ct = default)
    {
        var runtime = await GetAsync<RuntimeStatsDto>("/api/runtime", ct);
        if (runtime != null) return runtime;

        var metrics = await GetAsync<MetricPoint>("/api/metrics", ct);
        if (metrics == null) return null;

        return new RuntimeStatsDto
        {
            Live = metrics.ServerStatus is "running" or "ready",
            DecodeTps = metrics.DecodeTps,
            PrefillTps = metrics.PrefillTps,
            TtftMs = metrics.TtftMs,
            VramUsedMb = metrics.VramDedicatedMb,
            ContextUsed = metrics.CtxTokens,
            ContextSize = metrics.CtxSize,
            GeneratedTokens = metrics.GenTokens,
            Ts = metrics.Ts
        };
    }

    // ---------------- SSE ----------------

    /// <summary>Reads an SSE endpoint, invoking onData for every JSON payload. Reconnects are up to the caller.</summary>
    public async Task StreamSseAsync(string path, Func<JsonElement, Task> onData, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (IsProxyPath(path)) ApplyApiKey(req);
        using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            throw new ControlApiException($"HTTP {(int)resp.StatusCode} on {path}", resp.StatusCode);
        }

        SetOnline(true);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new StringBuilder();
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            if (line.Length == 0)
            {
                if (buffer.Length > 0)
                {
                    await DispatchSseAsync(buffer.ToString(), onData, ct);
                    buffer.Clear();
                }
                continue;
            }
            if (line.StartsWith(':')) continue; // keepalive ping
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = line.Substring(5).TrimStart();
                if (buffer.Length > 0) buffer.Append('\n');
                buffer.Append(payload);
            }
        }
        if (buffer.Length > 0) await DispatchSseAsync(buffer.ToString(), onData, ct);
    }

    private static async Task DispatchSseAsync(string payload, Func<JsonElement, Task> onData, CancellationToken ct)
    {
        if (payload == "[DONE]") return;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            await onData(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            // Ignore malformed keepalive payloads; streaming must survive them.
        }
    }

    // ---------------- Chat streaming ----------------

    private static string? ReadLocalApiKey()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LolikLLM", "apikey.txt");
            if (!File.Exists(path)) return null;
            var key = File.ReadAllText(path).Trim();
            return key.Length == 0 ? null : key;
        }
        catch
        {
            return null;
        }
    }

    public async Task StreamChatAsync(object request, Action<ChatStreamChunk> onChunk, CancellationToken ct)
    {
        // LolikBackend exposes the same OpenAI-compatible proxy on the control host
        // (`/v1`), so chats do not need the separately started public listener.
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v1/chat/completions");
        req.Content = JsonContent.Create(request, options: RequestOpts);
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        ApplyApiKey(req);

        // The proxy opens the SSE stream before generation starts, so headers should arrive fast.
        // Bound the wait anyway: a wedged backend must never leave the chat spinning forever.
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(TimeSpan.FromSeconds(120));

        HttpResponseMessage resp;
        try
        {
            resp = await _streamHttp
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            SetOnline(false);
            throw new ControlApiException("Timed out waiting for the model to start responding.");
        }

        using var _resp = resp;
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized) InvalidateApiKey();
            var err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new ControlApiException(DescribeHttpError(resp.StatusCode, err), resp.StatusCode, Truncate(err, 800));
        }

        SetOnline(true);
        // Everything below runs on the thread pool: token delivery must never flood the UI
        // dispatcher (that starves layout/rendering and makes the reply look non-streaming).
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new StringBuilder();
        bool done = false;

        while (!ct.IsCancellationRequested && !done)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (line.Length == 0)
            {
                if (buffer.Length > 0)
                {
                    done = HandleChatSsePayload(buffer.ToString(), onChunk);
                    buffer.Clear();
                }
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = line.Substring(5).TrimStart();
                if (buffer.Length > 0) buffer.Append('\n');
                buffer.Append(payload);
            }
        }
        if (!done && buffer.Length > 0) HandleChatSsePayload(buffer.ToString(), onChunk);
    }

    private static bool HandleChatSsePayload(string payload, Action<ChatStreamChunk> onChunk)
    {
        if (payload == "[DONE]") return true;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;

            // The proxy (and llama-server) report mid-stream failures in the SSE envelope
            // instead of an HTTP status. Surface them instead of showing an empty reply.
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
            {
                var message = DescribeErrorElement(error);
                throw new ControlApiException(
                    string.IsNullOrWhiteSpace(message) ? L.T("backend_request_failed") : message,
                    null,
                    Truncate(payload, 800));
            }

            var chunk = new ChatStreamChunk();

            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var delta))
                {
                    if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                        chunk.Content = c.GetString();
                    if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                        chunk.Reasoning = rc.GetString();
                    else if (delta.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String)
                        chunk.Reasoning = r.GetString();
                }
                if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    chunk.FinishReason = fr.GetString();
                else if (choice.TryGetProperty("finish_reason", out fr) && fr.ValueKind == JsonValueKind.Null)
                    chunk.FinishReason = "stop";
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                chunk.PromptTokens = GetInt(usage, "prompt_tokens");
                chunk.CompletionTokens = GetInt(usage, "completion_tokens");
                chunk.TotalTokens = GetInt(usage, "total_tokens");
            }

            if (root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object)
            {
                chunk.PromptPerSecond = GetDouble(timings, "prompt_per_second");
                chunk.PredictedPerSecond = GetDouble(timings, "predicted_per_second");
                chunk.PromptMs = GetDouble(timings, "prompt_ms");
                chunk.PredictedMs = GetDouble(timings, "predicted_ms");
                chunk.DraftN = GetDouble(timings, "draft_n");
                chunk.DraftNAccepted = GetDouble(timings, "draft_n_accepted");
                chunk.PromptTokens ??= GetInt(timings, "prompt_n");
                chunk.CompletionTokens ??= GetInt(timings, "predicted_n");
            }

            onChunk(chunk);
        }
        catch (JsonException)
        {
            // Ignore a malformed chunk; the next one may be fine.
        }
        return false;
    }

    private static int? GetInt(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out i)) return i;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)d;
        return null;
    }

    private static double? GetDouble(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>Turns an OpenAI error envelope into one readable sentence.</summary>
    private static string DescribeHttpError(HttpStatusCode status, string? body)
    {
        var headline = status switch
        {
            HttpStatusCode.TooManyRequests => "The inference queue is full; retry in a moment.",
            HttpStatusCode.ServiceUnavailable => "The backend is not ready (no model loaded).",
            HttpStatusCode.BadGateway => "The backend could not reach llama-server.",
            HttpStatusCode.GatewayTimeout => "The backend timed out.",
            HttpStatusCode.Unauthorized => "Local API key is missing or invalid.",
            _ => $"HTTP {(int)status}",
        };

        var detail = ExtractErrorMessage(body);
        return string.IsNullOrWhiteSpace(detail) ? headline : $"{headline} {detail}";
    }

    private static string ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error))
                return DescribeErrorElement(error);
        }
        catch (JsonException)
        {
            // Not JSON (proxy page, HTML, ...): do not echo arbitrary payloads in the chat.
        }
        return "";
    }

    private static string DescribeErrorElement(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
            return error.GetString() ?? "";
        if (error.ValueKind == JsonValueKind.Object)
        {
            if (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return message.GetString() ?? "";
            if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                return code.GetString() ?? "";
        }
        return "";
    }
}
