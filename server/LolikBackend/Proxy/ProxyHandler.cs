using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LolikBackend.Logging;
using LolikBackend.Metrics;
using LolikBackend.Modes;
using LolikBackend.Storage;
using LolikBackend.Supervisor;
using Microsoft.AspNetCore.Http.Features;

namespace LolikBackend.Proxy;

/// <summary>
/// OpenAI-compatible reverse proxy from the public listener to the internal llama-server.
/// Generation calls are serialized through <see cref="GenerationQueue"/>; response bytes are
/// forwarded verbatim with a flush after every chunk so SSE reaches clients immediately.
/// </summary>
public sealed class ProxyHandler : IDisposable
{
    private const int MaxBodyForInspection = 16 * 1024 * 1024;
    private const int MaxJsonCapture = 4 * 1024 * 1024;
    private const int TailSize = 64 * 1024;

    private readonly LlamaSupervisor _supervisor;
    private readonly GenerationQueue _queue;
    private readonly ApiKeyStore _keys;
    private readonly MetricsCollector _metrics;
    private readonly RuntimeStats _runtime;
    private readonly SettingsStore _settings;
    private readonly ModelCatalog _catalog;
    private readonly ModeService _modes;
    private readonly LogHub _log;
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan ModeSwitchTimeout = TimeSpan.FromSeconds(180);

    public ProxyHandler(
        LlamaSupervisor supervisor,
        GenerationQueue queue,
        ApiKeyStore keys,
        MetricsCollector metrics,
        RuntimeStats runtime,
        SettingsStore settings,
        ModelCatalog catalog,
        ModeService modes,
        LogHub log)
    {
        _supervisor = supervisor;
        _queue = queue;
        _keys = keys;
        _metrics = metrics;
        _runtime = runtime;
        _settings = settings;
        _catalog = catalog;
        _modes = modes;
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ResponseDrainTimeout = TimeSpan.FromSeconds(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        AddCors(ctx);
        if (HttpMethods.IsOptions(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var path = ctx.Request.Path.Value ?? "";
        if (!path.Equals("/v1", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "Only /v1/* is exposed on the public API.");
            return;
        }

        var settings = _settings.Snapshot();
        if (settings.AuthRequired || settings.LanExposure)
        {
            var header = ctx.Request.Headers.Authorization.ToString();
            var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? header[7..].Trim()
                : null;
            if (!_keys.Validate(token))
            {
                ctx.Response.Headers.WWWAuthenticate = "Bearer";
                await WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_api_key",
                    "Missing or invalid API key. Send 'Authorization: Bearer <key>'.");
                return;
            }
        }

        _supervisor.Touch();

        var isModels = path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase)
                       || path.StartsWith("/v1/models/", StringComparison.OrdinalIgnoreCase);
        var isGeneration = HttpMethods.IsPost(ctx.Request.Method) &&
                           (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                            || path.EndsWith("/completions", StringComparison.OrdinalIgnoreCase)
                            || path.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase));

        // Model listings always come from the local mode/catalog map, whether or not a process
        // is running. This keeps the two selectable modes visible to OpenCode at all times.
        if (isModels)
        {
            await WriteModelsAsync(ctx, path);
            return;
        }

        byte[]? body = null;
        if (HasRequestBody(ctx.Request.Method) &&
            ctx.Request.ContentLength is { } length && length >= 0 && length <= MaxBodyForInspection)
        {
            body = await ReadBodyAsync(ctx.Request, ctx.RequestAborted);
        }

        // A known mode id (smart-35b / turbo-9b or the alias smart / turbo) selects that mode.
        // Omitted or unknown model names keep the existing behavior: use whatever is loaded.
        var requestedMode = isGeneration ? _modes.ResolveModelName(ReadRequestModel(body)) : null;

        if (!_supervisor.IsRunning && requestedMode is null)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "no_model_loaded",
                "No model is loaded. Load a model through the control API or request a mode id before calling /v1.");
            return;
        }

        var streamRequested = WantsStream(ctx, body);

        QueueTicket? ticket = null;
        IDisposable? lease = null;
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var sseHeadersSent = false;

        if (isGeneration)
        {
            ticket = _queue.Enqueue();
            if (ticket is null)
            {
                ctx.Response.Headers.RetryAfter = "1";
                await WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "queue_full",
                    "The single inference slot is busy and the queue is full. Retry in a moment.");
                return;
            }

            var acquire = _queue.AcquireAsync(ticket, waitCts.Token);
            if (streamRequested)
            {
                await Api.Sse.PrepareAsync(ctx, ctx.RequestAborted);
                sseHeadersSent = true;
                try
                {
                    while (!acquire.IsCompleted)
                    {
                        var delay = Task.Delay(TimeSpan.FromSeconds(10), waitCts.Token);
                        var first = await Task.WhenAny(acquire, delay);
                        if (first == acquire) break;
                        await Api.Sse.PingAsync(ctx, ctx.RequestAborted);
                    }
                    lease = await acquire;
                }
                catch
                {
                    waitCts.Cancel();
                    ReleaseAbandoned(acquire);
                    throw;
                }
            }
            else
            {
                lease = await acquire;
            }
        }

        try
        {
            ModeDefinition? responseMode = null;

            if (isGeneration)
            {
                if (requestedMode is not null)
                {
                    // The generation slot is already held, so no request can start inference
                    // against the process while it is being stopped and replaced.
                    using var switchCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                    switchCts.CancelAfter(ModeSwitchTimeout);

                    var outcome = await _modes.EnsureModeLoadedAsync(requestedMode, switchCts.Token)
                        .ConfigureAwait(false);
                    if (!outcome.Ok)
                    {
                        await WriteModelLoadFailureAsync(ctx, sseHeadersSent, outcome.Error ?? "Model load failed.");
                        return;
                    }

                    responseMode = requestedMode;
                }
                else
                {
                    if (!_supervisor.IsRunning)
                    {
                        await WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "no_model_loaded",
                            "No model is loaded. Load a model through the control API before calling /v1.");
                        return;
                    }

                    responseMode = _modes.GetLoadedMode();
                }
            }

            var responseModelId = responseMode?.ModelId;

            // Growing-prefix reuse: send every client's conversation to the same upstream model
            // id and the same (single) slot so llama-server's natural prompt cache keeps the KV
            // prefix. The message array is passed through untouched — no reordering, rewriting or
            // history trimming, because any of those would invalidate the cached prefix.
            var upstreamBody = RewriteUpstreamRequest(body, isGeneration, responseModelId);

            var target = $"{_supervisor.BaseUrl}{path}{ctx.Request.QueryString}";
            using var upstreamRequest = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };

            CopyRequestHeaders(ctx, upstreamRequest);

            if (upstreamBody is not null)
            {
                var content = new ByteArrayContent(upstreamBody);
                CopyContentHeaders(ctx, content);
                upstreamRequest.Content = content;
            }
            else if (HasRequestBody(ctx.Request.Method) && ctx.Request.ContentLength != 0)
            {
                var content = new StreamContent(ctx.Request.Body);
                CopyContentHeaders(ctx, content);
                upstreamRequest.Content = content;
            }

            var stopwatch = Stopwatch.StartNew();
            using var upstream = await _http.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                ctx.RequestAborted).ConfigureAwait(false);

            var firstByteAt = (double?)null;

            if (sseHeadersSent)
            {
                if (!upstream.IsSuccessStatusCode)
                {
                    var detail = await SafeReadAsync(upstream, 8192).ConfigureAwait(false);
                    var reason = UpstreamErrorText(detail);
                    var overflow = IsContextOverflow(reason) || IsContextOverflow(detail);
                    var message = overflow
                        ? ContextOverflowMessage()
                        : string.IsNullOrWhiteSpace(reason)
                            ? $"Upstream returned {(int)upstream.StatusCode}."
                            : $"Upstream returned {(int)upstream.StatusCode}: {reason}";
                    await Api.Sse.DataAsync(ctx, new
                    {
                        error = new
                        {
                            message,
                            type = overflow ? "context_length_exceeded" : "upstream_error",
                            code = overflow ? "context_length_exceeded" : "upstream_error",
                            contextSize = overflow ? _supervisor.ContextSize : (int?)null,
                        },
                    }, ctx.RequestAborted);
                    // Terminate the stream so clients that stop on [DONE] never hang after an error.
                    await Api.Sse.DoneAsync(ctx, ctx.RequestAborted);
                    return;
                }
            }
            else
            {
                // A generation error is small enough to buffer. Map llama-server's context
                // overflow into an explicit OpenAI error instead of a generic upstream failure.
                if (isGeneration && !upstream.IsSuccessStatusCode)
                {
                    var detail = await ReadAllAsync(upstream, 16 * 1024, ctx.RequestAborted)
                        .ConfigureAwait(false);
                    var reason = UpstreamErrorText(detail);
                    if (IsContextOverflow(reason) || IsContextOverflow(detail))
                    {
                        await WriteErrorAsync(ctx, StatusCodes.Status400BadRequest,
                            "context_length_exceeded", ContextOverflowMessage(),
                            "context_length_exceeded", _supervisor.ContextSize);
                        return;
                    }

                    CopyResponseHeaders(ctx, upstream);
                    ctx.Response.ContentLength = null;
                    await ctx.Response.WriteAsync(detail, ctx.RequestAborted).ConfigureAwait(false);
                    return;
                }

                CopyResponseHeaders(ctx, upstream);
            }

            var responseContentType = upstream.Content.Headers.ContentType?.MediaType ?? "";
            if (responseContentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            // The caller asked for SSE but upstream answered with a single JSON document
            // (llama-server ignores stream=true in a few error/fallback cases). Re-emit it as
            // one OpenAI-style chunk so the client still renders the answer instead of nothing.
            if (sseHeadersSent && responseContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var json = await ReadAllAsync(upstream, MaxJsonCapture, ctx.RequestAborted).ConfigureAwait(false);
                if (isGeneration && upstream.IsSuccessStatusCode)
                {
                    firstByteAt ??= stopwatch.Elapsed.TotalMilliseconds;
                    if (responseModelId is not null) json = PatchModelField(json, responseModelId);
                    var bytes = Encoding.UTF8.GetBytes(json);
                    CaptureTimings(bytes, bytes.Length, false, Array.Empty<byte>(), 0, firstByteAt);
                }
                await WriteJsonAsSseAsync(ctx, json, ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            // A normal (non-streaming) JSON completion is buffered only when the model field
            // must be rewritten to the selected mode id.
            if (!sseHeadersSent && isGeneration && upstream.IsSuccessStatusCode &&
                responseModelId is not null &&
                responseContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var json = await ReadAllAsync(upstream, MaxJsonCapture, ctx.RequestAborted).ConfigureAwait(false);
                firstByteAt ??= stopwatch.Elapsed.TotalMilliseconds;
                json = PatchModelField(json, responseModelId);
                var bytes = Encoding.UTF8.GetBytes(json);
                CaptureTimings(bytes, bytes.Length, false, Array.Empty<byte>(), 0, firstByteAt);
                await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted).ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            // Streaming completion: rewrite the standard "model" field on every SSE data frame.
            if (responseContentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase) &&
                responseModelId is not null)
            {
                var sseTail = new byte[TailSize];
                var sseTailLength = 0;
                await using var sseStream = await upstream.Content.ReadAsStreamAsync(ctx.RequestAborted).ConfigureAwait(false);
                using var reader = new StreamReader(sseStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                    bufferSize: 32 * 1024, leaveOpen: false);
                while (true)
                {
                    var line = await reader.ReadLineAsync(ctx.RequestAborted).ConfigureAwait(false);
                    if (line is null) break;
                    firstByteAt ??= stopwatch.Elapsed.TotalMilliseconds;

                    var output = line;
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var payload = line[5..].Trim();
                        if (payload.Length > 0 && payload != "[DONE]" && payload.StartsWith('{'))
                            output = "data: " + PatchModelField(payload, responseModelId);
                    }

                    var lineBytes = Encoding.UTF8.GetBytes(output + "\n");
                    await ctx.Response.Body.WriteAsync(lineBytes, ctx.RequestAborted).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                    sseTailLength = FeedTail(sseTail, sseTailLength, lineBytes);
                }

                if (isGeneration && upstream.IsSuccessStatusCode)
                    CaptureTimings(null, 0, false, sseTail, sseTailLength, firstByteAt);
                return;
            }

            byte[]? jsonCapture = responseContentType.Contains("json", StringComparison.OrdinalIgnoreCase) ? new byte[MaxJsonCapture] : null;
            var jsonLength = 0;
            var truncateJson = false;

            var tail = new byte[TailSize];
            var tailLength = 0;

            await using var responseStream = await upstream.Content.ReadAsStreamAsync(ctx.RequestAborted).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                int read;
                while ((read = await responseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ctx.RequestAborted)
                           .ConfigureAwait(false)) > 0)
                {
                    firstByteAt ??= stopwatch.Elapsed.TotalMilliseconds;

                    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);

                    if (jsonCapture is not null && jsonLength < jsonCapture.Length)
                    {
                        var copy = Math.Min(read, jsonCapture.Length - jsonLength);
                        Buffer.BlockCopy(buffer, 0, jsonCapture, jsonLength, copy);
                        jsonLength += copy;
                        if (copy < read) truncateJson = true;
                    }

                    tailLength = FeedTail(tail, tailLength, buffer.AsSpan(0, read));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (isGeneration && upstream.IsSuccessStatusCode)
                CaptureTimings(jsonCapture, jsonLength, truncateJson, tail, tailLength, firstByteAt);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // client went away
        }
        catch (OperationCanceledException) when (waitCts.IsCancellationRequested)
        {
            // queue wait abandoned
        }
        catch (Exception ex)
        {
            _log.Warn("backend", $"Proxy error for {path}: {ex.Message}");
            if (!ctx.Response.HasStarted)
            {
                await WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "upstream_error",
                    $"llama-server is not reachable: {ex.Message}");
            }
            else
            {
                ctx.Abort();
            }
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private void CaptureTimings(byte[]? jsonCapture, int jsonLength, bool truncated, byte[] tail, int tailLength, double? firstByteMs)
    {
        RequestTiming? timing = null;

        if (jsonCapture is not null && jsonLength > 0 && !truncated)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonCapture.AsMemory(0, jsonLength));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("timings", out var timings))
                {
                    timing = TimingFrom(timings, firstByteMs);
                }
            }
            catch
            {
                // not a complete JSON body
            }
        }

        if (timing is null && tailLength > 0)
        {
            try
            {
                var text = Encoding.UTF8.GetString(tail, 0, tailLength);
                var lines = text.Split('\n');
                for (var i = lines.Length - 1; i >= 0; i--)
                {
                    var line = lines[i].Trim();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var payload = line[5..].Trim();
                    if (payload.Length == 0 || payload == "[DONE]" || !payload.Contains("\"timings\"")) continue;
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("timings", out var timings))
                    {
                        timing = TimingFrom(timings, firstByteMs);
                        break;
                    }
                }
            }
            catch
            {
                // partial tail
            }
        }

        if (timing is null && firstByteMs is { } ttft)
            timing = new RequestTiming { TtftMs = ttft };

        if (timing is not null) _metrics.RecordRequest(timing);

        CaptureRuntime(jsonCapture, jsonLength, truncated, tail, tailLength, firstByteMs);
    }

    /// <summary>
    /// Expands a streaming SSE tail into a JSON element when it carries usage/timings. Streaming
    /// clients often stop at [DONE], so the numbers are only in the last data frame.
    /// </summary>
    private void CaptureRuntime(
        byte[]? jsonCapture, int jsonLength, bool truncated, byte[] tail, int tailLength,
        double? firstByteMs)
    {
        JsonDocument? doc = null;
        try
        {
            if (jsonCapture is not null && jsonLength > 0 && !truncated)
            {
                doc = JsonDocument.Parse(jsonCapture.AsMemory(0, jsonLength));
            }
            else if (tailLength > 0)
            {
                var text = Encoding.UTF8.GetString(tail, 0, tailLength);
                var lines = text.Split('\n');
                for (var i = lines.Length - 1; i >= 0; i--)
                {
                    var line = lines[i].Trim();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var payload = line[5..].Trim();
                    if (payload.Length == 0 || payload == "[DONE]" || payload[0] != '{') continue;
                    if (!payload.Contains("\"timings\"") && !payload.Contains("\"usage\"")) continue;
                    try
                    {
                        doc = JsonDocument.Parse(payload);
                    }
                    catch
                    {
                        continue;
                    }
                    break;
                }
            }

            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                _runtime.MarkStale();
                return;
            }

            var root = doc.RootElement;
            JsonElement? timings = null;
            if (root.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
                timings = t;
            JsonElement? usage = null;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                usage = u;

            if (timings is null && usage is null)
            {
                _runtime.MarkStale();
                return;
            }

            double? promptPerSecond = null, predictedPerSecond = null, ttft = null;
            long? cacheN = null, promptN = null, predictedN = null;
            if (timings is { } tm)
            {
                promptPerSecond = Double(tm, "prompt_per_second");
                predictedPerSecond = Double(tm, "predicted_per_second");
                cacheN = Long(tm, "cache_n");
                promptN = Long(tm, "prompt_n");
                predictedN = Long(tm, "predicted_n");
                ttft = Double(tm, "prompt_ms") ?? firstByteMs;
            }

            long? usagePrompt = null, completion = null, cached = null;
            if (usage is { } us)
            {
                usagePrompt = Long(us, "prompt_tokens");
                completion = Long(us, "completion_tokens");
                if (us.TryGetProperty("prompt_tokens_details", out var details) &&
                    details.ValueKind == JsonValueKind.Object)
                    cached = Long(details, "cached_tokens");
            }

            var reused = cacheN is null && cached is null
                ? (long?)null
                : Math.Max(cacheN ?? 0, cached ?? 0);
            var promptTotal = promptN ?? usagePrompt;
            var completionTotal = predictedN ?? completion;
            long? context = promptTotal.HasValue && completionTotal.HasValue
                ? promptTotal.Value + completionTotal.Value
                : null;

            _runtime.Record(new RuntimeSample(
                promptPerSecond, predictedPerSecond, cacheN, promptN, predictedN,
                usagePrompt, completion, cached, reused, context, ttft, "proxy",
                DateTimeOffset.UtcNow));
        }
        catch
        {
            _runtime.MarkStale();
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed) ? parsed : null;

    private static double? Double(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out var parsed) ? parsed : null;

    /// <summary>
    /// Normalizes generation bodies for stable prefix reuse: one canonical upstream model id and
    /// the single slot. Returns the original bytes when the body is not JSON or is not a
    /// generation request, and never touches <c>messages</c>.
    /// </summary>
    private byte[]? RewriteUpstreamRequest(byte[]? body, bool isGeneration, string? modelId)
    {
        if (body is null || body.Length == 0 || !isGeneration) return body;

        try
        {
            var node = JsonNode.Parse(body);
            if (node is not JsonObject obj) return body;

            if (!string.IsNullOrWhiteSpace(modelId)) obj["model"] = modelId;

            // Slot affinity only applies to generation endpoints (chat/completions and legacy
            // completions). Embeddings must not receive an id_slot field. A client-supplied
            // slot (1..n) is invalid with --parallel 1, so it is always overwritten.
            var generationShape = obj.ContainsKey("messages") || obj.ContainsKey("prompt");
            if (generationShape) obj["id_slot"] = 0;

            return Encoding.UTF8.GetBytes(obj.ToJsonString(_json));
        }
        catch
        {
            return body;
        }
    }

    private static RequestTiming TimingFrom(JsonElement timings, double? firstByteMs)
    {
        var timing = new RequestTiming();
        if (timings.TryGetProperty("predicted_per_second", out var dps) && dps.TryGetDouble(out var decode))
            timing.DecodeTps = decode;
        if (timings.TryGetProperty("prompt_per_second", out var pps) && pps.TryGetDouble(out var prefill))
            timing.PrefillTps = prefill;
        if (timings.TryGetProperty("prompt_ms", out var pms) && pms.TryGetDouble(out var promptMs))
            timing.TtftMs = promptMs;
        else
            timing.TtftMs = firstByteMs;

        if (timings.TryGetProperty("prompt_n", out var pn) && pn.TryGetInt64(out var promptN))
            timing.PromptTokens = promptN;
        if (timings.TryGetProperty("predicted_n", out var dn) && dn.TryGetInt64(out var predN))
            timing.PredictedTokens = predN;

        if (timings.TryGetProperty("draft_n", out var draft) && draft.TryGetDouble(out var draftN) && draftN > 0 &&
            timings.TryGetProperty("draft_n_accepted", out var accepted) && accepted.TryGetDouble(out var acceptedN))
        {
            timing.AcceptRate = Math.Clamp(acceptedN / draftN, 0, 1);
        }

        return timing;
    }

    private static void ReleaseAbandoned(Task<IDisposable> acquire)
    {
        if (acquire.IsCompletedSuccessfully)
        {
            acquire.Result.Dispose();
            return;
        }

        _ = acquire.ContinueWith(t =>
        {
            if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose();
            else _ = t.Exception;
        }, TaskScheduler.Default);
    }

    private static int FeedTail(byte[] tail, int current, ReadOnlySpan<byte> data)    {
        if (data.Length >= tail.Length)
        {
            data[^tail.Length..].CopyTo(tail);
            return tail.Length;
        }

        var overflow = current + data.Length - tail.Length;
        if (overflow > 0)
        {
            Buffer.BlockCopy(tail, overflow, tail, 0, current - overflow);
            current -= overflow;
        }

        data.CopyTo(tail.AsSpan(current));
        return current + data.Length;
    }

    private static bool WantsStream(HttpContext ctx, byte[]? body)
    {
        var accept = ctx.Request.Headers.Accept.ToString();
        if (accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)) return true;
        if (body is null || body.Length == 0 || body.Length > 4 * 1024 * 1024) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("stream", out var stream) &&
                   stream.ValueKind is JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasRequestBody(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method);

    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await request.Body.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static void CopyRequestHeaders(HttpContext ctx, HttpRequestMessage upstream)
    {
        foreach (var header in ctx.Request.Headers)
        {
            if (IsHopByHop(header.Key) || header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            upstream.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
    }

    private static void CopyContentHeaders(HttpContext ctx, HttpContent content)
    {
        foreach (var header in ctx.Request.Headers)
        {
            if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }
    }

    private static void CopyResponseHeaders(HttpContext ctx, HttpResponseMessage upstream)
    {
        ctx.Response.StatusCode = (int)upstream.StatusCode;

        foreach (var header in upstream.Headers)
        {
            if (IsHopByHop(header.Key)) continue;
            ctx.Response.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in upstream.Content.Headers)
        {
            if (IsHopByHop(header.Key) || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            ctx.Response.Headers[header.Key] = header.Value.ToArray();
        }
    }

    private static bool IsHopByHop(string name) =>
        name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Trailer", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);

    private static void AddCors(HttpContext ctx)
    {
        ctx.Response.Headers.AccessControlAllowOrigin = "*";
        ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
        ctx.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type, Accept, X-Requested-With";
        ctx.Response.Headers.AccessControlMaxAge = "86400";
    }

    private async Task WriteErrorAsync(
        HttpContext ctx, int status, string code, string message, string? type = null,
        int? contextSize = null)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            error = new
            {
                message,
                type = type ?? (status == 429 ? "rate_limit_error" : "invalid_request_error"),
                code,
                contextSize,
            },
        };
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, _json), ctx.RequestAborted);
    }

    private async Task WriteModelLoadFailureAsync(HttpContext ctx, bool sseHeadersSent, string message)
    {
        if (sseHeadersSent)
        {
            await Api.Sse.DataAsync(ctx, new
            {
                error = new { message, type = "server_error", code = "model_load_failed" },
            }, ctx.RequestAborted);
            await Api.Sse.DoneAsync(ctx, ctx.RequestAborted);
            return;
        }

        await WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "model_load_failed",
            message, "server_error");
    }

    /// <summary>
    /// OpenAI-compatible /v1/models. The two main modes are always listed under their stable
    /// selectable ids (smart-35b / turbo-9b), followed by the underlying GGUF catalog ids.
    /// </summary>
    private async Task WriteModelsAsync(HttpContext ctx, string path)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method))
        {
            await WriteErrorAsync(ctx, StatusCodes.Status405MethodNotAllowed, "method_not_allowed",
                "Use GET to list models.");
            return;
        }

        var loaded = _modes.GetLoadedMode();
        var activeMode = _settings.Snapshot().ActiveMode;

        if (path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/v1/models/", StringComparison.OrdinalIgnoreCase))
        {
            var data = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var definition in ModeCatalog.All)
            {
                // Non-experimental modes are always listed; experimental XL/XXL variants only
                // appear when they are explicitly enabled and the fit planner confirms them.
                if (definition.Experimental)
                {
                    if (!await _modes.IsModeAvailableAsync(definition, ctx.RequestAborted).ConfigureAwait(false))
                        continue;
                }
                else if (!_modes.IsModeEnabled(definition))
                {
                    continue;
                }

                var obj = ModelObject(definition.ModelId, loaded?.Id == definition.Id,
                    string.Equals(activeMode, definition.Id, StringComparison.OrdinalIgnoreCase));
                obj["x-lolik-mode"] = definition.Id;
                obj["x-lolik-context"] = definition.DefaultContextSize;
                obj["x-lolik-max-context"] = definition.ContextSize;
                obj["x-lolik-kv-cache"] = definition.KvCacheType;
                obj["context_length"] = definition.DefaultContextSize;
                obj["max_model_len"] = definition.ContextSize;
                if (definition.Experimental) obj["x-lolik-experimental"] = true;
                data.Add(obj);
                seen.Add(definition.ModelId);
            }

            foreach (var model in _catalog.Models.Where(m => m.Downloaded))
            {
                if (!seen.Add(model.Id)) continue;
                var mode = ModeCatalog.ForPath(model.Path);
                var obj = ModelObject(model.Id, mode is not null && loaded?.Id == mode.Id,
                    mode is not null &&
                    string.Equals(activeMode, mode.Id, StringComparison.OrdinalIgnoreCase));
                if (mode is not null) obj["x-lolik-mode"] = mode.Id;
                data.Add(obj);
            }

            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new { @object = "list", data });
            return;
        }

        var id = Uri.UnescapeDataString(path["/v1/models/".Length..].Trim('/'));
        var modeDefinition = ModeCatalog.Find(id);
        if (modeDefinition is not null && _modes.IsModeEnabled(modeDefinition) &&
            (!modeDefinition.Experimental ||
             await _modes.IsModeAvailableAsync(modeDefinition, ctx.RequestAborted).ConfigureAwait(false)))
        {
            var obj = ModelObject(modeDefinition.ModelId, loaded?.Id == modeDefinition.Id,
                string.Equals(activeMode, modeDefinition.Id, StringComparison.OrdinalIgnoreCase));
            obj["x-lolik-mode"] = modeDefinition.Id;
            obj["x-lolik-context"] = modeDefinition.DefaultContextSize;
            obj["x-lolik-max-context"] = modeDefinition.ContextSize;
            obj["x-lolik-kv-cache"] = modeDefinition.KvCacheType;
            obj["context_length"] = modeDefinition.DefaultContextSize;
            obj["max_model_len"] = modeDefinition.ContextSize;
            if (modeDefinition.Experimental) obj["x-lolik-experimental"] = true;
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, obj);
            return;
        }

        var modelInfo = _catalog.Find(id);
        if (modelInfo is null)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "model_not_found",
                $"Model '{id}' was not found.");
            return;
        }

        var modelMode = ModeCatalog.ForPath(modelInfo.Path);
        var modelObject = ModelObject(modelInfo.Id, modelMode is not null && loaded?.Id == modelMode.Id,
            modelMode is not null &&
            string.Equals(activeMode, modelMode.Id, StringComparison.OrdinalIgnoreCase));
        if (modelMode is not null) modelObject["x-lolik-mode"] = modelMode.Id;
        await WriteJsonAsync(ctx, StatusCodes.Status200OK, modelObject);
    }

    private static JsonObject ModelObject(string id, bool loaded, bool active)
    {
        var obj = new JsonObject
        {
            ["id"] = id,
            ["object"] = "model",
            ["created"] = 0,
            ["owned_by"] = "lolik",
        };
        if (loaded) obj["x-lolik-loaded"] = true;
        if (active) obj["x-lolik-active"] = true;
        return obj;
    }

    /// <summary>Extracts the OpenAI "model" field without failing on malformed request bodies.</summary>
    private static string? ReadRequestModel(byte[]? body)
    {
        if (body is null || body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("model", out var model) &&
                model.ValueKind == JsonValueKind.String)
                return model.GetString();
        }
        catch (JsonException)
        {
            // Let llama-server report the malformed body.
        }
        return null;
    }

    /// <summary>Replaces the standard "model" field of a JSON completion chunk/object.</summary>
    private string PatchModelField(string json, string modelId)
    {
        try
        {
            if (JsonNode.Parse(json) is JsonObject obj)
            {
                obj["model"] = modelId;
                return obj.ToJsonString(_json);
            }
        }
        catch (JsonException)
        {
            // Not the JSON shape we can patch; forward verbatim.
        }
        return json;
    }

    private async Task WriteJsonAsync(HttpContext ctx, int status, object payload)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, _json), ctx.RequestAborted);
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, int max)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[max];
            var read = await stream.ReadAsync(buffer);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Reads a bounded response body completely (one <c>ReadAsync</c> may only return part of it).</summary>
    private static async Task<string> ReadAllAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[Math.Min(max, 64 * 1024)];
            while (ms.Length < max)
            {
                var want = (int)Math.Min(buffer.Length, max - ms.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Detects llama-server's context-overflow wording. With --no-context-shift the engine
    /// refuses an over-long request instead of discarding history, so this is a hard error the
    /// GUI/OpenCode must surface rather than a warning.
    /// </summary>
    private static bool IsContextOverflow(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return false;
        var text = detail.ToLowerInvariant();
        var mentionsContext = text.Contains("context") || text.Contains("n_past") ||
                              text.Contains("prompt is too long");
        var mentionsExcess = text.Contains("exceed") || text.Contains("too long") ||
                             text.Contains("too large") || text.Contains("overflow") ||
                             text.Contains("not enough") || text.Contains("out of range");
        return mentionsContext && mentionsExcess;
    }

    private string ContextOverflowMessage()
    {
        var size = _supervisor.ContextSize;
        var effective = size > 0 ? $"{size} tokens" : "the effective context";
        return $"The request exceeds {effective}. Context truncation is disabled, so history was " +
               "not discarded; reduce the prompt or select a mode with a larger context.";
    }

    /// <summary>Pulls <c>error.message</c> out of an upstream JSON error body, if present.</summary>
    private static string UpstreamErrorText(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "";
        try
        {
            using var doc = JsonDocument.Parse(detail);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                    return message.GetString() ?? "";
                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString() ?? "";
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall back to the status-only message.
        }
        return "";
    }

    /// <summary>Re-emits a non-streaming completion as one SSE chunk plus [DONE].</summary>
    private static async Task WriteJsonAsSseAsync(HttpContext ctx, string json, CancellationToken ct)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject;
            if (root is not null &&
                root["choices"] is JsonArray { Count: > 0 } choices &&
                choices[0] is JsonObject choice &&
                choice["message"] is JsonObject message)
            {
                var delta = new JsonObject();
                if (message["content"] is { } content) delta["content"] = content.DeepClone();
                if (message["reasoning_content"] is { } reasoning) delta["reasoning_content"] = reasoning.DeepClone();

                var chunk = new JsonObject
                {
                    ["choices"] = new JsonArray(new JsonObject
                    {
                        ["index"] = 0,
                        ["delta"] = delta,
                        ["finish_reason"] = "stop",
                    }),
                };
                if (root["usage"] is { } usage) chunk["usage"] = usage.DeepClone();
                if (root["timings"] is { } timings) chunk["timings"] = timings.DeepClone();
                await Api.Sse.DataAsync(ctx, chunk, ct).ConfigureAwait(false);
            }
            else
            {
                await Api.Sse.DataAsync(ctx, new
                {
                    error = new { message = "Upstream returned a response that is not an OpenAI completion.", type = "upstream_error" },
                }, ct).ConfigureAwait(false);
            }
        }
        catch (JsonException)
        {
            await Api.Sse.DataAsync(ctx, new
            {
                error = new { message = "Upstream returned malformed JSON for a streaming request.", type = "upstream_error" },
            }, ct).ConfigureAwait(false);
        }

        await Api.Sse.DoneAsync(ctx, ct).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();
}
