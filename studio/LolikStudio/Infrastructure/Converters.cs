using System.Globalization;
using System.Windows;
using System.Windows.Data;
using LolikStudio.Services;

namespace LolikStudio.Infrastructure;

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool invert = parameter as string == "invert";
        bool visible = value != null && !(value is string s && string.IsNullOrWhiteSpace(s));
        if (invert) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool invert = parameter as string == "invert";
        int count = value is int i ? i : 0;
        bool visible = count > 0;
        if (invert) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class BoolToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool ok = value is bool b && b;
        var key = ok ? "Brush.Ok" : "Brush.Danger";
        return Application.Current?.TryFindResource(key) ?? System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class MultiplyConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double d = value is double dv ? dv : value is int iv ? iv : 0;
        double factor = double.TryParse(parameter?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 1;
        return d * factor;
    }

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public static class Fmt
{
    public static string Size(long? bytes)
    {
        if (bytes is null or <= 0) return "n/a";
        double b = bytes.Value;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int u = 0;
        while (b >= 1024 && u < units.Length - 1) { b /= 1024; u++; }
        return u >= 3 ? $"{b:0.00} {units[u]}" : $"{b:0.0} {units[u]}";
    }

    public static string Mb(double? mb)
    {
        if (mb is null) return "n/a";
        if (mb.Value >= 1024) return $"{mb.Value / 1024.0:0.0} GB";
        return $"{mb.Value:0} MB";
    }

    public static string Num(double? value, int digits = 1)
        => value is null ? "n/a" : value.Value.ToString("F" + digits, CultureInfo.CurrentCulture);

    public static string Int(long? value)
        => value is null ? "n/a" : value.Value.ToString("N0", CultureInfo.CurrentCulture);

    public static string Pct(double? value, int digits = 0)
        => value is null ? "n/a" : value.Value.ToString("F" + digits, CultureInfo.CurrentCulture) + "%";

    public static string Tps(double? value)
        => value is null ? "n/a" : value.Value.ToString("0.0", CultureInfo.CurrentCulture) + " t/s";

    public static string Tokens(int? value)
        => value is null ? "n/a" : value.Value.ToString("N0", CultureInfo.CurrentCulture) + " tok";

    public static string Speed(double? value)
        => value is null ? "n/a" : value.Value.ToString("0.00", CultureInfo.CurrentCulture) + " MB/s";

    public static string Ago(DateTime? utc)
    {
        if (utc is null) return "";
        var local = utc.Value.Kind == DateTimeKind.Utc ? utc.Value.ToLocalTime() : utc.Value;
        var delta = DateTime.Now - local;
        if (delta.TotalMinutes < 1) return L.T("time_now");
        if (delta.TotalHours < 1) return L.F("time_min_ago", (int)delta.TotalMinutes);
        if (delta.TotalDays < 1) return L.F("time_hour_ago", (int)delta.TotalHours);
        if (delta.TotalDays < 7) return L.F("time_day_ago", (int)delta.TotalDays);
        return local.ToString("d MMM", CultureInfo.CurrentCulture);
    }

    public static string Date(DateTime? utc)
    {
        if (utc is null) return "n/a";
        var local = utc.Value.Kind == DateTimeKind.Utc ? utc.Value.ToLocalTime() : utc.Value;
        return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    }
}
