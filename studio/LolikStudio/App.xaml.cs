using System.Windows;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Services;
using LolikStudio.ViewModels;

namespace LolikStudio;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        try
        {
            SettingsService.Instance.Load();
            var settings = SettingsService.Instance.Current;

            LocalizationService.Instance.Initialize(settings.Language);
            ThemeService.Apply(settings.Theme);

            var repository = await ChatRepositoryFactory.CreateAsync();
            var api = ControlApi.Instance;
            var catalog = new ModelCatalog(api);
            var ctx = new LolikStudio.ViewModels.AppContext { Api = api, Chats = repository, Models = catalog };

            _mainViewModel = new MainViewModel(ctx);
            var window = new MainWindow { DataContext = _mainViewModel };
            MainWindow = window;
            window.Show();

            await _mainViewModel.InitializeAsync();
            Log.Info("LolikStudio started");
        }
        catch (Exception ex)
        {
            Log.Error("Fatal startup failure", ex);
            MessageBox.Show(ex.Message, "LolikLLM Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mainViewModel?.Dispose(); }
        catch (Exception ex) { Log.Error("Shutdown cleanup failed", ex); }
        // Only stops a backend this process launched; a user-started backend stays alive.
        BackendLauncher.StopIfOwned();
        base.OnExit(e);
    }
}
