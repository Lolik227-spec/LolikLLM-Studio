using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LolikBackend.Metrics;

public sealed class GpuStatus
{
    public string? Name { get; set; }
    public string? Driver { get; set; }
    public long? VramTotalMb { get; set; }
    public long? VramUsedMb { get; set; }
    public long? VramFreeMb { get; set; }
    public long? SharedMb { get; set; }
    public double? TempC { get; set; }
    public double? UtilPct { get; set; }
    public string? CudaVersion { get; set; }
    public Dictionary<int, long> ProcessUsedMb { get; set; } = new();

    public bool Available => VramTotalMb is > 0;
}

/// <summary>
/// Samples NVIDIA telemetry through nvidia-smi. No NVML bindings and no NuGet packages:
/// one GPU query plus one compute-process query per sample. Missing data stays null.
/// </summary>
public sealed class GpuSampler
{
    private static readonly Regex CudaRegex = new(@"CUDA Version:\s*([0-9.]+)", RegexOptions.Compiled);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RuntimeOptions _runtime;
    private (DateTime At, GpuStatus Status) _static = (DateTime.MinValue, new GpuStatus());

    public GpuSampler(RuntimeOptions runtime)
    {
        _runtime = runtime;
    }

    public async Task<GpuStatus> QueryAsync(CancellationToken ct = default)
    {
        var status = new GpuStatus();

        // Test mode must not touch the GPU (or even spawn nvidia-smi): every metric stays null.
        if (_runtime.TestMode) return status;

        var gpu = await RunAsync(
            "nvidia-smi",
            "--query-gpu=name,driver_version,memory.total,memory.used,memory.free,temperature.gpu,utilization.gpu --format=csv,noheader,nounits",
            ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(gpu))
        {
            status.CudaVersion = await GetCudaVersionAsync(ct).ConfigureAwait(false);
            return status;
        }

        var line = gpu.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null) return status;

        var parts = SplitCsv(line);
        if (parts.Count < 7) return status;

        status.Name = Clean(parts[0]);
        status.Driver = Clean(parts[1]);
        status.VramTotalMb = ParseLong(parts[2]);
        status.VramUsedMb = ParseLong(parts[3]);
        status.VramFreeMb = ParseLong(parts[4]);
        status.TempC = ParseDouble(parts[5]);
        status.UtilPct = ParseDouble(parts[6]);
        status.CudaVersion = await GetCudaVersionAsync(ct).ConfigureAwait(false);

        var processes = await RunAsync(
            "nvidia-smi",
            "--query-compute-apps=pid,used_memory --format=csv,noheader,nounits",
            ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(processes))
        {
            foreach (var row in processes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cols = SplitCsv(row);
                if (cols.Count < 2) continue;
                if (int.TryParse(Clean(cols[0]), out var pid) && long.TryParse(Clean(cols[1]), out var used))
                    status.ProcessUsedMb[pid] = used;
            }
        }

        return status;
    }

    public async Task<GpuStatus> GetStaticAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow - _static.At < TimeSpan.FromMinutes(1) && _static.Status.Available)
                return _static.Status;
            var fresh = await QueryAsync(ct).ConfigureAwait(false);
            _static = (DateTime.UtcNow, fresh);
            return fresh;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> GetCudaVersionAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _static.At < TimeSpan.FromMinutes(1) && _static.Status.CudaVersion is not null)
            return _static.Status.CudaVersion;

        var banner = await RunAsync("nvidia-smi", null, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(banner)) return null;
        var match = CudaRegex.Match(banner);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static async Task<string?> RunAsync(string fileName, string? args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args ?? "",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var output = await outputTask.ConfigureAwait(false);
                _ = await errorTask.ConfigureAwait(false);
                return process.ExitCode == 0 ? output : null;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { }
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static List<string> SplitCsv(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') quoted = !quoted;
            else if (ch == ',' && !quoted)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else current.Append(ch);
        }
        result.Add(current.ToString());
        return result;
    }

    private static string Clean(string value) => value.Trim().Trim('"');

    private static long? ParseLong(string value) =>
        long.TryParse(Clean(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;

    private static double? ParseDouble(string value) =>
        double.TryParse(Clean(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) ? v : null;
}
