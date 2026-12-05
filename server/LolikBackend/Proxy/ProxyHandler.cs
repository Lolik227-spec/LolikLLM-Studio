using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using LolikBackend.Logging;
using LolikBackend.Metrics;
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
{    private const int MaxBodyForInspection = 16 * 1024 * 1024;
    private const int MaxJsonCapture = 4 * 1024 * 1024;
    private const int TailSize = 64 * 1024;

    private readonly LlamaSupervisor _supervisor;
    private readonly GenerationQueue _queue;
    private readonly ApiKeyStore _keys;
    private readonly MetricsCollector _metrics;
    private readonly SettingsStore _settings;
    private readonly ModelCatalog _catalog;
    private readonly LogHub _log;
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public ProxyHandler(
        LlamaSupervisor supervisor,
        GenerationQueue queue,
        ApiKeyStore keys,
        MetricsCollector metrics,
        SettingsStore settings,
        ModelCatalog catalog,
        LogHub log)
    {
        _supervisor = supervisor;
        _queue = queue;
        _keys = keys;
        _metrics = metrics;
        _settings = settings;
        _catalog = catalog;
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

        // llama-server is not running (no model yet, or test mode): answer the model listing
        // from the local catalog and fail generations with a clear, structured error instead
        // of a raw connection-refused 502.
        if (isModels && !_supervisor.IsRunning)
        {
            await WriteCatalogModelsAsync(ctx, path);
            return;
        }

        if (!isModels && !_supervisor.IsRunning)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "no_model_loaded",
                "No model is loaded. Load a model through the control API before calling /v1.");
            return;
        }

        byte[]? body = null;
        if (!isModels && HasRequestBody(ctx.Request.Method) &&
            ctx.Request.ContentLength is { } length && length >= 0 && length <= MaxBodyForInspection)
        {
            body = await ReadBodyAsync(ctx.Request, ctx.RequestAborted);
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
            var target = $"{_supervisor.BaseUrl}{path}{ctx.Request.QueryString}";
            using var upstreamRequest = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };

            CopyRequestHeaders(ctx, upstreamRequest);

            if (body is not null)
            {
                var content = new ByteArrayContent(body);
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
                    await Api.Sse.DataAsync(ctx, new
                    {
                        error = new { message = $"Upstream returned {(int)upstream.StatusCode}. {detail}", type = "upstream_error" },
                    }, ctx.RequestAborted);
                    return;
                }
            }
            else
            {
                CopyResponseHeaders(ctx, upstream);
            }

            var responseContentType = upstream.Content.Headers.ContentType?.MediaType ?? "";
            if (responseContentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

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

    private async Task WriteErrorAsync(HttpContext ctx, int status, string code, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            error = new
            {
                message,
                type = status == 429 ? "rate_limit_error" : "invalid_request_error",
                code,
            },
        };
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, _json), ctx.RequestAborted);
    }

    /// <summary>OpenAI-compatible /v1/models served from the catalog while no process is loaded.</summary>
    private async Task WriteCatalogModelsAsync(HttpContext ctx, string path)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method))
        {
            await WriteErrorAsync(ctx, StatusCodes.Status405MethodNotAllowed, "method_not_allowed",
                "Use GET to list models.");
            return;
        }

        if (path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/v1/models/", StringComparison.OrdinalIgnoreCase))
        {
            var data = _catalog.Models
                .Where(m => m.Downloaded)
                .Select(m => new { id = m.Id, @object = "model", created = 0L, owned_by = "lolik" })
                .ToArray();
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new { @object = "list", data });
            return;
        }

        var id = Uri.UnescapeDataString(path["/v1/models/".Length..].Trim('/'));
        var model = _catalog.Find(id);
        if (model is null)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "model_not_found",
                $"Model '{id}' was not found.");
            return;
        }

        await WriteJsonAsync(ctx, StatusCodes.Status200OK,
            new { id = model.Id, @object = "model", created = 0L, owned_by = "lolik" });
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

    public void Dispose() => _http.Dispose();
}
