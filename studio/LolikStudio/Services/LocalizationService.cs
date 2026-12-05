using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Markup;
using LolikStudio.Infrastructure;

namespace LolikStudio.Services;

public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    private readonly Dictionary<string, Dictionary<string, string>> _all = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _current = new();
    private string _language = "en";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? LanguageChanged;

    public string Language => _language;

    private LocalizationService() { }

    public void Initialize(string language)
    {
        LoadEmbedded("ru");
        LoadEmbedded("en");
        SetLanguage(language, notify: false);
    }

    private void LoadEmbedded(string lang)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith($"Strings.{lang}.json", StringComparison.OrdinalIgnoreCase));
            if (name == null)
            {
                Log.Warn($"Localization dictionary not found for {lang}");
                return;
            }
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd(),
                new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (dict != null) _all[lang] = dict;
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to load localization '{lang}'", ex);
        }
    }

    public void SetLanguage(string language, bool notify = true)
    {
        var normalized = string.Equals(language, "ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";
        if (!_all.TryGetValue(normalized, out var dict))
            dict = _all.TryGetValue("en", out var en) ? en : new Dictionary<string, string>();

        var changed = !string.Equals(_language, normalized, StringComparison.OrdinalIgnoreCase);
        _language = normalized;
        _current = dict;

        if (!notify) return;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        if (changed) LanguageChanged?.Invoke(this, EventArgs.Empty);
        CultureInfo.DefaultThreadCurrentUICulture = normalized == "ru"
            ? new CultureInfo("ru-RU") : new CultureInfo("en-US");
    }

    public string this[string key]
    {
        get
        {
            if (string.IsNullOrEmpty(key)) return "";
            if (_current.TryGetValue(key, out var value)) return value;
            // Fallback to English so a missing RU string never shows a raw key.
            if (_all.TryGetValue("en", out var en) && en.TryGetValue(key, out var enValue)) return enValue;
            return key;
        }
    }

    public string F(string key, params object?[] args)
    {
        var text = this[key];
        try { return string.Format(CultureInfo.CurrentCulture, text, args); }
        catch (FormatException) { return text; }
    }

    public string Format(string template, params object?[] args)
    {
        try { return string.Format(CultureInfo.CurrentCulture, template, args); }
        catch (FormatException) { return template; }
    }
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }
    public LocExtension(string key) => Key = key;

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationService.Instance,
            Mode = BindingMode.OneWay
        };
        return binding.ProvideValue(serviceProvider);
    }
}

public static class L
{
    public static string T(string key) => LocalizationService.Instance[key];
    public static string F(string key, params object?[] args) => LocalizationService.Instance.F(key, args);
}
