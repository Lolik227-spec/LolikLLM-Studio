using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LolikStudio.ViewModels;

namespace LolikStudio.Views;

public partial class ChatsView : UserControl
{
    private ChatsViewModel? _vm;

    public ChatsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Detach();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Detach();
        _vm = DataContext as ChatsViewModel;
        if (_vm != null) _vm.ScrollToEndRequested += OnScrollToEnd;
    }

    private void Detach()
    {
        if (_vm != null) _vm.ScrollToEndRequested -= OnScrollToEnd;
        _vm = null;
    }

    private void OnScrollToEnd(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { MessageScroll.ScrollToEnd(); }
            catch { }
        }), DispatcherPriority.Background);
    }

    private void Composer_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            if (_vm?.SendCommand.CanExecute(null) == true) _vm.SendCommand.Execute(null);
        }
    }
}
