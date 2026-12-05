using System.Windows;
using System.Windows.Media;
using LolikStudio.Infrastructure;

namespace LolikStudio.Services;

public static class ThemeService
{
    private static readonly Dictionary<string, string> Dark = new()
    {
        ["Color.Bg"] = "#0F1512",
        ["Color.BgPanel"] = "#121B16",
        ["Color.BgElevated"] = "#18241D",
        ["Color.BgInput"] = "#0C1310",
        ["Color.Border"] = "#233229",
        ["Color.BorderStrong"] = "#2F4436",
        ["Color.Text"] = "#E6F0E9",
        ["Color.TextDim"] = "#8FA39A",
        ["Color.Accent"] = "#3DDC84",
        ["Color.Accent2"] = "#22C55E",
        ["Color.AccentSoft"] = "#1B4A31",
        ["Color.Danger"] = "#EF4444",
        ["Color.DangerSoft"] = "#33EF4444",
        ["Color.Warn"] = "#F59E0B",
        ["Color.Ok"] = "#3DDC84",
        ["Color.CodeBg"] = "#0B110E",
        ["Color.CodeHeaderBg"] = "#101A14",
        ["Color.InlineCodeBg"] = "#1B2A22",
        ["Color.QuoteBg"] = "#13201A",
        ["Color.TableAlt"] = "#121B16",
        ["Color.CodeKeyword"] = "#C792EA",
        ["Color.CodeString"] = "#9ECE6A",
        ["Color.CodeComment"] = "#6C7F74",
        ["Color.CodeNumber"] = "#F0A868",
        ["Color.CodeText"] = "#D5E4DA",
        ["Color.Selection"] = "#2A4A38",
        ["Color.Overlay"] = "#CC0B110E"
    };

    private static readonly Dictionary<string, string> Graphite = new(Dark)
    {
        ["Color.Bg"] = "#161B18",
        ["Color.BgPanel"] = "#1B221E",
        ["Color.BgElevated"] = "#222B26",
        ["Color.BgInput"] = "#121815",
        ["Color.Border"] = "#303B34",
        ["Color.BorderStrong"] = "#3E4F44",
        ["Color.Text"] = "#EDF4EF",
        ["Color.TextDim"] = "#9BAAA1",
        ["Color.Accent"] = "#4AE38F",
        ["Color.Accent2"] = "#2EDB77",
        ["Color.AccentSoft"] = "#234C37",
        ["Color.DangerSoft"] = "#40F87171",
        ["Color.CodeBg"] = "#101512",
        ["Color.CodeHeaderBg"] = "#161E19",
        ["Color.InlineCodeBg"] = "#28352D",
        ["Color.QuoteBg"] = "#1B2821",
        ["Color.TableAlt"] = "#1A211D",
        ["Color.Selection"] = "#33543F",
        ["Color.Overlay"] = "#CC101512"
    };

    public static string[] AvailableThemes { get; } = { "dark", "graphite" };

    /// <summary>Raised after the resource brushes were replaced, so custom-drawn content can re-render.</summary>
    public static event EventHandler? ThemeChanged;

    public static void Apply(string theme)
    {
        var palette = string.Equals(theme, "graphite", StringComparison.OrdinalIgnoreCase) ? Graphite : Dark;
        var res = Application.Current?.Resources;
        if (res == null) return;

        foreach (var (key, hex) in palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            res[key] = color;
            var brushKey = "Brush." + key["Color.".Length..];
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            res[brushKey] = brush;
        }
        Log.Info($"Theme applied: {(palette == Graphite ? "graphite" : "dark")}");
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
