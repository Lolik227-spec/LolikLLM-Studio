using System.Windows;
using System.Windows.Controls;
using LolikStudio.Services;

namespace LolikStudio.Markdown;

/// <summary>Hosts rendered markdown; rebuilds only when the text actually changes.</summary>
public sealed class MarkdownView : ContentControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", OnMarkdownChanged));

    private string? _lastLanguage;

    public MarkdownView()
    {
        IsTabStop = false;
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        Loaded += (_, _) => Rebuild();
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((MarkdownView)d).Rebuild();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _lastLanguage = null;
        Rebuild();
    }

    public void Rebuild()
    {
        var md = Markdown ?? "";
        _lastLanguage = LocalizationService.Instance.Language;
        Content = MarkdownRenderer.Render(md);
    }
}
