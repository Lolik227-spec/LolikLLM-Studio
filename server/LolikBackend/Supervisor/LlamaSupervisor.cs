using System.Diagnostics;
using LolikBackend.Contracts;
using LolikBackend.Logging;
using LolikBackend.Storage;

namespace LolikBackend.Supervisor;

public sealed record StartResult(int Pid, int Port, int ContextSize, string ModelPath);

/// <summary>
/// Owns the single llama-server process. All launch/stop operations are serialized;
/// there is never more than one inference process.
/// </summary>
public sealed class LlamaSupervisor : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;
    private readonly RuntimeOptions _runtime;
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly object _sync = new();
    private readonly Queue<string> _tail = new();
    private readonly HttpClient _healthHttp;

    private Process? _process;
    private WindowsJob? _job;
    private CancellationTokenSource? _pumpCts;
    private string _state = "stopped";
    private string? _lastError;
    private int _contextSize;
    private string? _modelPath;
    private string? _modelId;
    private string? _profileId;
    private DateTime _loadedAt;
    private DateTime _lastActivity = DateTime.UtcNow;
    private int _port;
    private bool _disposed;
    private volatile bool _busy;

    public LlamaSupervisor(SettingsStore settings, LogHub log, RuntimeOptions runtime)
    {
        _settings = settings;
        _log = log;
        _runtime = runtime;
        _healthHttp = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(3),
        };
    }

    public string State { get { lock (_sync) return _state; } }
    public string? LastError { get { lock (_sync) return _lastError; } }
    public string? ModelPath { get { lock (_sync) return _modelPath; } }
    public string? ModelId { get { lock (_sync) return _modelId; } }
    public string? ProfileId { get { lock (_sync) return _profileId; } }
    public int Port { get { lock (_sync) return _port; } }
    public int ContextSize { get { lock (_sync) return _contextSize; } }
    public DateTime? LoadedAt { get { lock (_sync) return _loadedAt == default ? null : _loadedAt; } }
    public DateTime LastActivityUtc { get { lock (_sync) return _lastActivity; } }

    public bool IsRunning
    {
        get
        {
            Process? p;
            lock (_sync) p = _process;
            if (p is null) return false;
            try { return !p.HasExited; } catch { return false; }
        }
    }

    public int? Pid
    {
        get
        {
            Process? p;
            lock (_sync) p = _process;
            try { return p is { HasExited: false } ? p.Id : null; } catch { return null; }
        }
    }

    public string BaseUrl => $"http://127.0.0.1:{(Port == 0 ? _settings.Snapshot().LlamaPort : Port)}";

    public string LogTail(int lines = 12)
    {
        lock (_sync)
        {
            return string.Join(Environment.NewLine, _tail.TakeLast(lines));
        }
    }

    public void Touch()
    {
        lock (_sync) _lastActivity = DateTime.UtcNow;
    }

    /// <summary>Marks a long-running harness (AutoTune/Bench) so idle-unload cannot interrupt it.</summary>
    public void SetBusy(bool busy) => _busy = busy;

    public void SetContextSize(int contextSize)
    {
        if (contextSize <= 0) return;
        lock (_sync) _contextSize = contextSize;
    }

    public async Task<StartResult> StartAsync(
        string modelPath,
        ProfileArgs args,
        string? modelId,
        string? profileId,
        CancellationToken ct = default)
    {
        if (_runtime.TestMode)
            throw new InvalidOperationException(
                "Model loading is disabled in test mode (--test-mode). Start the backend without that flag to load a model.");

        await _op.WaitAsync(ct).ConfigureAwait(false);
        var failed = false;
        string? failure = null;
        try
        {
            await StopInternalAsync().ConfigureAwait(false);

            var settings = _settings.Snapshot();
            var exe = settings.LlamaPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                throw new FileNotFoundException(
                    $"llama-server.exe was not found at '{exe}'. Set settings.llamaPath to the built binary.", exe);
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
                throw new FileNotFoundException($"Model file was not found at '{modelPath}'.", modelPath);

            var port = settings.LlamaPort <= 0 ? 8081 : settings.LlamaPort;
            var argv = ProfileArgsBuilder.Build(modelPath, args, port);

            _log.Info("backend", $"Starting llama-server: {ProfileArgsBuilder.FormatForLog(argv)}");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in argv) psi.ArgumentList.Add(arg);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");
            }
            catch (Exception ex)
            {
                process.Dispose();
                throw new InvalidOperationException($"Failed to start llama-server: {ex.Message}", ex);
            }

            var job = new WindowsJob();
            if (!job.Assign(process))
                _log.Warn("backend", "Could not assign llama-server to a Job Object; falling back to Kill(entireProcessTree).");

            var pumpCts = new CancellationTokenSource();
            lock (_sync)
            {
                _process = process;
                _job = job;
                _pumpCts = pumpCts;
                _port = port;
                _modelPath = modelPath;
                _modelId = modelId;
                _profileId = profileId;
                _contextSize = args.ContextSize ?? 0;
                _loadedAt = default;
                _lastError = null;
                _state = "loading";
                _lastActivity = DateTime.UtcNow;
                _tail.Clear();
            }

            process.Exited += (_, _) => OnProcessExited(process);
            _ = Task.Run(() => PumpAsync(process.StandardOutput, pumpCts.Token), CancellationToken.None);
            _ = Task.Run(() => PumpAsync(process.StandardError, pumpCts.Token), CancellationToken.None);

            var timeoutSeconds = Math.Clamp(settings.HealthTimeoutSec, 5, 1800);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

            while (DateTime.UtcNow < deadline)
            {
                linked.Token.ThrowIfCancellationRequested();

                bool exited;
                try { exited = process.HasExited; } catch { exited = true; }
                if (exited)
                {
                    var code = TryExitCode(process);
                    throw new InvalidOperationException(
                        $"llama-server exited during startup (exit code {code}).{Environment.NewLine}{LogTail(16)}");
                }

                if (await ProbeHealthAsync(port, linked.Token).ConfigureAwait(false))
                {
                    lock (_sync)
                    {
                        _state = "ready";
                        _loadedAt = DateTime.UtcNow;
                        _lastActivity = DateTime.UtcNow;
                    }
                    _log.Info("backend", $"llama-server is ready on 127.0.0.1:{port} (pid {process.Id}).");
                    return new StartResult(process.Id, port, ContextSize, modelPath);
                }

                await Task.Delay(400, linked.Token).ConfigureAwait(false);
            }

            throw new TimeoutException(
                $"llama-server did not become healthy within {timeoutSeconds:0}s.{Environment.NewLine}{LogTail(16)}");
        }
        catch (Exception ex)
        {
            failed = true;
            failure = ex.Message;
            _log.Error("backend", ex.Message);
            throw;
        }
        finally
        {
            if (failed)
            {
                try { await StopInternalAsync().ConfigureAwait(false); } catch { }
                lock (_sync)
                {
                    _state = "error";
                    _lastError = failure ?? "Startup failed.";
                }
            }
            _op.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _op.Release();
        }
    }

    public async Task<bool> ProbeHealthAsync(int? port = null, CancellationToken ct = default)
    {
        var p = port ?? Port;
        if (p <= 0) p = _settings.Snapshot().LlamaPort;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{p}/health");
            using var res = await _healthHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task CheckIdleAsync(CancellationToken ct = default)
    {
        var minutes = _settings.Snapshot().IdleUnloadMinutes;
        if (minutes <= 0) return;
        if (_busy) return;
        if (State != "ready") return;

        DateTime last;
        lock (_sync) last = _lastActivity;
        if (DateTime.UtcNow - last < TimeSpan.FromMinutes(minutes)) return;

        _log.Info("backend", $"Idle timeout ({minutes} min) reached; unloading model.");
        try { await StopAsync(ct).ConfigureAwait(false); } catch (Exception ex) { _log.Warn("backend", $"Idle unload failed: {ex.Message}"); }
    }

    private async Task StopInternalAsync()
    {
        Process? process;
        WindowsJob? job;
        CancellationTokenSource? pump;
        lock (_sync)
        {
            process = _process;
            job = _job;
            pump = _pumpCts;
            _process = null;
            _job = null;
            _pumpCts = null;
            _state = "stopped";
            _modelPath = null;
            _modelId = null;
            _profileId = null;
            _contextSize = 0;
            _loadedAt = default;
        }

        try { pump?.Cancel(); } catch { }

        if (process is not null)
        {
            try { job?.Terminate(); } catch { }
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
            }
            finally
            {
                try { process.Dispose(); } catch { }
            }
        }

        try { job?.Dispose(); } catch { }
        try { pump?.Dispose(); } catch { }

        if (process is not null) _log.Info("backend", "llama-server stopped.");
    }

    private void OnProcessExited(Process process)
    {
        int code;
        try { code = process.ExitCode; } catch { code = -1; }
        lock (_sync)
        {
            if (!ReferenceEquals(_process, process)) return;
            if (_state == "stopped") return;
            _state = "error";
            _lastError = $"llama-server exited with code {code}.";
        }
        _log.Error("backend", $"llama-server exited unexpectedly with code {code}.{Environment.NewLine}{LogTail(10)}");
    }

    private async Task PumpAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;

                lock (_sync)
                {
                    _tail.Enqueue(line);
                    while (_tail.Count > 200) _tail.Dequeue();
                }

                var lower = line.ToLowerInvariant();
                var level = lower.Contains("error") || lower.Contains("failed") || lower.Contains("out of memory")
                    ? "error"
                    : "info";
                _log.Publish("llama", level, line);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warn("backend", $"llama log pump ended: {ex.Message}");
        }
        finally
        {
            try { reader.Dispose(); } catch { }
        }
    }

    private static int TryExitCode(Process process)
    {
        try { return process.ExitCode; } catch { return -1; }
    }

    /// <summary>Synchronous safety net used by ApplicationStopping / ProcessExit.</summary>
    public void Shutdown()
    {
        Process? process;
        WindowsJob? job;
        CancellationTokenSource? pump;
        lock (_sync)
        {
            process = _process;
            job = _job;
            pump = _pumpCts;
            _process = null;
            _job = null;
            _pumpCts = null;
            _state = "stopped";
        }

        try { pump?.Cancel(); } catch { }
        try { job?.Terminate(); } catch { }
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch { }
        finally
        {
            try { process?.Dispose(); } catch { }
            try { job?.Dispose(); } catch { }
            try { pump?.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shutdown();
        _healthHttp.Dispose();
        _op.Dispose();
    }
}
