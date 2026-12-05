using System.Windows;
using LolikStudio.Services;

namespace LolikStudio;

/// <summary>
/// Design-system bootstrap.
///
/// <para><see cref="ThemeService"/> (Services, owned by another engineer) still writes the
/// legacy green palette into <see cref="Application.Resources"/> at startup and on every
/// theme switch. The graphite palette is the single source of truth in
/// <c>Themes/Design.xaml</c>, so after the service runs we re-publish the original token
/// values from that dictionary. Only <c>Color.*</c> / <c>Brush.*</c> keys are restored;
/// every style and every non-palette token is untouched.</para>
///
/// <para>Wired from <c>App.xaml</c> via <c>Startup="OnDesignStartup"</c>. Once the palette
/// config is moved out of ThemeService this shim can be deleted.</para>
/// </summary>
public static class DesignTheme
{
    private const string DesignUri = "pack://application:,,,/LolikStudio;component/Themes/Design.xaml";

    private static bool _attached;

    public static void Attach()
    {
        if (_attached) return;
        _attached = true;

        ThemeService.ThemeChanged += (_, _) => Reapply();
        Reapply();
    }

    /// <summary>Publishes the Design.xaml palette colours/brushes over any palette a service wrote.</summary>
    public static void Reapply()
    {
        var app = Application.Current;
        if (app == null) return;

        try
        {
            var design = new ResourceDictionary { Source = new Uri(DesignUri, UriKind.Absolute) };
            var target = app.Resources;

            foreach (var key in design.Keys)
            {
                if (key is not string name) continue;
                if (!name.StartsWith("Color.", StringComparison.Ordinal) &&
                    !name.StartsWith("Brush.", StringComparison.Ordinal))
                {
                    continue;
                }

                target[key] = design[key];
            }
        }
        catch (Exception ex)
        {
            Infrastructure.Log.Error("Design palette could not be re-applied", ex);
        }
    }
}

public partial class App
{
    private void OnDesignStartup(object sender, StartupEventArgs e) => DesignTheme.Attach();
}
