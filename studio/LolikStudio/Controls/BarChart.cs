using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using LolikStudio.Services;

namespace LolikStudio.Controls;

public sealed class ChartBar
{
    public string Label { get; init; } = "";
    public string ValueLabel { get; init; } = "";
    public double Value { get; init; }
}

/// <summary>Minimal horizontal bar chart used by Benchmarks. Custom-drawn, no library.</summary>
public sealed class BarChart : FrameworkElement
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(BarChart),
        new PropertyMetadata(null, OnItemsChanged));

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(BarChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(
        nameof(BarBrush), typeof(Brush), typeof(BarChart),
        new FrameworkPropertyMetadata(Brushes.MediumSeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    private INotifyCollectionChanged? _observable;
    private const double RowHeight = 30;

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public Brush BarBrush
    {
        get => (Brush)GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    public BarChart()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) => Attach(ItemsSource);
        Unloaded += (_, _) => Detach();
    }

    private void Attach(IEnumerable? source)
    {
        Detach();
        if (!IsLoaded) return;
        _observable = source as INotifyCollectionChanged;
        if (_observable != null) _observable.CollectionChanged += OnCollectionChanged;
    }

    private void Detach()
    {
        if (_observable == null) return;
        _observable.CollectionChanged -= OnCollectionChanged;
        _observable = null;
    }

    private static void OnItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (BarChart)d;
        chart.Attach(e.NewValue as IEnumerable);
        chart.InvalidateMeasure();
        chart.InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Items?.Count ?? 0;
        return new Size(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width,
                        Math.Max(40, count * RowHeight + 8));
    }

    private List<ChartBar> Items
    {
        get
        {
            var list = new List<ChartBar>();
            if (ItemsSource == null) return list;
            foreach (var item in ItemsSource)
                if (item is ChartBar bar) list.Add(bar);
            return list;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var bars = Items;
        if (bars.Count == 0)
        {
            var empty = new FormattedText("n/a", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, UiTheme.Get("Brush.TextDim", "#8FA39A"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(empty, new Point(0, 4));
            return;
        }

        double max = bars.Max(b => b.Value);
        if (!double.IsNaN(MaxValue) && MaxValue > 0) max = Math.Max(max, MaxValue);
        if (max <= 0) max = 1;

        double w = ActualWidth;
        double labelWidth = 150;
        double barMax = Math.Max(40, w - labelWidth - 88);
        var dim = UiTheme.Get("Brush.TextDim", "#8FA39A");
        var text = UiTheme.Get("Brush.Text", "#E6F0E9");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var labelFace = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var valueFace = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        for (int i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            double y = i * RowHeight + 4;
            var label = new FormattedText(bar.Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                labelFace, 12, dim, dpi) { MaxTextWidth = labelWidth - 8, Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(label, new Point(0, y + 5));

            double barH = 15;
            double barY = y + 1;
            var trackBrush = new SolidColorBrush(Color.FromArgb(28, 140, 180, 160));
            trackBrush.Freeze();
            dc.DrawRoundedRectangle(trackBrush, null, new Rect(labelWidth, barY, barMax, barH), 4, 4);

            double ratio = Math.Clamp(bar.Value / max, 0, 1);
            if (ratio > 0.005)
            {
                var brush = BarBrush ?? Brushes.MediumSeaGreen;
                dc.DrawRoundedRectangle(brush, null, new Rect(labelWidth, barY, Math.Max(3, barMax * ratio), barH), 4, 4);
            }

            var value = new FormattedText(bar.ValueLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                valueFace, 12, text, dpi);
            dc.DrawText(value, new Point(labelWidth + barMax + 10, y + 5));
        }
    }
}
