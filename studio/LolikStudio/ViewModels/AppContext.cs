using LolikStudio.Services;

namespace LolikStudio.ViewModels;

public interface IActivatable
{
    Task OnActivatedAsync();
    void OnDeactivated();
}

public interface ILocalizablePage
{
    void RefreshLocalization();
}

public sealed class AppContext
{
    public required ControlApi Api { get; init; }
    public required IChatRepository Chats { get; init; }
    public required ModelCatalog Models { get; init; }
    public SettingsService Settings => SettingsService.Instance;
}
