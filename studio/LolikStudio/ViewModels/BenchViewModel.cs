using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using LolikStudio.Controls;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;
using Microsoft.Win32;

namespace LolikStudio.ViewModels;

public sealed class ProfileSelectionViewModel : ObservableObject
{
    private bool _isSelected = true;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class PromptSetOption : ObservableObject
{
    private string _label = "";
    public string Id { get; init; } = "";
    public string Label { get => _label; set => Set(ref _label, value); }
}

public sealed class BenchResultRowViewModel
{
    public string Profile { get; init; } = "n/a";
    public string PromptSet { get; init; } = "n/a";
    public string Context { get; init; } = "n/a";
    public string DecodeText { get; init; } = "n/a";
    public string PrefillText { get; init; } = "n/a";
    public string TtftText { get; init; } = "n/a";
    public string TokensText { get; init; } = "n/a";
    public string AcceptText { get; init; } = "n/a";
    public double? Decode { get; init; }
    public string RawJson { get; init; } = "";
}

public sealed class BenchRunItemViewModel
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public DateTime? Created { get; init; }
    public JsonElement Raw { get; init; }
}

public sealed class BenchViewModel : ObservableObject, IActivatable, IDisposable, ILocalizablePage
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly DispatcherTimer _pollTimer;
    private ModelDto? _selectedModel;
    private PromptSetOption? _selectedPromptSet;
    private BenchRunItemViewModel? _selectedRun;
    private bool _isBusy;
    private bool _isRunning;
    private string? _status;
    private string _maxTokensText = "128";
    private string _contextTargetsText = "4096";
    private string? _currentRunId;
    private string? _currentCsv;
    private DateTime _runStarted;
    private int _pollCount;

    public ObservableCollection<ProfileSelectionViewModel> ProfileOptions { get; } = new();
    public ObservableCollection<BenchRunItemViewModel> Runs { get; } = new();
    public ObservableCollection<BenchResultRowViewModel> Results { get; } = new();
    public ObservableCollection<ChartBar> Bars { get; } = new();
    public ObservableCollection<PromptSetOption> PromptSets { get; } = new();

    public BenchViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;

        PromptSets.Add(new PromptSetOption { Id = "code", Label = L.T("promptset_code") });
        PromptSets.Add(new PromptSetOption { Id = "dialog", Label = L.T("promptset_dialog") });
        PromptSets.Add(new PromptSetOption { Id = "fix", Label = L.T("promptset_fix") });
        _selectedPromptSet = PromptSets[0];

        RunCommand = new AsyncRelayCommand(RunAsync, () => !IsBusy && !IsRunning);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ExportJsonCommand = new AsyncRelayCommand(() => ExportAsync("json"), () => Results.Count > 0);
        ExportCsvCommand = new AsyncRelayCommand(() => ExportAsync("csv"), () => Results.Count > 0);
        SelectAllProfilesCommand = new RelayCommand(() => { foreach (var p in ProfileOptions) p.IsSelected = true; });
        ClearProfilesCommand = new RelayCommand(() => { foreach (var p in ProfileOptions) p.IsSelected = false; });

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _pollTimer.Tick += async (_, _) => await PollRunAsync();
    }

    public ObservableCollection<ModelDto> Models => _ctx.Models.Models;

    public ModelDto? SelectedModel
    {
        get => _selectedModel;
        set => Set(ref _selectedModel, value);
    }

    public PromptSetOption? SelectedPromptSet
    {
        get => _selectedPromptSet;
        set => Set(ref _selectedPromptSet, value);
    }

    public BenchRunItemViewModel? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (!Set(ref _selectedRun, value)) return;
            if (value != null) _ = LoadRunAsync(value.Id);
        }
    }

    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) RaiseCommands(); } }
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(RunButtonText));
            RaiseCommands();
        }
    }

    public string? Status { get => _status; private set => Set(ref _status, value); }
    public string RunButtonText => IsRunning ? L.T("bench_running") : L.T("bench_run");
    public string MaxTokensText { get => _maxTokensText; set => Set(ref _maxTokensText, value); }
    public string ContextTargetsText { get => _contextTargetsText; set => Set(ref _contextTargetsText, value); }
    public bool HasResults => Results.Count > 0;
    public bool HasRuns => Runs.Count > 0;
    public string ResultsCountText => L.F("results_count", Results.Count);

    public System.Windows.Input.ICommand RunCommand { get; }
    public System.Windows.Input.ICommand RefreshCommand { get; }
    public System.Windows.Input.ICommand ExportJsonCommand { get; }
    public System.Windows.Input.ICommand ExportCsvCommand { get; }
    public System.Windows.Input.ICommand SelectAllProfilesCommand { get; }
    public System.Windows.Input.ICommand ClearProfilesCommand { get; }

    private void RaiseCommands()
    {
        (RunCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ExportJsonCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ExportCsvCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    public async Task OnActivatedAsync()
    {
        if (_ctx.Models.Models.Count == 0) await _ctx.Models.RefreshAsync();
        if (_selectedModel == null) SelectedModel = _ctx.Models.Models.FirstOrDefault();
        if (ProfileOptions.Count == 0) await LoadProfilesAsync();
        if (Runs.Count == 0) await LoadRunsAsync();
    }

    public void OnDeactivated() => _pollTimer.Stop();
    public void Dispose() => _pollTimer.Stop();

    private async Task RefreshAsync()
    {
        await _ctx.Models.RefreshAsync();
        await LoadProfilesAsync();
        await LoadRunsAsync();
    }

    private async Task LoadProfilesAsync()
    {
        var resp = await _api.GetAsync<ProfilesResponse>("/api/profiles");
        var selected = ProfileOptions.Where(p => p.IsSelected).Select(p => p.Id).ToHashSet();
        ProfileOptions.Clear();
        foreach (var p in resp?.Profiles ?? new List<ProfileDto>())
        {
            ProfileOptions.Add(new ProfileSelectionViewModel
            {
                Id = p.Id,
                Name = string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name,
                IsSelected = selected.Count == 0 || selected.Contains(p.Id)
            });
        }
    }

    private async Task LoadRunsAsync()
    {
        var root = await _api.GetAsync<JsonElement>("/api/bench/runs");
        var runs = new List<BenchRunItemViewModel>();
        if (root.ValueKind == JsonValueKind.Array)
            foreach (var item in root.EnumerateArray()) runs.Add(ParseRun(item));
        else if (root.ValueKind == JsonValueKind.Object && TryGet(root, "runs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray()) runs.Add(ParseRun(item));

        Runs.Clear();
        foreach (var run in runs.OrderByDescending(r => r.Created ?? DateTime.MinValue)) Runs.Add(run);
        OnPropertyChanged(nameof(HasRuns));
    }

    private static BenchRunItemViewModel ParseRun(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var stringId = item.GetString() ?? "";
            return new BenchRunItemViewModel { Id = stringId, Label = stringId, Raw = item };
        }
        string id = GetString(item, "runId") ?? GetString(item, "id") ?? "";
        DateTime? created = null;
        if (TryGet(item, "createdAt", out var c) && c.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(c.GetString(), null, DateTimeStyles.RoundtripKind, out var dt)) created = dt;
        var model = GetString(item, "modelId");
        var prompt = GetString(item, "promptSet");
        var label = string.IsNullOrWhiteSpace(id) ? L.T("bench_run_item") : id;
        var parts = new List<string> { label };
        if (!string.IsNullOrWhiteSpace(model)) parts.Add(model!);
        if (!string.IsNullOrWhiteSpace(prompt)) parts.Add(prompt!);
        if (created != null) parts.Add(created.Value.ToLocalTime().ToString("dd.MM HH:mm", CultureInfo.CurrentCulture));
        return new BenchRunItemViewModel { Id = id, Label = string.Join(" · ", parts), Created = created, Raw = item };
    }

    private async Task RunAsync()
    {
        var model = SelectedModel ?? _ctx.Models.Models.FirstOrDefault();
        if (model == null)
        {
            Status = L.T("select_model_first");
            return;
        }
        var profiles = ProfileOptions.Where(p => p.IsSelected).Select(p => p.Id).ToList();
        if (profiles.Count == 0)
        {
            Status = L.T("select_profile_hint");
            return;
        }
        if (!int.TryParse(MaxTokensText.Trim(), out var maxTokens) || maxTokens < 1) maxTokens = 128;

        var contexts = ContextTargetsText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0).Where(v => v > 0).ToList();

        IsBusy = true;
        Status = L.T("bench_starting");
        try
        {
            var resp = await _api.PostAsync<BenchRunResponse>("/api/bench/run", new BenchRunRequest
            {
                ModelId = model.Id,
                Profiles = profiles,
                PromptSet = SelectedPromptSet?.Id ?? "code",
                MaxTokens = maxTokens,
                ContextTargets = contexts
            });
            if (resp == null || string.IsNullOrWhiteSpace(resp.RunId))
            {
                Status = L.T("bench_start_failed");
                return;
            }
            _currentRunId = resp.RunId;
            _currentCsv = null;
            _runStarted = DateTime.UtcNow;
            _pollCount = 0;
            Results.Clear();
            Bars.Clear();
            OnPropertyChanged(nameof(HasResults));
            IsRunning = true;
            Status = L.T("bench_waiting");
            _pollTimer.Start();
            await PollRunAsync();
        }
        catch (ControlApiException ex)
        {
            Status = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool _polling;

    private async Task PollRunAsync()
    {
        if (_polling || string.IsNullOrWhiteSpace(_currentRunId)) return;
        _polling = true;
        try
        {
            _pollCount++;

            var root = await _api.GetAsync<JsonElement>($"/api/bench/runs/{Uri.EscapeDataString(_currentRunId)}");
            if (root.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                var results = ExtractResults(root);
                if (results.Count > 0)
                {
                    ApplyResults(results);
                    _pollTimer.Stop();
                    IsRunning = false;
                    Status = L.T("bench_done");
                    await LoadRunsAsync();
                    return;
                }
            }

            if ((DateTime.UtcNow - _runStarted).TotalMinutes > 12)
            {
                _pollTimer.Stop();
                IsRunning = false;
                Status = L.T("bench_timeout");
                return;
            }

            Status = L.F("bench_in_progress", (int)(DateTime.UtcNow - _runStarted).TotalSeconds);
        }
        finally
        {
            _polling = false;
        }
    }

    private static List<JsonElement> ExtractResults(JsonElement root)
    {
        var list = new List<JsonElement>();
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in root.EnumerateArray()) list.Add(e);
        }
        else if (root.ValueKind == JsonValueKind.Object && TryGet(root, "results", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray()) list.Add(e);
        }
        return list;
    }

    private async Task LoadRunAsync(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return;
        _currentRunId = runId;
        var root = await _api.GetAsync<JsonElement>($"/api/bench/runs/{Uri.EscapeDataString(runId)}");
        if (root.ValueKind == JsonValueKind.Undefined) return;
        _currentCsv = root.ValueKind == JsonValueKind.Object && TryGet(root, "csv", out var csv) && csv.ValueKind == JsonValueKind.String
            ? csv.GetString()
            : null;
        ApplyResults(ExtractResults(root));
        Status = Results.Count > 0 ? null : L.T("no_results_yet");
    }

    private void ApplyResults(List<JsonElement> results)
    {
        Results.Clear();
        Bars.Clear();
        foreach (var e in results)
        {
            var profile = GetString(e, "profileId") ?? GetString(e, "profile") ?? GetString(e, "name") ?? "n/a";
            var prompt = GetString(e, "promptSet") ?? GetString(e, "prompt") ?? "n/a";
            var ctx = GetDouble(e, "contextSize") ?? GetDouble(e, "ctx") ?? GetDouble(e, "context");
            var decode = GetDouble(e, "decodeTps") ?? GetDouble(e, "decode_tps") ?? GetDouble(e, "tps");
            var prefill = GetDouble(e, "prefillTps") ?? GetDouble(e, "prefill_tps");
            var ttft = GetDouble(e, "ttftMs") ?? GetDouble(e, "ttft_ms");
            var tokens = GetDouble(e, "tokens") ?? GetDouble(e, "completionTokens") ?? GetDouble(e, "predictedN");
            var accept = GetDouble(e, "acceptRate") ?? GetDouble(e, "accept_rate");

            Results.Add(new BenchResultRowViewModel
            {
                Profile = profile ?? "n/a",
                PromptSet = prompt ?? "n/a",
                Context = ctx is null ? "n/a" : ctx.Value.ToString("N0", CultureInfo.CurrentCulture),
                DecodeText = Fmt.Tps(decode),
                PrefillText = Fmt.Tps(prefill),
                TtftText = ttft is null ? "n/a" : ttft.Value.ToString("0", CultureInfo.CurrentCulture) + " ms",
                TokensText = tokens is null ? "n/a" : tokens.Value.ToString("N0", CultureInfo.CurrentCulture),
                AcceptText = accept is null ? "n/a" : accept.Value.ToString("P0", CultureInfo.CurrentCulture),
                Decode = decode,
                RawJson = e.GetRawText()
            });
            if (decode != null)
            {
                Bars.Add(new ChartBar
                {
                    Label = (profile ?? "n/a") + (ctx != null ? $" · {ctx:0}" : ""),
                    Value = decode.Value,
                    ValueLabel = decode.Value.ToString("0.0", CultureInfo.CurrentCulture) + " t/s"
                });
            }
        }
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultsCountText));
        RaiseCommands();
    }

    private async Task ExportAsync(string format)
    {
        if (Results.Count == 0) return;
        var dlg = new SaveFileDialog
        {
            Title = format == "csv" ? L.T("export_csv") : L.T("export_json"),
            Filter = format == "csv" ? "CSV|*.csv" : "JSON|*.json",
            FileName = $"benchmark-{(string.IsNullOrWhiteSpace(_currentRunId) ? DateTime.Now.ToString("yyyyMMdd-HHmm") : _currentRunId)}.{format}"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            if (format == "csv")
            {
                var csv = !string.IsNullOrWhiteSpace(_currentCsv) ? _currentCsv! : BuildCsv();
                await File.WriteAllTextAsync(dlg.FileName, csv, new UTF8Encoding(true));
            }
            else
            {
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("runId", _currentRunId);
                    writer.WriteString("exportedAt", DateTime.UtcNow.ToString("O"));
                    writer.WriteStartArray("results");
                    foreach (var row in Results)
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(row.RawJson);
                            doc.RootElement.WriteTo(writer);
                        }
                        catch (JsonException) { }
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                await File.WriteAllBytesAsync(dlg.FileName, stream.ToArray());
            }
            Status = L.T("export_done");
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            Log.Error("Bench export failed", ex);
        }
    }

    private string BuildCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("profile,promptSet,context,decodeTps,prefillTps,ttftMs,tokens,acceptRate");
        foreach (var r in Results)
        {
            sb.Append(Csv(r.Profile)).Append(',')
              .Append(Csv(r.PromptSet)).Append(',')
              .Append(Csv(r.Context)).Append(',')
              .Append(Csv(r.DecodeText)).Append(',')
              .Append(Csv(r.PrefillText)).Append(',')
              .Append(Csv(r.TtftText)).Append(',')
              .Append(Csv(r.TokensText)).Append(',')
              .Append(Csv(r.AcceptText)).AppendLine();
        }
        return sb.ToString();
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private static bool TryGet(JsonElement e, string name, out JsonElement value)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in e.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? GetString(JsonElement e, string name)
        => TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement e, string name)
    {
        if (!TryGet(e, name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(ResultsCountText));
        foreach (var p in PromptSets) p.Label = p.Id switch
        {
            "code" => L.T("promptset_code"),
            "dialog" => L.T("promptset_dialog"),
            _ => L.T("promptset_fix")
        };
    }
}
