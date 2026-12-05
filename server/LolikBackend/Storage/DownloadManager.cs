using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using LolikBackend.Contracts;
using LolikBackend.Logging;

namespace LolikBackend.Storage;

/// <summary>
/// Real resumable HTTP downloader. One background worker per item; pause cancels the
/// in-flight response but keeps the .part file, resume continues with a Range request.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DownloadTaskState> _items = new();
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly LogHub _log;

    public DownloadManager(LogHub log)
    {
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.None,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public DownloadItem Start(DownloadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Url)) throw new ArgumentException("url is required.");
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("url must be an absolute http(s) URL.");
        if (string.IsNullOrWhiteSpace(request.Dest)) throw new ArgumentException("dest is required.");

        var dest = request.Dest.Trim();
        if (dest.EndsWith(Path.DirectorySeparatorChar) || dest.EndsWith(Path.AltDirectorySeparatorChar) ||
            Directory.Exists(dest))
        {
            var fileName = Path.GetFileName(uri.LocalPath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "download.bin";
            dest = Path.Combine(dest, fileName);
        }
        dest = Path.GetFullPath(dest);

        var id = Guid.NewGuid().ToString("N")[..12];
        var state = new DownloadTaskState
        {
            Id = id,
            Url = request.Url,
            Dest = dest,
            Part = dest + ".part",
            Expected = request.ExpectedBytes,
            Sha256 = string.IsNullOrWhiteSpace(request.Sha256) ? null : request.Sha256!.Trim(),
        };

        try
        {
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(state.Part))
            {
                lock (_lock) state.Item.Bytes = new FileInfo(state.Part).Length;
            }
            else if (File.Exists(dest) && request.ExpectedBytes is { } expected &&
                     new FileInfo(dest).Length == expected)
            {
                lock (_lock)
                {
                    state.Item.Bytes = expected;
                    state.Item.TotalBytes = expected;
                    state.Item.State = "done";
                    _items[id] = state;
                }
                return state.Snapshot();
            }
            else if (File.Exists(dest))
            {
                File.Delete(dest);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Cannot prepare destination '{dest}': {ex.Message}", ex);
        }

        lock (_lock)
        {
            state.Item.TotalBytes = request.ExpectedBytes ?? state.Item.Bytes;
            state.Item.State = "running";
            _items[id] = state;
        }

        _log.Info("backend", $"Download started: {SafeUrl(uri)} -> {dest}");
        _ = Task.Run(() => RunAsync(state, _disposeCts.Token), CancellationToken.None);
        return state.Snapshot();
    }

    public DownloadItem? Pause(string id)
    {
        DownloadTaskState? state;
        lock (_lock) _items.TryGetValue(id, out state);
        if (state is null) return null;
        if (state.Item.State != "running") return state.Snapshot();

        state.Paused = true;
        state.Item.State = "paused";
        try { state.CurrentAttempt?.Cancel(); } catch { }
        return state.Snapshot();
    }

    public DownloadItem? Resume(string id)
    {
        DownloadTaskState? state;
        lock (_lock) _items.TryGetValue(id, out state);
        if (state is null) return null;
        if (state.Item.State != "paused") return state.Snapshot();

        state.Paused = false;
        state.Item.State = "running";
        return state.Snapshot();
    }

    public DownloadItem? Cancel(string id)
    {
        DownloadTaskState? state;
        lock (_lock) _items.TryGetValue(id, out state);
        if (state is null) return null;

        state.Cancelled = true;
        try { state.CurrentAttempt?.Cancel(); } catch { }
        lock (_lock)
        {
            state.Item.State = "error";
            state.Item.Error = "cancelled";
            state.Item.Mbps = 0;
        }
        return state.Snapshot();
    }

    public IReadOnlyList<DownloadItem> List()
    {
        lock (_lock) return _items.Values.Select(s => s.Snapshot()).OrderByDescending(s => s.CreatedAt).ToList();
    }

    public DownloadItem? Get(string id)
    {
        lock (_lock) return _items.TryGetValue(id, out var state) ? state.Snapshot() : null;
    }

    private async Task RunAsync(DownloadTaskState state, CancellationToken disposeToken)
    {
        var lastBytes = 0L;
        var lastAt = DateTime.UtcNow;

        try
        {
            while (!state.Cancelled && !disposeToken.IsCancellationRequested)
            {
            if (state.Paused)
            {
                try { await Task.Delay(200, disposeToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            try
            {
                long existing;
                try { existing = File.Exists(state.Part) ? new FileInfo(state.Part).Length : 0; }
                catch { existing = 0; }

                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
                state.CurrentAttempt = attempt;

                using var request = new HttpRequestMessage(HttpMethod.Get, state.Url);
                request.Headers.UserAgent.ParseAdd("LolikBackend/0.1");
                if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
                {
                    // Already complete on the server: verify the part size against the remote total.
                    var alreadyTotal = ParseTotal(response.Content.Headers.ContentRange) ?? existing;
                    if (existing >= alreadyTotal)
                    {
                        existing = alreadyTotal;
                        state.Item.Bytes = existing;
                        state.Item.TotalBytes = alreadyTotal;
                        await CompleteAsync(state).ConfigureAwait(false);
                        return;
                    }
                }

                if (response.StatusCode != HttpStatusCode.PartialContent && existing > 0)
                {
                    // Server ignored Range: restart from zero rather than corrupting the file.
                    existing = 0;
                    try { File.Delete(state.Part); } catch { }
                }

                if (!response.IsSuccessStatusCode &&
                    response.StatusCode != HttpStatusCode.PartialContent &&
                    response.StatusCode != HttpStatusCode.OK)
                {
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                }

                var remoteTotal = ParseTotal(response.Content.Headers.ContentRange);
                var length = response.Content.Headers.ContentLength;
                var total = remoteTotal ?? (length is { } len ? existing + len : state.Expected ?? 0);
                lock (_lock)
                {
                    state.Item.TotalBytes = total > 0 ? total : state.Item.TotalBytes;
                    state.Item.Bytes = existing;
                    state.Item.State = "running";
                    state.Item.Error = null;
                }

                await using (var file = new FileStream(state.Part, existing > 0 ? FileMode.Append : FileMode.Create,
                                 FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true))
                await using (var stream = await response.Content.ReadAsStreamAsync(attempt.Token).ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 16];
                    var bytes = existing;
                    while (true)
                    {
                        if (state.Paused || state.Cancelled) break;
                        var read = await stream.ReadAsync(buffer, attempt.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        await file.WriteAsync(buffer.AsMemory(0, read), attempt.Token).ConfigureAwait(false);
                        bytes += read;

                        var now = DateTime.UtcNow;
                        lock (_lock)
                        {
                            state.Item.Bytes = bytes;
                            if (now - lastAt >= TimeSpan.FromMilliseconds(500))
                            {
                                var mbps = (bytes - lastBytes) / 1_000_000.0 / Math.Max(0.001, (now - lastAt).TotalSeconds);
                                state.Item.Mbps = Math.Round(mbps, 2);
                                lastBytes = bytes;
                                lastAt = now;
                            }
                        }
                    }

                    if (state.Cancelled) return;
                    if (state.Paused) continue;

                    var expectedTotal = state.Item.TotalBytes;
                    if (expectedTotal > 0 && bytes < expectedTotal)
                        throw new IOException($"Incomplete download: got {bytes} of {expectedTotal} bytes.");

                    await file.FlushAsync(attempt.Token).ConfigureAwait(false);
                }

                if (state.Cancelled) return;
                if (state.Paused) continue;

                await CompleteAsync(state).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (state.Cancelled || disposeToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (state.Paused)
            {
                continue;
            }
            catch (Exception ex)
            {
                if (state.Cancelled || disposeToken.IsCancellationRequested) return;
                lock (_lock)
                {
                    state.Item.State = "error";
                    state.Item.Error = ex.Message;
                    state.Item.Mbps = 0;
                }
                _log.Error("backend", $"Download failed for {SafeUrl(state.Url)}: {ex.Message}");
                return;
            }
            finally
            {
                state.CurrentAttempt = null;
            }
        }
        }
        finally
        {
            state.CurrentAttempt = null;
            if (state.Cancelled)
            {
                try { if (File.Exists(state.Part)) File.Delete(state.Part); } catch { }
            }
        }
    }

    private async Task CompleteAsync(DownloadTaskState state)
    {
        if (state.Sha256 is { } expected)
        {
            string actual;
            await using (var stream = File.OpenRead(state.Part))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(false)).ToLowerInvariant();

            if (!string.Equals(actual, expected.Replace(" ", "").ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(state.Part); } catch { }
                lock (_lock)
                {
                    state.Item.State = "error";
                    state.Item.Error = $"sha256 mismatch (expected {expected}, got {actual})";
                    state.Item.Mbps = 0;
                }
                _log.Error("backend", $"Download sha256 mismatch for {state.Dest}.");
                return;
            }
        }

        var length = new FileInfo(state.Part).Length;
        File.Move(state.Part, state.Dest, overwrite: true);
        lock (_lock)
        {
            state.Item.Bytes = length;
            state.Item.TotalBytes = length;
            state.Item.State = "done";
            state.Item.Mbps = 0;
        }
        _log.Info("backend", $"Download complete: {state.Dest} ({length} bytes).");
    }

    private static long? ParseTotal(ContentRangeHeaderValue? range) =>
        range?.To ?? range?.Length;

    /// <summary>Never write signed query strings or credentials into the log ring.</summary>
    private static string SafeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "download";
        return SafeUrl(uri);
    }

    private static string SafeUrl(Uri uri)
    {
        try
        {
            var builder = new UriBuilder(uri) { Query = "", UserName = "", Password = "" };
            return builder.Uri.GetLeftPart(UriPartial.Path);
        }
        catch
        {
            return "download";
        }
    }

    public void Dispose()
    {
        try { _disposeCts.Cancel(); } catch { }
        _http.Dispose();
        _disposeCts.Dispose();
    }

    private sealed class DownloadTaskState
    {
        public string Id { get; set; } = "";
        public string Url { get; set; } = "";
        public string Dest { get; set; } = "";
        public string Part { get; set; } = "";
        public long? Expected { get; set; }
        public string? Sha256 { get; set; }
        public volatile bool Paused;
        public volatile bool Cancelled;
        public CancellationTokenSource? CurrentAttempt { get; set; }
        public DownloadItem Item { get; } = new();

        public DownloadItem Snapshot() => new()
        {
            Id = Id,
            File = Dest,
            Bytes = Item.Bytes,
            TotalBytes = Item.TotalBytes,
            State = Item.State,
            Mbps = Item.Mbps,
            Url = Url,
            Sha256 = Sha256,
            Error = Item.Error,
            CreatedAt = Item.CreatedAt,
        };
    }
}
