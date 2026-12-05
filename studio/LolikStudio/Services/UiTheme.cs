using System.Windows;
using System.Windows.Media;

namespace LolikStudio.Services;

public static class UiTheme
{
    public static Brush Get(string key, string fallback)
    {
        var brush = Application.Current?.TryFindResource(key) as Brush;
        if (brush != null) return brush;
        var color = (Color)ColorConverter.ConvertFromString(fallback);
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    public static Color GetColor(string key, string fallback)
    {
        var brush = Application.Current?.TryFindResource(key) as SolidColorBrush;
        if (brush != null) return brush.Color;
        return (Color)ColorConverter.ConvertFromString(fallback);
    }

    public static double GetDouble(string key, double fallback)
        => Application.Current?.TryFindResource(key) is double d ? d : fallback;
}
