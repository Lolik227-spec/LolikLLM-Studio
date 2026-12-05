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
        StateChanged += (_, _) => _vm?.SetWindowVisible(WindowState != WindowState.Minimized && IsVisible);
        IsVisibleChanged += (_, _) => _vm?.SetWindowVisible(WindowState != WindowState.Minimized && IsVisible);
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
            // Caption / border / text colors (Windows 11 22000+). Read the neutral design
            // tokens so the title bar matches the window instead of old green-tinted hexes.
            int caption = ToColorRef(ReadBrushColor("Color.Bg", "#0F1512"));
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            int border = ToColorRef(ReadBrushColor("Color.BorderStrong", "#2F4436"));
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            int text = ToColorRef(ReadBrushColor("Color.Text", "#E6F0E9"));
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch (Exception ex)
        {
            Log.Warn("Dark title bar unavailable: " + ex.Message);
        }
    }

    private static Color ReadBrushColor(string key, string fallback)
    {
        if (Application.Current?.TryFindResource(key) is SolidColorBrush { Color: var color }) return color;
        if (Application.Current?.TryFindResource("Brush." + key["Color.".Length..]) is SolidColorBrush { Color: var brushColor })
            return brushColor;
        return (Color)ColorConverter.ConvertFromString(fallback);
    }

    // DWM expects a COLORREF value: 0x00BBGGRR.
    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
}
