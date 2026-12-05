using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using LolikStudio.Infrastructure;
using LolikStudio.Models;

namespace LolikStudio.Services;

/// <summary>Shared model list used by Chats, Models, Lab and Benchmarks.</summary>
public sealed class ModelCatalog : ObservableObject
{
    private readonly ControlApi _api;
    private bool _isLoading;
    private string? _error;
    private DateTime? _lastRefresh;

    public ObservableCollection<ModelDto> Models { get; } = new();

    public event EventHandler? Changed;

    public ModelCatalog(ControlApi api)
    {
        _api = api;
    }

    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }

    public string? Error { get => _error; private set => Set(ref _error, value); }

    public DateTime? LastRefresh { get => _lastRefresh; private set => Set(ref _lastRefresh, value); }

    public ModelDto? Find(string? id) => id == null ? null : Models.FirstOrDefault(m => m.Id == id);

    public bool IsMultimodal(string? id) => Find(id)?.Multimodal == true;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        try
        {
            var resp = await _api.GetAsync<ModelsResponse>("/api/models", ct);
            if (resp?.Models == null)
            {
                Error = _api.IsOnline ? null : L.T("backend_offline");
                return;
            }
            var current = Models.Select(m => m.Id).ToHashSet();
            var incoming = resp.Models.Select(m => m.Id).ToHashSet();

            Models.Clear();
            foreach (var model in resp.Models.OrderBy(m => m.Name)) Models.Add(model);

            Error = null;
            LastRefresh = DateTime.Now;
            if (current.Count != incoming.Count || !current.SetEquals(incoming)) Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<bool> LoadAsync(string modelId, string? profileId = null)
    {
        try
        {
            await _api.PostAsync<Dictionary<string, object>>("/api/model/load",
                new LoadModelRequest { ModelId = modelId, ProfileId = profileId });
            return true;
        }
        catch (ControlApiException ex)
        {
            Error = ex.Message;
            return false;
        }
    }

    public async Task<bool> UnloadAsync()
        => await _api.PostAsync("/api/model/unload");

    public async Task<ModelDto?> ImportAsync(string path)
    {
        try
        {
            var model = await _api.PostAsync<ModelDto>("/api/model/import", new ImportModelRequest { Path = path });
            if (model != null)
            {
                await RefreshAsync();
                Changed?.Invoke(this, EventArgs.Empty);
            }
            return model;
        }
        catch (ControlApiException ex)
        {
            Error = ex.Message;
            Log.Warn("Import failed: " + ex.Message);
            return null;
        }
    }
}

public static class HfCatalog
{
    private static List<HfModelEntry>? _entries;

    public static List<HfModelEntry> Load()
    {
        if (_entries != null) return _entries;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("hf-catalog.json", StringComparison.OrdinalIgnoreCase));
            if (name == null) return _entries = new List<HfModelEntry>();
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var file = JsonSerializer.Deserialize<HfCatalogFile>(reader.ReadToEnd(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            _entries = file?.Models ?? new List<HfModelEntry>();
        }
        catch (Exception ex)
        {
            Log.Error("Failed to load HF catalog", ex);
            _entries = new List<HfModelEntry>();
        }
        return _entries;
    }
}
