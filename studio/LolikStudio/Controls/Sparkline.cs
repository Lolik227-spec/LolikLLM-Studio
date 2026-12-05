using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;

namespace LolikStudio.Controls;

/// <summary>Lightweight sparkline; no chart library. Null samples are gaps and never rendered as fake values.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IEnumerable), typeof(Sparkline),
        new PropertyMetadata(null, OnValuesChanged));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(Brushes.LimeGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(Sparkline),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    private INotifyCollectionChanged? _observable;

    public IEnumerable? Values
    {
        get => (IEnumerable?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public Sparkline()
    {
        SnapsToDevicePixels = true;
        IsHitTestVisible = false;
        Loaded += (_, _) => Attach(Values);
        Unloaded += (_, _) => Detach();
    }

    private void Attach(IEnumerable? values)
    {
        Detach();
        if (!IsLoaded) return;
        _observable = values as INotifyCollectionChanged;
        if (_observable != null) _observable.CollectionChanged += OnCollectionChanged;
    }

    private void Detach()
    {
        if (_observable == null) return;
        _observable.CollectionChanged -= OnCollectionChanged;
        _observable = null;
    }

    private static void OnValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var spark = (Sparkline)d;
        spark.Attach(e.NewValue as IEnumerable);
        spark.InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        var accent = Accent ?? Brushes.LimeGreen;
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(28, 160, 200, 175)), 1);
        gridPen.Freeze();
        for (int i = 1; i <= 2; i++)
        {
            double y = h * i / 3.0;
            dc.DrawLine(gridPen, new Point(0, y), new Point(w, y));
        }

        var raw = new List<double?>();
        if (Values != null)
        {
            foreach (var item in Values)
            {
                if (item == null) raw.Add(null);
                else if (item is double d) raw.Add(d);
                else if (item is float f) raw.Add(f);
                else if (item is int n) raw.Add(n);
                else if (double.TryParse(item.ToString(), out var p)) raw.Add(p);
                else raw.Add(null);
            }
        }
        if (raw.Count < 2) return;

        var present = raw.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        if (present.Count == 0) return;
        double min = present.Min();
        double max = present.Max();
        if (!double.IsNaN(MaxValue) && MaxValue > 0) max = Math.Max(max, MaxValue);
        if (Math.Abs(max - min) < 1e-9) { max = min + (Math.Abs(min) * 0.1 + 1); }
        double range = max - min;

        double pad = 3;
        double usableH = h - pad * 2;
        double stepX = w / Math.Max(1, raw.Count - 1);

        var points = new List<Point?>();
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i] == null) { points.Add(null); continue; }
            double x = i * stepX;
            double y = pad + usableH - ((raw[i]!.Value - min) / range) * usableH;
            points.Add(new Point(x, y));
        }

        // Area fill (per contiguous segment).
        var fillBrush = new SolidColorBrush(((SolidColorBrush)accent).Color) { Opacity = 0.13 };
        fillBrush.Freeze();
        var fill = new List<Point>();
        foreach (var pt in points)
        {
            if (pt == null)
            {
                DrawArea(dc, fill, h, fillBrush);
                fill.Clear();
                continue;
            }
            fill.Add(pt.Value);
        }
        DrawArea(dc, fill, h, fillBrush);

        var pen = new Pen(accent, 1.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            bool open = false;
            foreach (var pt in points)
            {
                if (pt == null) { open = false; continue; }
                if (!open) { ctx.BeginFigure(pt.Value, false, false); open = true; }
                else ctx.LineTo(pt.Value, true, false);
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);

        var last = points.LastOrDefault(p => p != null);
        if (last != null)
        {
            var dotBrush = accent.Clone();
            dotBrush.Freeze();
            dc.DrawEllipse(dotBrush, null, last.Value, 2.2, 2.2);
        }
    }

    private static void DrawArea(DrawingContext dc, List<Point> pts, double h, Brush brush)
    {
        if (pts.Count < 2) return;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, h), true, true);
            ctx.LineTo(pts[0], true, false);
            for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], true, false);
            ctx.LineTo(new Point(pts[^1].X, h), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }
}
