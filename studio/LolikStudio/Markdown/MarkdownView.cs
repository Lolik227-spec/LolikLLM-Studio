using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LolikStudio.Services;

namespace LolikStudio.Markdown;

/// <summary>
/// Hosts rendered markdown. While a message is streaming it shows lightweight plain text so long
/// answers do not re-parse and re-highlight the whole document on every delta; the full document
/// is rendered once generation finishes.
/// </summary>
public sealed class MarkdownView : ContentControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", OnMarkdownChanged));

    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(
        nameof(IsStreaming), typeof(bool), typeof(MarkdownView),
        new PropertyMetadata(false, OnIsStreamingChanged));

    private string? _lastLanguage;
    private string? _lastRendered;
    private bool _subscribed;
    private bool _rebuildQueued;

    public MarkdownView()
    {
        IsTabStop = false;
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Loaded += (_, _) => Subscribe();
        Unloaded += (_, _) => Unsubscribe();
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsStreaming
    {
        get => (bool)GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        ScheduleRebuild();
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((MarkdownView)d).ScheduleRebuild();

    private static void OnIsStreamingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (MarkdownView)d;
        view._lastRendered = null;
        view.ScheduleRebuild();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _lastLanguage = null;
        _lastRendered = null;
        ScheduleRebuild();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _lastRendered = null;
        ScheduleRebuild();
    }

    /// <summary>Coalesces bursts of token updates into one rebuild per dispatcher turn.</summary>
    private void ScheduleRebuild()
    {
        if (_rebuildQueued) return;
        _rebuildQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _rebuildQueued = false;
            Rebuild();
        }), DispatcherPriority.Background);
    }

    public void Rebuild()
    {
        var md = Markdown ?? "";
        var language = LocalizationService.Instance.Language;
        if (!IsStreaming && _lastRendered == md && _lastLanguage == language) return;

        _lastRendered = md;
        _lastLanguage = language;

        if (IsStreaming)
        {
            // Reuse the plain-text block: recreating it on every flush forces a full
            // re-measure of the item and the scroll viewer on each streamed delta.
            if (Content is TextBlock live)
            {
                if (!string.Equals(live.Text, md, StringComparison.Ordinal))
                    live.Text = md;
                return;
            }

            Content = new TextBlock
            {
                Text = md,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                LineHeight = 21.5,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                Foreground = UiTheme.Get("Brush.Text", "#E6F0E9")
            };
            return;
        }

        Content = MarkdownRenderer.Render(md);
    }
}
