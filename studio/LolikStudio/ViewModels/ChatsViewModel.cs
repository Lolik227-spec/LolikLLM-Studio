using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;
using Microsoft.Win32;

namespace LolikStudio.ViewModels;

public sealed class AttachmentViewModel
{
    public string Name { get; init; } = "";
    public bool IsImage { get; init; }
    public string? Text { get; init; }
    public string? DataUrl { get; init; }
    public long SizeBytes { get; init; }
    public string Icon => IsImage ? "\uEB9F" : "\uE7C3";
    public string SizeText => Fmt.Size(SizeBytes);

    public AttachmentData ToData() => new()
    {
        Name = Name,
        IsImage = IsImage,
        Text = Text,
        DataUrl = DataUrl,
        SizeBytes = SizeBytes
    };

    public static AttachmentViewModel FromData(AttachmentData data) => new()
    {
        Name = data.Name,
        IsImage = data.IsImage,
        Text = data.Text,
        DataUrl = data.DataUrl,
        SizeBytes = data.SizeBytes
    };
}

public sealed class ChatMessageViewModel : ObservableObject
{
    private string _content = "";
    private string _reasoning = "";
    private bool _isReasoningOpen;
    private bool _isStreaming;
    private int? _tokens;
    private double? _tps;
    private double? _elapsedMs;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ChatId { get; init; } = "";
    public string Role { get; init; } = "user";
    public string? Model { get; init; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public long Seq { get; set; }
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = new();

    public ChatMessageViewModel() { }

    public ChatMessageViewModel(StoredMessage message)
    {
        Id = message.Id;
        ChatId = message.ChatId;
        Role = message.Role;
        Model = message.Model;
        CreatedAt = message.CreatedAt;
        Seq = message.Seq;
        _content = message.Content;
        _reasoning = message.Reasoning;
        _tokens = message.Tokens;
        _tps = message.Tps;
        _elapsedMs = message.ElapsedMs;
        foreach (var a in message.Attachments) Attachments.Add(AttachmentViewModel.FromData(a));
    }

    public string Content
    {
        get => _content;
        set
        {
            if (!Set(ref _content, value)) return;
            OnPropertyChanged(nameof(HasContent));
        }
    }

    public string Reasoning
    {
        get => _reasoning;
        set
        {
            if (!Set(ref _reasoning, value)) return;
            OnPropertyChanged(nameof(HasReasoning));
        }
    }

    public bool IsReasoningOpen { get => _isReasoningOpen; set => Set(ref _isReasoningOpen, value); }
    public bool IsStreaming { get => _isStreaming; set { if (Set(ref _isStreaming, value)) OnPropertyChanged(nameof(ShowCaret)); } }
    public bool ShowCaret => IsStreaming;

    public int? Tokens
    {
        get => _tokens;
        set { if (Set(ref _tokens, value)) { OnPropertyChanged(nameof(MetricsText)); OnPropertyChanged(nameof(HasMetrics)); } }
    }

    public double? Tps
    {
        get => _tps;
        set { if (Set(ref _tps, value)) { OnPropertyChanged(nameof(MetricsText)); OnPropertyChanged(nameof(HasMetrics)); } }
    }

    public double? ElapsedMs
    {
        get => _elapsedMs;
        set { if (Set(ref _elapsedMs, value)) { OnPropertyChanged(nameof(MetricsText)); OnPropertyChanged(nameof(HasMetrics)); } }
    }

    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
    public bool IsSystem => Role == "system";
    public bool IsEditable => IsUser && !IsStreaming;
    public string TimeText => CreatedAt.Kind == DateTimeKind.Utc
        ? CreatedAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture)
        : CreatedAt.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture);
    public bool HasContent => !string.IsNullOrWhiteSpace(_content);
    public bool HasReasoning => !string.IsNullOrWhiteSpace(_reasoning);
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasMetrics => _tokens != null || _tps != null || _elapsedMs != null;

    public string RoleLabel => Role switch
    {
        "user" => L.T("role_user"),
        "assistant" => L.T("role_assistant"),
        _ => L.T("role_system")
    };

    public string MetricsText
    {
        get
        {
            var parts = new List<string>();
            if (_tokens != null) parts.Add(Fmt.Tokens(_tokens));
            if (_tps != null) parts.Add(_tps.Value.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " t/s");
            if (_elapsedMs != null) parts.Add(_elapsedMs.Value >= 1000
                ? (_elapsedMs.Value / 1000.0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " s"
                : _elapsedMs.Value.ToString("0", System.Globalization.CultureInfo.CurrentCulture) + " ms");
            return string.Join("  ·  ", parts);
        }
    }

    public StoredMessage ToStored() => new()
    {
        Id = Id,
        ChatId = ChatId,
        Role = Role,
        Content = Content,
        Reasoning = Reasoning,
        Model = Model,
        CreatedAt = CreatedAt,
        Tokens = Tokens,
        Tps = Tps,
        ElapsedMs = ElapsedMs,
        Seq = Seq,
        Attachments = Attachments.Select(a => a.ToData()).ToList()
    };

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(MetricsText));
    }

    public void NotifyAttachments()
    {
        OnPropertyChanged(nameof(HasAttachments));
    }
}

public sealed class ChatListItemViewModel : ObservableObject
{
    private string _title = "";
    private DateTime _updatedAt;
    private string? _modelId;

    public string Id { get; init; } = "";
    public string Title { get => _title; set { if (Set(ref _title, value)) OnPropertyChanged(nameof(Initial)); } }
    public DateTime UpdatedAt { get => _updatedAt; set { if (Set(ref _updatedAt, value)) OnPropertyChanged(nameof(Subtitle)); } }
    public string? ModelId { get => _modelId; set => Set(ref _modelId, value); }

    public string Subtitle => Fmt.Ago(_updatedAt);
    public string Initial => string.IsNullOrWhiteSpace(_title) ? "?" : _title.Trim()[..1].ToUpperInvariant();

    public ChatListItemViewModel() { }

    public ChatListItemViewModel(ChatSession chat)
    {
        Id = chat.Id;
        _title = chat.Title;
        _updatedAt = chat.UpdatedAt;
        _modelId = chat.ModelId;
    }

    public void Apply(ChatSession chat)
    {
        Title = chat.Title;
        UpdatedAt = chat.UpdatedAt;
        ModelId = chat.ModelId;
    }
}

public sealed class ChatsViewModel : ObservableObject, IActivatable, IDisposable
{
    private readonly AppContext _ctx;
    private readonly ControlApi _api;
    private readonly IChatRepository _repo;

    private ChatSession? _current;
    private ChatListItemViewModel? _selectedChat;
    private string _searchText = "";
    private string _composerText = "";
    private string? _statusMessage;
    private bool _isStreaming;
    private bool _isLoadingChat;
    private ModelDto? _selectedModel;
    private string _systemPrompt = "";
    private double _temperature = 0.7;
    private double _topP = 0.95;
    private int _topK = 40;
    private int _maxTokens = 1024;
    private int _contextSize = 65536;
    private bool _showSettings;
    private ChatMessageViewModel? _editingMessage;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _flushTimer;
    private readonly StringBuilder _contentBuffer = new();
    private readonly StringBuilder _reasoningBuffer = new();
    private ChatMessageViewModel? _streamTarget;
    private readonly Stopwatch _streamWatch = new();
    private int? _usageTokens;
    private double? _usageTps;
    private double? _timingsMs;
    private bool _flushPending;
    private int _loadVersion;
    private bool _reloadingList;

    public ObservableCollection<ChatListItemViewModel> Chats { get; } = new();
    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = new();

    public event EventHandler? ScrollToEndRequested;

    public ChatsViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;
        _repo = ctx.Chats;

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await ReloadChatListAsync();
        };

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += async (_, _) =>
        {
            _saveTimer.Stop();
            await SaveCurrentChatAsync();
        };

        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _flushTimer.Tick += (_, _) => FlushStreamBuffers();

        NewChatCommand = new AsyncRelayCommand(NewChatAsync);
        RenameChatCommand = new AsyncRelayCommand(RenameChatAsync);
        DeleteChatCommand = new AsyncRelayCommand(DeleteChatAsync);
        SendCommand = new AsyncRelayCommand(SendAsync, () => CanSend);
        StopCommand = new RelayCommand(Stop, () => IsStreaming);
        CopyMessageCommand = new RelayCommand(p => CopyMessage(p as ChatMessageViewModel));
        EditMessageCommand = new RelayCommand(p => BeginEdit(p as ChatMessageViewModel));
        DeleteMessageCommand = new AsyncRelayCommand(p => DeleteMessageAsync(p as ChatMessageViewModel));
        RegenerateCommand = new AsyncRelayCommand(p => RegenerateAsync(p as ChatMessageViewModel), _ => !IsStreaming);
        ExportChatCommand = new AsyncRelayCommand(ExportChatAsync, () => _current != null);
        ImportChatCommand = new AsyncRelayCommand(ImportChatAsync);
        AttachTextCommand = new AsyncRelayCommand(AttachTextFilesAsync, () => !IsStreaming);
        AttachImageCommand = new AsyncRelayCommand(AttachImageAsync, () => !IsStreaming && CanAttachImage);
        RemoveAttachmentCommand = new RelayCommand(p =>
        {
            if (p is AttachmentViewModel a) Attachments.Remove(a);
            RaiseComposerState();
        });
        CancelEditCommand = new RelayCommand(() => ClearEditing());
        ToggleSettingsCommand = new RelayCommand(() => ShowSettings = !ShowSettings);
        ClearSearchCommand = new RelayCommand(() => SearchText = "");

        _ctx.Models.Changed += (_, _) => SyncSelectedModel();
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    // ---------------- Properties ----------------

    public ObservableCollection<ModelDto> Models => _ctx.Models.Models;

    public ChatListItemViewModel? SelectedChat
    {
        get => _selectedChat;
        set
        {
            if (!Set(ref _selectedChat, value)) return;
            if (value == null)
            {
                // Clearing the observable list also clears ListBox selection; do not drop the open chat then.
                if (_reloadingList) return;
                _current = null;
                Messages.Clear();
                RaiseConversationState();
                return;
            }
            _ = LoadChatAsync(value.Id);
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!Set(ref _searchText, value)) return;
            _searchTimer.Stop();
            _searchTimer.Start();
            OnPropertyChanged(nameof(HasSearch));
        }
    }

    public bool HasSearch => !string.IsNullOrWhiteSpace(_searchText);

    public string ComposerText
    {
        get => _composerText;
        set
        {
            if (!Set(ref _composerText, value)) return;
            RaiseComposerState();
        }
    }

    public string? StatusMessage { get => _statusMessage; private set => Set(ref _statusMessage, value); }

    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (!Set(ref _isStreaming, value)) return;
            RaiseComposerState();
        }
    }

    public bool IsLoadingChat { get => _isLoadingChat; private set => Set(ref _isLoadingChat, value); }

    public bool HasConversation => _current != null;
    public bool HasNoChats => Chats.Count == 0;
    public bool IsConversationEmpty => Messages.Count == 0;
    public bool HasMessages => Messages.Count > 0;
    public bool ShowEmptyConversation => HasConversation && Messages.Count == 0;
    public bool ShowWelcome => Messages.Count == 0 && _current == null;
    public bool CanAttachImage => _selectedModel?.Multimodal == true;

    public ModelDto? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!Set(ref _selectedModel, value)) return;
            if (_current != null && value != null && _current.ModelId != value.Id)
            {
                _current.ModelId = value.Id;
                OnPropertyChanged(nameof(ModelHint));
                ScheduleSave();
                var item = Chats.FirstOrDefault(c => c.Id == _current.Id);
                item?.Apply(_current);
            }
            OnPropertyChanged(nameof(CanAttachImage));
            OnPropertyChanged(nameof(ModelHint));
            OnPropertyChanged(nameof(ImageAttachTooltip));
            (AttachImageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string ModelHint
    {
        get
        {
            if (_selectedModel == null) return L.T("no_model_selected");
            return _selectedModel.Multimodal ? L.T("model_multimodal") : L.T("model_text_only");
        }
    }

    public string ImageAttachTooltip => CanAttachImage ? L.T("attach_image") : L.T("attach_image_disabled");

    public string SystemPrompt { get => _systemPrompt; set { if (Set(ref _systemPrompt, value)) { if (_current != null) _current.SystemPrompt = value; ScheduleSave(); } } }
    public double Temperature { get => _temperature; set { if (Set(ref _temperature, value)) { if (_current != null) _current.Temperature = value; ScheduleSave(); } } }
    public double TopP { get => _topP; set { if (Set(ref _topP, value)) { if (_current != null) _current.TopP = value; ScheduleSave(); } } }
    public int TopK { get => _topK; set { if (Set(ref _topK, value)) { if (_current != null) _current.TopK = value; ScheduleSave(); } } }
    public int MaxTokens { get => _maxTokens; set { if (Set(ref _maxTokens, value)) { if (_current != null) _current.MaxTokens = value; ScheduleSave(); } } }
    public int ContextSize { get => _contextSize; set { if (Set(ref _contextSize, value)) { if (_current != null) _current.ContextSize = value; ScheduleSave(); } } }

    public bool ShowSettings { get => _showSettings; set => Set(ref _showSettings, value); }

    public ChatMessageViewModel? EditingMessage
    {
        get => _editingMessage;
        private set
        {
            if (!Set(ref _editingMessage, value)) return;
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(SendLabel));
            OnPropertyChanged(nameof(ComposerHint));
            (SendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public bool IsEditing => _editingMessage != null;
    public string SendLabel => IsEditing ? L.T("save_and_resend") : L.T("send");
    public string ComposerHint => IsStreaming ? L.T("composer_streaming") : L.T("composer_hint");
    public bool CanSend => _current != null && !IsStreaming &&
                           (!string.IsNullOrWhiteSpace(_composerText) || Attachments.Count > 0 || IsEditing);

    public string TitleText => _current?.Title ?? L.T("chats");
    public string CurrentSubtitle => _current == null ? "" :
        $"{Fmt.Ago(_current.UpdatedAt)} · {L.T("messages_count")}: {Messages.Count}";
    public string StorageKind => _repo.Kind;

    // ---------------- Commands ----------------

    public System.Windows.Input.ICommand NewChatCommand { get; }
    public System.Windows.Input.ICommand RenameChatCommand { get; }
    public System.Windows.Input.ICommand DeleteChatCommand { get; }
    public System.Windows.Input.ICommand SendCommand { get; }
    public System.Windows.Input.ICommand StopCommand { get; }
    public System.Windows.Input.ICommand CopyMessageCommand { get; }
    public System.Windows.Input.ICommand EditMessageCommand { get; }
    public System.Windows.Input.ICommand DeleteMessageCommand { get; }
    public System.Windows.Input.ICommand RegenerateCommand { get; }
    public System.Windows.Input.ICommand ExportChatCommand { get; }
    public System.Windows.Input.ICommand ImportChatCommand { get; }
    public System.Windows.Input.ICommand AttachTextCommand { get; }
    public System.Windows.Input.ICommand AttachImageCommand { get; }
    public System.Windows.Input.ICommand RemoveAttachmentCommand { get; }
    public System.Windows.Input.ICommand CancelEditCommand { get; }
    public System.Windows.Input.ICommand ToggleSettingsCommand { get; }
    public System.Windows.Input.ICommand ClearSearchCommand { get; }

    // ---------------- Lifecycle ----------------

    public async Task OnActivatedAsync()
    {
        if (Chats.Count == 0) await ReloadChatListAsync();
        if (_current == null)
        {
            // Restore the most recent conversation on startup (list is ordered by updated_at).
            var restore = SelectedChat ?? Chats.FirstOrDefault();
            if (restore != null)
            {
                _selectedChat = restore;
                OnPropertyChanged(nameof(SelectedChat));
                await LoadChatAsync(restore.Id);
            }
        }
    }

    public void OnDeactivated()
    {
        _searchTimer.Stop();
        _saveTimer.Stop();
        _ = SaveCurrentChatAsync();
        Stop();
    }

    public void Dispose()
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _searchTimer.Stop();
        _saveTimer.Stop();
        _flushTimer.Stop();
        Stop();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var m in Messages) m.RefreshLocalization();
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(SendLabel));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ModelHint));
        OnPropertyChanged(nameof(ImageAttachTooltip));
        OnPropertyChanged(nameof(StorageKind));
    }

    public void RefreshLocalization()
    {
        foreach (var m in Messages) m.RefreshLocalization();
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(SendLabel));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ModelHint));
        OnPropertyChanged(nameof(ImageAttachTooltip));
        OnPropertyChanged(nameof(StorageKind));
        OnPropertyChanged(nameof(ShowEmptyConversation));
    }

    // ---------------- Chat list ----------------

    public async Task ReloadChatListAsync()
    {
        try
        {
            var chats = await _repo.GetChatsAsync(SearchText);
            var selectedId = _current?.Id;
            _reloadingList = true;
            try
            {
                Chats.Clear();
                foreach (var chat in chats) Chats.Add(new ChatListItemViewModel(chat));
            }
            finally { _reloadingList = false; }
            OnPropertyChanged(nameof(HasNoChats));

            if (selectedId != null)
            {
                var item = Chats.FirstOrDefault(c => c.Id == selectedId);
                if (item == null)
                {
                    _current = null;
                    Messages.Clear();
                    _selectedChat = null;
                    OnPropertyChanged(nameof(SelectedChat));
                    RaiseConversationState();
                }
                else
                {
                    _selectedChat = item;
                    OnPropertyChanged(nameof(SelectedChat));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Failed to load chats", ex);
            StatusMessage = ex.Message;
        }
    }

    private async Task NewChatAsync()
    {
        var chat = new ChatSession
        {
            Title = L.T("new_chat_title"),
            ModelId = SelectedModel?.Id ?? _ctx.Models.Models.FirstOrDefault()?.Id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Temperature = Temperature,
            TopP = TopP,
            TopK = TopK,
            MaxTokens = MaxTokens,
            ContextSize = ContextSize,
            SystemPrompt = SystemPrompt
        };
        await _repo.UpsertChatAsync(chat);
        await ReloadChatListAsync();
        var item = Chats.FirstOrDefault(c => c.Id == chat.Id);
        if (item != null)
        {
            _selectedChat = item;
            OnPropertyChanged(nameof(SelectedChat));
            await LoadChatAsync(item.Id);
        }
        _searchTimer.Stop();
        SearchText = "";
    }

    private async Task RenameChatAsync()
    {
        if (_current == null) return;
        var name = DialogService.Prompt(L.T("rename_chat"), L.T("chat_name"), _current.Title);
        if (string.IsNullOrWhiteSpace(name)) return;
        _current.Title = name.Trim();
        _current.UpdatedAt = DateTime.UtcNow;
        await _repo.UpsertChatAsync(_current);
        SelectedChat?.Apply(_current);
        OnPropertyChanged(nameof(TitleText));
        await ReloadChatListAsync();
    }

    private async Task DeleteChatAsync()
    {
        if (_current == null) return;
        if (!DialogService.Confirm(L.T("delete_chat"), L.T("delete_chat_confirm"), danger: true)) return;
        Stop();
        await _repo.DeleteChatAsync(_current.Id);
        _current = null;
        _selectedChat = null;
        OnPropertyChanged(nameof(SelectedChat));
        Messages.Clear();
        await ReloadChatListAsync();
        RaiseConversationState();
    }

    public async Task LoadChatAsync(string id)
    {
        var version = ++_loadVersion;
        IsLoadingChat = true;
        try
        {
            var chat = await _repo.GetChatAsync(id);
            if (chat == null || version != _loadVersion) return;
            _current = chat;
            LoadEditors(chat);
            var messages = await _repo.GetMessagesAsync(id);
            if (version != _loadVersion) return;

            Messages.Clear();
            foreach (var m in messages) Messages.Add(new ChatMessageViewModel(m));
            OnPropertyChanged(nameof(TitleText));
            OnPropertyChanged(nameof(CurrentSubtitle));
            RaiseConversationState();
            RequestScrollToEnd();
        }
        catch (Exception ex)
        {
            Log.Error("Failed to load chat", ex);
            StatusMessage = ex.Message;
        }
        finally
        {
            if (version == _loadVersion) IsLoadingChat = false;
        }
    }

    private void LoadEditors(ChatSession chat)
    {
        _systemPrompt = chat.SystemPrompt;
        _temperature = chat.Temperature;
        _topP = chat.TopP;
        _topK = chat.TopK;
        _maxTokens = chat.MaxTokens;
        _contextSize = chat.ContextSize;
        OnPropertyChanged(nameof(SystemPrompt));
        OnPropertyChanged(nameof(Temperature));
        OnPropertyChanged(nameof(TopP));
        OnPropertyChanged(nameof(TopK));
        OnPropertyChanged(nameof(MaxTokens));
        OnPropertyChanged(nameof(ContextSize));
        SyncSelectedModel();
    }

    private void SyncSelectedModel()
    {
        if (_current?.ModelId != null)
        {
            var dto = _ctx.Models.Find(_current.ModelId);
            if (dto != null && !ReferenceEquals(dto, _selectedModel))
            {
                _selectedModel = dto;
                OnPropertyChanged(nameof(SelectedModel));
                OnPropertyChanged(nameof(CanAttachImage));
                OnPropertyChanged(nameof(ModelHint));
                OnPropertyChanged(nameof(ImageAttachTooltip));
            }
        }
        else if (_selectedModel == null && _ctx.Models.Models.Count > 0 && _current != null)
        {
            _selectedModel = _ctx.Models.Models[0];
            _current.ModelId = _selectedModel.Id;
            OnPropertyChanged(nameof(SelectedModel));
        }
    }

    // ---------------- Composer / attachments ----------------

    private void RaiseComposerState()
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentsCount));
        (SendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (AttachImageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    public bool HasAttachments => Attachments.Count > 0;
    public int AttachmentsCount => Attachments.Count;

    private async Task AttachTextFilesAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = L.T("attach_text"),
            Multiselect = true,
            Filter = "Text|*.txt;*.md;*.json;*.csv;*.xml;*.yaml;*.yml;*.log;*.cs;*.cpp;*.c;*.h;*.py;*.js;*.ts;*.toml;*.ini|All files|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var file in dlg.FileNames)
        {
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 4 * 1024 * 1024)
                {
                    StatusMessage = L.F("file_too_large", info.Name);
                    continue;
                }
                var text = await File.ReadAllTextAsync(file);
                Attachments.Add(new AttachmentViewModel
                {
                    Name = info.Name,
                    IsImage = false,
                    Text = text,
                    SizeBytes = info.Length
                });
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
                Log.Warn("Text attach failed: " + ex.Message);
            }
        }
        RaiseComposerState();
    }

    private async Task AttachImageAsync()
    {
        if (!CanAttachImage) return;
        var dlg = new OpenFileDialog
        {
            Title = L.T("attach_image"),
            Multiselect = true,
            Filter = "Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif"
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var file in dlg.FileNames)
        {
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 12 * 1024 * 1024)
                {
                    StatusMessage = L.F("file_too_large", info.Name);
                    continue;
                }
                var bytes = await File.ReadAllBytesAsync(file);
                var mime = Path.GetExtension(file).ToLowerInvariant() switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    ".gif" => "image/gif",
                    _ => "image/bmp"
                };
                Attachments.Add(new AttachmentViewModel
                {
                    Name = info.Name,
                    IsImage = true,
                    DataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}",
                    SizeBytes = info.Length
                });
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
                Log.Warn("Image attach failed: " + ex.Message);
            }
        }
        RaiseComposerState();
    }

    private void ClearEditing()
    {
        EditingMessage = null;
        ComposerText = "";
    }

    // ---------------- Sending / streaming ----------------

    private async Task SendAsync()
    {
        if (!CanSend || _current == null) return;
        var chat = _current;

        if (EditingMessage != null)
        {
            var edited = EditingMessage;
            edited.Content = ComposerText.Trim();
            edited.CreatedAt = DateTime.UtcNow;
            await _repo.UpdateMessageAsync(edited.ToStored());
            await _repo.DeleteMessagesAfterAsync(chat.Id, edited.Seq);
            var toRemove = Messages.Where(m => m.Seq > edited.Seq).ToList();
            foreach (var m in toRemove) Messages.Remove(m);
            EditingMessage = null;
            ComposerText = "";
            chat.UpdatedAt = DateTime.UtcNow;
            await SaveCurrentChatAsync();
            RaiseConversationState();
            await StreamReplyAsync();
            return;
        }

        var text = ComposerText.Trim();
        if (string.IsNullOrWhiteSpace(text) && Attachments.Count == 0) return;

        var message = new StoredMessage
        {
            ChatId = chat.Id,
            Role = "user",
            Content = text,
            Model = SelectedModel?.Id,
            CreatedAt = DateTime.UtcNow,
            Attachments = Attachments.Select(a => a.ToData()).ToList()
        };
        await _repo.AddMessageAsync(message);
        Messages.Add(new ChatMessageViewModel(message));
        ComposerText = "";
        Attachments.Clear();
        RaiseComposerState();

        if (chat.Title is "" or "New chat" or "Новый чат" ||
            chat.Title == L.T("new_chat_title"))
        {
            chat.Title = text.Length > 48 ? text[..48] + "…" : (string.IsNullOrWhiteSpace(text) ? L.T("attachment_chat") : text);
        }
        chat.UpdatedAt = DateTime.UtcNow;
        await SaveCurrentChatAsync();
        SelectedChat?.Apply(chat);
        OnPropertyChanged(nameof(TitleText));
        RaiseConversationState();
        await ReloadChatListAsync();
        RequestScrollToEnd();

        await StreamReplyAsync();
    }

    private async Task StreamReplyAsync()
    {
        if (_current == null) return;
        var chat = _current;
        var model = SelectedModel;

        if (model == null)
        {
            StatusMessage = L.T("select_model_first");
            return;
        }

        _contentBuffer.Clear();
        _reasoningBuffer.Clear();
        _usageTokens = null;
        _usageTps = null;
        _timingsMs = null;

        var assistantStored = new StoredMessage
        {
            ChatId = chat.Id,
            Role = "assistant",
            Model = model.Id,
            CreatedAt = DateTime.UtcNow
        };
        await _repo.AddMessageAsync(assistantStored);
        var assistant = new ChatMessageViewModel(assistantStored) { IsStreaming = true };
        _streamTarget = assistant;
        Messages.Add(assistant);
        RaiseConversationState();
        RequestScrollToEnd();

        _cts = new CancellationTokenSource();
        IsStreaming = true;
        StatusMessage = null;
        _streamWatch.Restart();
        _flushTimer.Start();

        try
        {
            var body = BuildChatRequest(chat, model);
            await _api.StreamChatAsync(body, chunk => OnChunk(chunk, assistant), _cts.Token);

            if (string.IsNullOrWhiteSpace(_contentBuffer.ToString()) && string.IsNullOrWhiteSpace(_reasoningBuffer.ToString()))
                StatusMessage = L.T("empty_response");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = L.T("generation_stopped");
        }
        catch (ControlApiException ex)
        {
            if (ex.Status == HttpStatusCode.Unauthorized)
            {
                StatusMessage = L.T("api_key_invalid");
                Log.Warn("Chat request rejected: missing or invalid local API key (401)");
            }
            else
            {
                StatusMessage = ex.Body != null && ex.Body.Length < 300
                    ? ex.Message + ": " + ex.Body
                    : L.T("backend_request_failed") + " " + ex.Message;
                Log.Warn("Chat request failed: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            Log.Error("Chat streaming failed", ex);
        }
        finally
        {
            _streamWatch.Stop();
            _flushTimer.Stop();
            FlushStreamBuffers();

            assistant.IsStreaming = false;
            assistant.Tokens = _usageTokens ?? assistant.Tokens;
            assistant.Tps = _usageTps ?? assistant.Tps;
            assistant.ElapsedMs = _timingsMs ?? assistant.ElapsedMs ?? _streamWatch.Elapsed.TotalMilliseconds;

            try
            {
                if (!string.IsNullOrWhiteSpace(assistant.Content) || assistant.HasReasoning)
                    await _repo.UpdateMessageAsync(assistant.ToStored());
                else
                {
                    Messages.Remove(assistant);
                    try { await _repo.DeleteMessageAsync(chat.Id, assistant.Id); } catch { }
                }

                chat.UpdatedAt = DateTime.UtcNow;
                await SaveCurrentChatAsync();
                SelectedChat?.Apply(chat);
                await ReloadChatListAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Failed to persist the finished reply", ex);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                _streamTarget = null;
                IsStreaming = false;
                RaiseConversationState();
                RequestScrollToEnd();
            }
        }
    }

    private object BuildChatRequest(ChatSession chat, ModelDto model)
    {
        var msgs = new List<object>();
        if (!string.IsNullOrWhiteSpace(SystemPrompt))
            msgs.Add(new { role = "system", content = SystemPrompt.Trim() });

        foreach (var m in Messages.Where(m => !m.IsStreaming).ToList())
        {
            var text = m.Content;
            var textAttachments = m.Attachments.Where(a => !a.IsImage && !string.IsNullOrEmpty(a.Text)).Select(a =>
                $"\n\n--- {L.T("attached_file")}: {a.Name} ---\n{a.Text}").ToList();
            if (textAttachments.Count > 0) text = text + string.Concat(textAttachments);

            var images = m.Attachments.Where(a => a.IsImage && !string.IsNullOrEmpty(a.DataUrl)).ToList();
            if (images.Count > 0)
            {
                var parts = new List<object>();
                if (!string.IsNullOrWhiteSpace(text)) parts.Add(new { type = "text", text });
                foreach (var img in images)
                    parts.Add(new { type = "image_url", image_url = new { url = img.DataUrl } });
                msgs.Add(new { role = m.Role, content = parts });
            }
            else
            {
                msgs.Add(new { role = m.Role, content = text });
            }
        }

        return new
        {
            model = model.Id,
            messages = msgs,
            stream = true,
            temperature = Temperature,
            top_p = TopP,
            top_k = TopK,
            max_tokens = MaxTokens,
            stream_options = new { include_usage = true }
        };
    }

    private void OnChunk(ChatStreamChunk chunk, ChatMessageViewModel target)
    {
        bool changed = false;
        if (!string.IsNullOrEmpty(chunk.Reasoning))
        {
            _reasoningBuffer.Append(chunk.Reasoning);
            changed = true;
        }
        if (!string.IsNullOrEmpty(chunk.Content))
        {
            _contentBuffer.Append(chunk.Content);
            changed = true;
        }

        if (chunk.TotalTokens != null) _usageTokens = chunk.TotalTokens;
        else if (chunk.CompletionTokens != null) _usageTokens = chunk.CompletionTokens;

        if (chunk.PredictedPerSecond != null) _usageTps = chunk.PredictedPerSecond;
        if (chunk.PredictedMs != null || chunk.PromptMs != null)
            _timingsMs = (chunk.PredictedMs ?? 0) + (chunk.PromptMs ?? 0);

        if (changed) _flushPending = true;
    }

    private void FlushStreamBuffers()
    {
        if (_streamTarget == null) return;
        if (!_flushPending && _streamTarget.Content.Length > 0) return;

        var raw = _contentBuffer.ToString();
        var reasoning = _reasoningBuffer.ToString();

        // Split <think>...</think> out of the content stream.
        int open = raw.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (open >= 0)
        {
            int after = open + "<think>".Length;
            int close = raw.IndexOf("</think>", after, StringComparison.OrdinalIgnoreCase);
            string thinkPart;
            string rest;
            if (close >= 0)
            {
                thinkPart = raw[after..close];
                rest = raw[..open] + raw[(close + "</think>".Length)..];
            }
            else
            {
                thinkPart = raw[after..];
                rest = raw[..open];
            }
            if (!string.IsNullOrEmpty(thinkPart.Trim()))
                reasoning = string.IsNullOrEmpty(reasoning) ? thinkPart : reasoning + "\n" + thinkPart;
            raw = rest;
        }

        _streamTarget.Content = raw.TrimStart();
        _streamTarget.Reasoning = reasoning.Trim();
        _streamTarget.Tokens = _usageTokens;
        _streamTarget.Tps = _usageTps;
        _flushPending = false;
        OnPropertyChanged(nameof(CurrentSubtitle));
        RequestScrollToEnd();
    }

    private void Stop()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // ---------------- Message actions ----------------

    private void CopyMessage(ChatMessageViewModel? message)
    {
        if (message == null) return;
        try
        {
            Clipboard.SetText(string.IsNullOrEmpty(message.Reasoning)
                ? message.Content
                : L.T("reasoning") + ":\n" + message.Reasoning + "\n\n" + message.Content);
            StatusMessage = L.T("copied");
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    private void BeginEdit(ChatMessageViewModel? message)
    {
        if (message == null || !message.IsUser || IsStreaming) return;
        EditingMessage = message;
        ComposerText = message.Content;
    }

    private async Task DeleteMessageAsync(ChatMessageViewModel? message)
    {
        if (message == null || _current == null || IsStreaming) return;
        await _repo.DeleteMessageAsync(_current.Id, message.Id);
        Messages.Remove(message);
        RaiseConversationState();
    }

    private async Task RegenerateAsync(ChatMessageViewModel? message)
    {
        if (_current == null || IsStreaming) return;
        var index = message == null ? -1 : Messages.IndexOf(message);
        if (index < 0) return;
        var cutSeq = Messages[index].Seq;
        await _repo.DeleteMessagesAfterAsync(_current.Id, cutSeq - 1);
        while (Messages.Count > index) Messages.RemoveAt(Messages.Count - 1);
        RaiseConversationState();
        await StreamReplyAsync();
    }

    // ---------------- Export / import ----------------

    private async Task ExportChatAsync()
    {
        if (_current == null) return;
        var dlg = new SaveFileDialog
        {
            Title = L.T("export_chat"),
            Filter = "Lolik chat JSON|*.json",
            FileName = SafeFileName(_current.Title) + "-chat.json"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var export = new ChatExport
            {
                Chat = _current,
                Messages = Messages.Select(m => m.ToStored()).ToList()
            };
            await File.WriteAllTextAsync(dlg.FileName, JsonSerializer.Serialize(export,
                new JsonSerializerOptions { WriteIndented = true }));
            StatusMessage = L.T("export_done");
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            Log.Error("Export failed", ex);
        }
    }

    private async Task ImportChatAsync()
    {
        var dlg = new OpenFileDialog { Title = L.T("import_chat"), Filter = "Lolik chat JSON|*.json|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var json = await File.ReadAllTextAsync(dlg.FileName);
            var import = JsonSerializer.Deserialize<ChatExport>(json);
            if (import?.Chat == null || import.Messages == null)
            {
                StatusMessage = L.T("import_invalid");
                return;
            }
            var chat = import.Chat;
            chat.Id = Guid.NewGuid().ToString("N");
            chat.Title = string.IsNullOrWhiteSpace(chat.Title) ? L.T("imported_chat") : chat.Title;
            chat.CreatedAt = chat.CreatedAt == default ? DateTime.UtcNow : chat.CreatedAt;
            chat.UpdatedAt = DateTime.UtcNow;
            await _repo.UpsertChatAsync(chat);
            foreach (var m in import.Messages.OrderBy(m => m.Seq))
            {
                m.Id = Guid.NewGuid().ToString("N");
                m.ChatId = chat.Id;
                m.Seq = 0;
                await _repo.AddMessageAsync(m);
            }
            await ReloadChatListAsync();
            var item = Chats.FirstOrDefault(c => c.Id == chat.Id);
            if (item != null)
            {
                _selectedChat = item;
                OnPropertyChanged(nameof(SelectedChat));
                await LoadChatAsync(item.Id);
            }
            StatusMessage = L.T("import_done");
        }
        catch (Exception ex)
        {
            StatusMessage = L.T("import_invalid");
            Log.Error("Import failed", ex);
        }
    }

    private static string SafeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "chat" : name;
    }

    // ---------------- Persistence helpers ----------------

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async Task SaveCurrentChatAsync()
    {
        if (_current == null) return;
        try
        {
            _current.SystemPrompt = SystemPrompt;
            _current.Temperature = Temperature;
            _current.TopP = TopP;
            _current.TopK = TopK;
            _current.MaxTokens = MaxTokens;
            _current.ContextSize = ContextSize;
            _current.ModelId = SelectedModel?.Id ?? _current.ModelId;
            await _repo.UpsertChatAsync(_current);
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save chat", ex);
        }
    }

    private void RaiseConversationState()
    {
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(IsConversationEmpty));
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(ShowEmptyConversation));
        OnPropertyChanged(nameof(ShowWelcome));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentsCount));
        OnPropertyChanged(nameof(HasNoChats));
    }

    private void RequestScrollToEnd() => ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
}
