using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LolikStudio.Infrastructure;

namespace LolikStudio.Services;

public static class DialogService
{
    public static string? Prompt(string title, string label, string initialValue = "")
    {
        var window = CreateWindow(title, 460, 200);
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };

        root.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = UiTheme.Get("Brush.TextDim", "#8FA39A"),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap
        });

        var box = new TextBox { Text = initialValue, FontSize = 14, Padding = new Thickness(10, 8, 10, 8) };
        box.SetResourceReference(FrameworkElement.StyleProperty, "InputBox");
        root.Children.Add(box);

        string? result = null;
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var cancel = new Button { Content = L.T("cancel"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 90 };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        cancel.Click += (_, _) => window.Close();

        var ok = new Button { Content = L.T("save"), MinWidth = 90, IsDefault = true };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "AccentButton");
        ok.Click += (_, _) => { result = box.Text.Trim(); window.DialogResult = true; };

        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        root.Children.Add(buttons);

        window.Content = root;
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog() == true ? result : null;
    }

    public static bool Confirm(string title, string message, bool danger = false)
    {
        var window = CreateWindow(title, 440, 190);
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };
        root.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = UiTheme.Get("Brush.Text", "#E6F0E9"),
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        var cancel = new Button { Content = L.T("cancel"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 90, IsCancel = true };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        cancel.Click += (_, _) => window.Close();

        var ok = new Button { Content = L.T("confirm"), MinWidth = 90, IsDefault = true };
        ok.SetResourceReference(FrameworkElement.StyleProperty, danger ? "DangerButton" : "AccentButton");
        ok.Click += (_, _) => window.DialogResult = true;

        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        root.Children.Add(buttons);
        window.Content = root;
        return window.ShowDialog() == true;
    }

    public static void Info(string title, string message)
    {
        var window = CreateWindow(title, 440, 180);
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };
        root.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = UiTheme.Get("Brush.Text", "#E6F0E9"),
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        });
        var ok = new Button
        {
            Content = L.T("ok"),
            MinWidth = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0),
            IsDefault = true
        };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "AccentButton");
        ok.Click += (_, _) => window.Close();
        root.Children.Add(ok);
        window.Content = root;
        window.ShowDialog();
    }

    private static Window CreateWindow(string title, double width, double height)
    {
        var window = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Owner = Application.Current.MainWindow,
            Background = UiTheme.Get("Brush.BgPanel", "#121B16"),
            WindowStyle = WindowStyle.ToolWindow
        };
        return window;
    }
}
