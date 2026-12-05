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

    // ---------------- Generic JSON ----------------

    public async Task<T?> GetAsync<T>(string path, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(BaseUrl + path, HttpCompletionOption.ResponseHeadersRead, ct);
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
            using var content = body == null ? null : JsonContent.Create(body, options: RequestOpts);
            using var resp = await _http.PostAsync(BaseUrl + path, content, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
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
            using var content = body == null ? null : JsonContent.Create(body, options: RequestOpts);
            using var resp = await _http.PostAsync(BaseUrl + path, content, ct);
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
            using var content = body == null ? null : JsonContent.Create(body, options: RequestOpts);
            using var resp = await _http.PutAsync(BaseUrl + path, content, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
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
            using var content = body == null ? null : JsonContent.Create(body, options: RequestOpts);
            using var resp = await _http.PutAsync(BaseUrl + path, content, ct);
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
            using var resp = await _http.DeleteAsync(BaseUrl + path, ct);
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

    // ---------------- SSE ----------------

    /// <summary>Reads an SSE endpoint, invoking onData for every JSON payload. Reconnects are up to the caller.</summary>
    public async Task StreamSseAsync(string path, Func<JsonElement, Task> onData, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new ControlApiException($"HTTP {(int)resp.StatusCode} on {path}", resp.StatusCode);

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

    public async Task StreamChatAsync(object request, Action<ChatStreamChunk> onChunk, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v1/chat/completions");
        req.Content = JsonContent.Create(request, options: RequestOpts);
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var resp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            throw new ControlApiException($"HTTP {(int)resp.StatusCode}", resp.StatusCode, Truncate(err, 800));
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
                    HandleChatSsePayload(buffer.ToString(), onChunk);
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
        if (buffer.Length > 0) HandleChatSsePayload(buffer.ToString(), onChunk);
    }

    private static void HandleChatSsePayload(string payload, Action<ChatStreamChunk> onChunk)
    {
        if (payload == "[DONE]") return;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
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
                chunk.PromptTokens ??= GetInt(timings, "prompt_n");
                chunk.CompletionTokens ??= GetInt(timings, "predicted_n");
            }

            onChunk(chunk);
        }
        catch (JsonException)
        {
            // Ignore a malformed chunk; the next one may be fine.
        }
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
}
