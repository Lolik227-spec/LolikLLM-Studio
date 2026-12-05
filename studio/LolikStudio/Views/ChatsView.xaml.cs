using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LolikStudio.ViewModels;

namespace LolikStudio.Views;

public partial class ChatsView : UserControl
{
    private ChatsViewModel? _vm;
    private ScrollViewer? _scroll;
    private bool _pinnedToBottom = true;

    public ChatsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        MessageList.Loaded += (_, _) => HookScrollViewer();
    }

    private void Attach()
    {
        Detach();
        _vm = DataContext as ChatsViewModel;
        if (_vm != null)
        {
            _vm.ScrollToEndRequested += OnScrollToEnd;
            _vm.ScrollToTopRequested += OnScrollToTop;
            _vm.ConversationResetRequested += OnConversationReset;
            _vm.StarterPromptRequested += OnStarterPromptRequested;
        }
        HookScrollViewer();
    }

    private void Detach()
    {
        if (_vm != null)
        {
            _vm.ScrollToEndRequested -= OnScrollToEnd;
            _vm.ScrollToTopRequested -= OnScrollToTop;
            _vm.ConversationResetRequested -= OnConversationReset;
            _vm.StarterPromptRequested -= OnStarterPromptRequested;
        }
        if (_scroll != null) _scroll.ScrollChanged -= OnScrollChanged;
        _scroll = null;
        _vm = null;
    }

    private void HookScrollViewer()
    {
        if (_scroll != null) return;
        _scroll = FindScrollViewer(MessageList);
        if (_scroll == null) return;
        _scroll.ScrollChanged += OnScrollChanged;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null) return found;
        }
        return null;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Pure content growth (streaming) must not change whether the reader is following along.
        if (e.ExtentHeightChange != 0 && e.VerticalChange == 0) return;
        _pinnedToBottom = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 24;
    }

    private void OnScrollToEnd(object? sender, EventArgs e)
    {
        // Only follow the stream when the reader is already at the bottom; never yank the
        // viewport away while they are reading earlier messages.
        if (!_pinnedToBottom) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { _scroll?.ScrollToEnd(); }
            catch { }
        }), DispatcherPriority.Background);
    }

    private void OnScrollToTop(object? sender, EventArgs e)
    {
        // "Full history" in the Context panel: the list is never truncated, so this
        // simply returns the reader to the oldest message.
        _pinnedToBottom = false;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { _scroll?.ScrollToTop(); }
            catch { }
        }), DispatcherPriority.Background);
    }

    private void OnConversationReset(object? sender, EventArgs e)
    {
        _pinnedToBottom = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { _scroll?.ScrollToEnd(); }
            catch { }
        }), DispatcherPriority.Background);
    }

    private void OnStarterPromptRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                Composer.Focus();
                Composer.CaretIndex = Composer.Text.Length;
            }
            catch { }
        }), DispatcherPriority.Background);
    }

    private void Composer_OnKeyDown(object sender, KeyEventArgs e)
    {
        // Enter sends, Shift+Enter inserts a newline (AcceptsReturn handles the newline).
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            if (_vm?.SendCommand.CanExecute(null) == true) _vm.SendCommand.Execute(null);
        }
    }

    private void ComposerDrop_OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void ComposerDrop_OnDrop(object sender, DragEventArgs e)
    {
        if (_vm == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            e.Handled = true;
            await _vm.AttachFilesAsync(paths);
        }
    }
}
