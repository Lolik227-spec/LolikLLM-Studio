using System.Text.RegularExpressions;
using LolikBackend.Contracts;
using LolikBackend.Gguf;

namespace LolikBackend.Storage;

public sealed class ModelCatalog
{
    private static readonly Regex QuantPattern = new(
        @"(?<q>IQ\d_[A-Z0-9_]+|Q\d_K_[SML]|Q\d_K|Q\d_\d|Q\d|MXFP4|BF16|F16|F32|Q8_0|Q6_K|Q5_K_[SM])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly object _lock = new();
    private readonly SettingsStore _settings;
    private List<ModelInfo> _models;

    public ModelCatalog(SettingsStore settings)
    {
        _settings = settings;
        AppPaths.EnsureCreated();
        _models = JsonIo.Load(AppPaths.ModelsFile, () => new List<ModelInfo>());
    }

    public IReadOnlyList<ModelInfo> Models
    {
        get { lock (_lock) return _models.Select(JsonSerializerClone.Clone).ToList(); }
    }

    public ModelInfo? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_lock)
        {
            var found = _models.FirstOrDefault(m =>
                string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Path, id, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : JsonSerializerClone.Clone(found);
        }
    }

    public ModelInfo? FirstDownloaded()
    {
        lock (_lock)
        {
            var found = _models.FirstOrDefault(m => m.Downloaded && File.Exists(m.Path));
            return found is null ? null : JsonSerializerClone.Clone(found);
        }
    }

    public IReadOnlyList<ModelInfo> Scan()
    {
        var dir = _settings.Snapshot().ModelDir;
        var found = new List<ModelInfo>();
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.gguf", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                });
            }
            catch
            {
                files = Array.Empty<string>();
            }

            Dictionary<string, ModelInfo> existing;
            lock (_lock)
            {
                existing = new Dictionary<string, ModelInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var model in _models)
                    existing.TryAdd(model.Path, model);
            }

            foreach (var path in files)
            {
                try
                {
                    existing.TryGetValue(path, out var previous);
                    found.Add(BuildModel(path, previous));
                }
                catch
                {
                    // A single unreadable GGUF must not abort the scan.
                }
            }
        }

        found = found
            .GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Guarantee unique ids.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in found)
        {
            var candidate = model.Id;
            var i = 2;
            while (!used.Add(candidate)) candidate = $"{model.Id}-{i++}";
            model.Id = candidate;
        }

        lock (_lock)
        {
            _models = found;
            JsonIo.Save(AppPaths.ModelsFile, _models);
        }

        return found.Select(JsonSerializerClone.Clone).ToList();
    }

    public ModelInfo Import(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.");
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("GGUF file not found.", full);
        if (!full.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .gguf files can be imported.");

        lock (_lock)
        {
            var previous = _models.FirstOrDefault(m => string.Equals(m.Path, full, StringComparison.OrdinalIgnoreCase));
            var model = BuildModel(full, previous);
            var used = new HashSet<string>(
                _models.Where(m => !string.Equals(m.Path, full, StringComparison.OrdinalIgnoreCase)).Select(m => m.Id),
                StringComparer.OrdinalIgnoreCase);
            var candidate = model.Id;
            var i = 2;
            while (used.Contains(candidate)) candidate = $"{model.Id}-{i++}";
            model.Id = candidate;

            var index = _models.FindIndex(m => string.Equals(m.Path, full, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) _models[index] = model;
            else _models.Add(model);

            _models = _models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
            JsonIo.Save(AppPaths.ModelsFile, _models);
            return JsonSerializerClone.Clone(model);
        }
    }

    private static ModelInfo BuildModel(string path, ModelInfo? previous)
    {
        var file = new FileInfo(path);
        var info = GgufReader.Read(path);
        var fileName = Path.GetFileNameWithoutExtension(path);
        var quant = DetectQuant(fileName) ?? DetectQuant(info.Metadata.TryGetValue("general.file_type", out var ft) ? ft?.ToString() : null);

        var idBase = fileName;
        if (quant is not null)
        {
            idBase = Regex.Replace(idBase, Regex.Escape(quant), "", RegexOptions.IgnoreCase).Trim('-', '_', '.', ' ');
        }

        var slug = Slug.From(idBase);
        if (quant is not null) slug = $"{slug}-{Slug.From(quant).Replace("-", "")}";

        var display = info.Name;
        if (string.IsNullOrWhiteSpace(display))
        {
            display = idBase.Replace('_', ' ').Trim();
            if (string.IsNullOrWhiteSpace(display)) display = fileName;
        }

        return new ModelInfo
        {
            Id = slug,
            Name = display!,
            Path = path,
            SizeBytes = file.Length,
            Quant = quant,
            Arch = info.Architecture,
            ContextLength = info.ContextLength,
            Multimodal = info.Multimodal
                           || Path.GetFileName(path).Contains("mmproj", StringComparison.OrdinalIgnoreCase),
            Downloaded = true,
            Sha256 = previous?.Sha256,
            License = info.License ?? previous?.License,
            Source = previous?.Source,
            BlockCount = info.BlockCount?.ToString(),
            ExpertCount = info.ExpertCount?.ToString(),
            EmbeddingLength = info.EmbeddingLength?.ToString(),
            GeneralName = info.Name,
            ScannedAt = DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    private static string? DetectQuant(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = QuantPattern.Match(text);
        return match.Success ? match.Groups["q"].Value.ToUpperInvariant() : null;
    }
}
