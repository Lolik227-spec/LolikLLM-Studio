using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Media;
using LolikStudio.Infrastructure;
using LolikStudio.ViewModels;

namespace LolikStudio;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        DataContextChanged += OnDataContextChanged;
        Closed += (_, _) => Detach();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Detach();
        _vm = DataContext as MainViewModel;
        if (_vm != null) _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.CurrentPage)) return;
        PageHost.BeginAnimation(OpacityProperty, null);
        PageHost.Opacity = 0;
        var animation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        PageHost.BeginAnimation(OpacityProperty, animation);
    }

    private void Detach()
    {
        if (_vm != null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = null;
    }

    // Windows 11 dark title bar. Failures on older builds are harmless.
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int enabled = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
            // Caption / border / text colors (Windows 11 22000+).
            int caption = unchecked((int)0x00121813); // COLORREF BGR
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            int border = unchecked((int)0x00293223);
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            int text = unchecked((int)0x00E9F0E6);
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch (Exception ex)
        {
            Log.Warn("Dark title bar unavailable: " + ex.Message);
        }
    }
}
