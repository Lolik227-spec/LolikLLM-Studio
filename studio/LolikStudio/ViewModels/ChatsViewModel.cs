using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using LolikStudio.Infrastructure;
using LolikStudio.Models;
using LolikStudio.Services;
using LolikStudio.Services.Context;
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
    private bool? _tpsEstimated;
    private double? _promptTps;
    private double? _draftN;
    private double? _draftNAccepted;
    private double? _ttftMs;
    private double? _reasoningMs;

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
        _tpsEstimated = message.TpsEstimated;
        _promptTps = message.PromptTps;
        _draftN = message.DraftN;
        _draftNAccepted = message.DraftNAccepted;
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
            OnPropertyChanged(nameof(ReasoningMetaText));
            OnPropertyChanged(nameof(HasReasoningMeta));
            OnPropertyChanged(nameof(ReasoningStepCount));
        }
    }

    public bool IsReasoningOpen { get => _isReasoningOpen; set => Set(ref _isReasoningOpen, value); }
    public bool IsStreaming { get => _isStreaming; set { if (Set(ref _isStreaming, value)) OnPropertyChanged(nameof(ShowCaret)); } }
    public bool ShowCaret => IsStreaming;

    public int? Tokens
    {
        get => _tokens;
        set { if (Set(ref _tokens, value)) NotifyMetrics(); }
    }

    public double? Tps
    {
        get => _tps;
        set { if (Set(ref _tps, value)) NotifyMetrics(); }
    }

    public double? ElapsedMs
    {
        get => _elapsedMs;
        set { if (Set(ref _elapsedMs, value)) NotifyMetrics(); }
    }

    /// <summary>True when <see cref="Tps"/> had to be estimated from wall-clock arrival (no server timings).</summary>
    public bool? TpsEstimated
    {
        get => _tpsEstimated;
        set { if (Set(ref _tpsEstimated, value)) NotifyMetrics(); }
    }

    public double? PromptTps
    {
        get => _promptTps;
        set { if (Set(ref _promptTps, value)) NotifyMetrics(); }
    }

    public double? DraftN
    {
        get => _draftN;
        set { if (Set(ref _draftN, value)) NotifyMetrics(); }
    }

    public double? DraftNAccepted
    {
        get => _draftNAccepted;
        set { if (Set(ref _draftNAccepted, value)) NotifyMetrics(); }
    }

    /// <summary>Time from request start to the first streamed token (server timings when present).</summary>
    public double? TtftMs
    {
        get => _ttftMs;
        set { if (Set(ref _ttftMs, value)) NotifyMetrics(); }
    }

    /// <summary>Wall-clock time spent in the reasoning phase, when it was observed live.</summary>
    public double? ReasoningMs
    {
        get => _reasoningMs;
        set { if (Set(ref _reasoningMs, value)) NotifyMetrics(); }
    }

    private void NotifyMetrics()
    {
        OnPropertyChanged(nameof(MetricsText));
        OnPropertyChanged(nameof(HasMetrics));
        OnPropertyChanged(nameof(HasFooterStats));
        OnPropertyChanged(nameof(DecodeText));
        OnPropertyChanged(nameof(PrefillText));
        OnPropertyChanged(nameof(TtftText));
        OnPropertyChanged(nameof(ReasoningMetaText));
        OnPropertyChanged(nameof(HasReasoningMeta));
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

    public bool HasReasoningMeta => HasReasoning && _reasoningMs != null;

    public int ReasoningStepCount
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_reasoning)) return 0;
            var paragraphs = _reasoning
                .Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Count(p => !string.IsNullOrWhiteSpace(p));
            return Math.Max(1, paragraphs);
        }
    }

    public string ReasoningMetaText
    {
        get
        {
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            var parts = new List<string> { L.T("reasoning") };
            if (_reasoningMs is > 0)
                parts.Add((_reasoningMs.Value / 1000.0).ToString("0.0", culture) + " s");
            if (ReasoningStepCount > 0)
                parts.Add(L.F("reasoning_steps", ReasoningStepCount));
            return string.Join("  ·  ", parts);
        }
    }

    // Assistant footer: small, muted, one line. Values stay out of the message body.
    public bool HasFooterStats => IsAssistant && (_tps != null || _promptTps != null || _ttftMs != null);

    public string DecodeText => _tps is > 0
        ? _tps.Value.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " t/s"
        : L.T("n_a");

    public string PrefillText => _promptTps is > 0
        ? _promptTps.Value.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " t/s"
        : L.T("n_a");

    public string TtftText => _ttftMs is > 0
        ? (_ttftMs.Value >= 1000
            ? (_ttftMs.Value / 1000.0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " s"
            : _ttftMs.Value.ToString("0", System.Globalization.CultureInfo.CurrentCulture) + " ms")
        : L.T("n_a");

    public bool HasModelBadge => !string.IsNullOrWhiteSpace(Model);
    public string ModelBadge => string.IsNullOrWhiteSpace(Model) ? "" : Model!;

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
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            var parts = new List<string>();
            if (_tokens != null) parts.Add(Fmt.Tokens(_tokens));
            if (_tps != null)
            {
                // Server-reported decode throughput from llama-server (timings.predicted_per_second)
                // is authoritative; wall-clock arrival is only used when timings are missing.
                var source = L.T(_tpsEstimated == true ? "metrics_estimate" : "metrics_server");
                parts.Add(_tps.Value.ToString("0.0", culture) + " t/s (" + source + ")");
            }
            if (_promptTps is > 0)
                parts.Add(L.T("metrics_prefill") + " " + _promptTps.Value.ToString("0.0", culture) + " t/s");
            if (_elapsedMs != null) parts.Add(_elapsedMs.Value >= 1000
                ? (_elapsedMs.Value / 1000.0).ToString("0.0", culture) + " s"
                : _elapsedMs.Value.ToString("0", culture) + " ms");
            if (_draftN is > 0 && _draftNAccepted is { } accepted)
                parts.Add(L.F("metrics_draft", (int)Math.Round(100.0 * accepted / _draftN.Value)));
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
        TpsEstimated = TpsEstimated,
        PromptTps = PromptTps,
        DraftN = DraftN,
        DraftNAccepted = DraftNAccepted,
        Seq = Seq,
        Attachments = Attachments.Select(a => a.ToData()).ToList()
    };

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(MetricsText));
        OnPropertyChanged(nameof(ReasoningMetaText));
        OnPropertyChanged(nameof(DecodeText));
        OnPropertyChanged(nameof(PrefillText));
        OnPropertyChanged(nameof(TtftText));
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
    private string _preview = "";
    private int? _tokenCount;

    public string Id { get; init; } = "";
    public string Title
    {
        get => _title;
        set
        {
            if (!Set(ref _title, value)) return;
            OnPropertyChanged(nameof(Initial));
        }
    }

    public DateTime UpdatedAt
    {
        get => _updatedAt;
        set
        {
            if (!Set(ref _updatedAt, value)) return;
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(GroupLabel));
        }
    }

    public string? ModelId { get => _modelId; set => Set(ref _modelId, value); }

    public string Preview
    {
        get => _preview;
        set
        {
            if (!Set(ref _preview, value)) return;
            OnPropertyChanged(nameof(HasPreview));
        }
    }

    public int? TokenCount
    {
        get => _tokenCount;
        set
        {
            if (!Set(ref _tokenCount, value)) return;
            OnPropertyChanged(nameof(TokenText));
        }
    }

    public string Subtitle => Fmt.Ago(_updatedAt);
    public string Initial => string.IsNullOrWhiteSpace(_title) ? "?" : _title.Trim()[..1].ToUpperInvariant();
    public bool HasPreview => !string.IsNullOrWhiteSpace(_preview);
    public string TokenText => _tokenCount is > 0
        ? _tokenCount.Value.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + " tok"
        : "";

    public string GroupLabel
    {
        get
        {
            var local = _updatedAt.Kind == DateTimeKind.Utc ? _updatedAt.ToLocalTime() : _updatedAt;
            var today = DateTime.Now.Date;
            if (local.Date >= today) return L.T("section_today");
            if (local.Date == today.AddDays(-1)) return L.T("section_yesterday");
            return L.T("section_earlier");
        }
    }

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

    public void ApplyDetails(string preview, int? tokens)
    {
        Preview = preview;
        TokenCount = tokens;
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(GroupLabel));
        OnPropertyChanged(nameof(TokenText));
    }
}

/// <summary>Editable project-memory section (also used for the read-only preview list).</summary>
public sealed class MemorySectionViewModel : ObservableObject
{
    private string _content = "";

    public string Section { get; init; } = "";
    public string Content { get => _content; set => Set(ref _content, value); }
}

/// <summary>One row in the Context panel's compaction history.</summary>
public sealed class ContextHistoryItem
{
    public string TimeText { get; init; } = "";
    public string FreedText { get; init; } = "";
    public string KindText { get; init; } = "";
}

/// <summary>
/// The studio's <see cref="ILocalCompleter"/>: a non-streaming call to the same local
/// <c>/v1/chat/completions</c> endpoint every chat uses, so compaction never spins up a
/// second model or queue. It refuses while a reply is streaming and bounds the wait.
/// </summary>
internal sealed class StudioLocalCompleter : ILocalCompleter
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(300);

    private readonly ControlApi _api;
    private readonly Func<string?> _modelId;
    private readonly Func<bool> _isStreaming;

    public StudioLocalCompleter(ControlApi api, Func<string?> modelId, Func<bool> isStreaming)
    {
        _api = api;
        _modelId = modelId;
        _isStreaming = isStreaming;
    }

    public async Task<string> CompleteAsync(string system, string user, int maxTokens, CancellationToken ct)
    {
        if (_isStreaming())
            throw new InvalidOperationException(L.T("ctx_reason_streaming"));

        var model = _modelId();
        var body = new
        {
            model = string.IsNullOrWhiteSpace(model) ? null : model,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            },
            stream = false,
            temperature = 0.15,
            max_tokens = maxTokens
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, _api.BaseUrl + "/v1/chat/completions");
        req.Content = JsonContent.Create(body);
        var key = SettingsService.Instance.Current.LocalApiKey;
        if (string.IsNullOrWhiteSpace(key)) key = ReadLocalApiKey();
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(MaxWait);
        try
        {
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, bound.Token)
                .ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(bound.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {Truncate(text, 240)}");
            return ExtractContent(text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The local model did not finish the compaction in time.");
        }
    }

    private static string? ReadLocalApiKey()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LolikLLM", "apikey.txt");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var message) &&
            message.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? "";
        }
        return "";
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");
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
    private readonly object _streamLock = new();
    private readonly StringBuilder _contentBuffer = new();
    private readonly StringBuilder _reasoningBuffer = new();
    private ChatMessageViewModel? _streamTarget;
    private readonly Stopwatch _streamWatch = new();
    private int? _usageTokens;
    private double? _usageTps;
    private double? _promptTps;
    private double? _timingsMs;
    private double? _draftN;
    private double? _draftNAccepted;
    private volatile bool _flushPending;
    private int _loadVersion;
    private bool _reloadingList;

    private readonly DispatcherTimer _runtimeTimer;
    private readonly Dictionary<string, ChatSummary> _chatSummaries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enriching = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _enrichGate = new(2);
    private bool _modeSwitchActive;
    private string? _modeSwitchReason;
    private bool _isViewVisible = true;
    private bool _runtimeFetching;
    private DateTime _lastGenerationAt = DateTime.MinValue;
    private double? _ttftMs;
    private double? _reasoningMs;
    private string? _activeModeTitle;
    private int? _activeModeContextSize;
    private string? _preferredRequestModelId;
    private string? _errorText;
    private bool _isRuntimeLive;
    private RuntimeStatsDto? _runtime;
    private string _runtimeDecodeText = "—";
    private string _runtimePrefillText = "—";
    private string _runtimeTtftText = "—";
    private string _runtimeVramText = "—";
    private string _runtimeContextText = "—";
    private string _runtimeReusedText = "—";
    private bool? _draftActive;
    private bool _draftRequested;
    private string? _draftReason;
    private string _draftIndicatorText = "DFlash ?";
    private string _draftTooltip = "";
    private bool _isDraftActive;
    private bool _isDraftInactive;

    // ---- Lolik Context Engine ----
    private readonly IContextConnectionFactory _contextConnections;
    private readonly ProjectMemoryStore _memory;
    private readonly ContextRetrieval _retrieval;
    private readonly CompactionService _compaction;
    private readonly StudioLocalCompleter _completer;
    private readonly Dictionary<string, long> _memoryRevisions = new(StringComparer.Ordinal);
    private ContextStateSnapshot? _contextState;
    private ProjectMemoryDigest? _memoryDigest;
    private string? _pendingTasks;
    private AssembledContext? _assembledContext;
    private ContextBudgetResult? _contextBudget;
    private ContextOpRecord? _lastCompactOp;
    private readonly List<ContextOpRecord> _ops = new();
    private readonly Dictionary<string, string> _memoryOriginal = new(StringComparer.Ordinal);
    private CompactPlan? _pendingCompact;
    private string? _projectId;
    private string? _contextStatus;
    private string? _memoryStatus;
    private bool _contextPanelOpen;
    private bool _compactPreviewOpen;
    private bool _memoryOpen;
    private bool _isContextBusy;
    private int _promptTokens;
    private int? _completionTokens;
    private int? _totalTokens;
    private bool _usedIsMeasured;

    private sealed record ChatSummary(string Preview, int? Tokens, DateTime UpdatedAt);

    public ObservableCollection<ChatListItemViewModel> Chats { get; } = new();
    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = new();
    public ObservableCollection<ContextHistoryItem> CompactHistory { get; } = new();
    public ObservableCollection<MemorySectionViewModel> CompactPreviewSections { get; } = new();
    public ObservableCollection<MemorySectionViewModel> MemorySections { get; } = new();

    public event EventHandler? ScrollToEndRequested;

    /// <summary>Raised when a different conversation is loaded, so the view can jump to the bottom.</summary>
    public event EventHandler? ConversationResetRequested;

    public ChatsViewModel(AppContext ctx)
    {
        _ctx = ctx;
        _api = ctx.Api;
        _repo = ctx.Chats;

        // Context engine dependencies (additive tables in the same studio.db).
        _contextConnections = SqliteContextConnectionFactory.CreateDefault();
        _memory = new ProjectMemoryStore(_contextConnections);
        _retrieval = new ContextRetrieval(_contextConnections);
        _completer = new StudioLocalCompleter(
            ctx.Api,
            () => _preferredRequestModelId ?? _selectedModel?.Id,
            () => IsStreaming);
        _compaction = new CompactionService(_completer, _contextConnections);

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

        // Normal priority: a Background timer can be starved by the streaming loop and then
        // the reply only appears when generation ends. 120 ms matches the markdown coalescing
        // budget, so the UI repaints at a readable cadence instead of per token.
        _flushTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(120) };
        _flushTimer.Tick += (_, _) => FlushStreamBuffers();

        _runtimeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.8) };
        _runtimeTimer.Tick += async (_, _) => await PollRuntimeAsync();

        var chatView = CollectionViewSource.GetDefaultView(Chats);
        chatView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ChatListItemViewModel.GroupLabel)));
        ChatView = chatView;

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
        DismissErrorCommand = new RelayCommand(() => ErrorText = null);
        UseStarterCommand = new RelayCommand(p =>
        {
            if (p is string prompt && !string.IsNullOrWhiteSpace(prompt))
                _ = UseStarterAsync(prompt);
        });
        RefreshStarterPrompts();

        ToggleContextPanelCommand = new RelayCommand(() => IsContextPanelOpen = !IsContextPanelOpen);
        CompactCommand = new AsyncRelayCommand(() => BeginCompactPreviewAsync(), () => CanCompactManual);
        ApplyCompactCommand = new AsyncRelayCommand(ApplyCompactAsync, () => CanApplyCompact);
        CancelCompactCommand = new RelayCommand(CancelCompact);
        UndoCompactCommand = new AsyncRelayCommand(UndoCompactAsync, () => CanUndoCompact);
        OpenMemoryCommand = new AsyncRelayCommand(OpenMemoryAsync, () => HasConversation && !IsContextBusy);
        SaveMemoryCommand = new AsyncRelayCommand(SaveMemoryAsync, () => IsMemoryOpen && !IsContextBusy);
        CloseMemoryCommand = new RelayCommand(() => IsMemoryOpen = false);
        OpenFullHistoryCommand = new RelayCommand(OpenFullHistory);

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
            OnPropertyChanged(nameof(TokenCounterText));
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
    public bool ShowIntro => ShowWelcome || ShowEmptyConversation;

    /// <summary>Empty-state starter chips; localized with calm, factual prompts.</summary>
    public ObservableCollection<string> StarterPrompts { get; } = new();

    public event EventHandler? StarterPromptRequested;

    /// <summary>Raised by the Context panel's "Full history" action (the list is never truncated).</summary>
    public event EventHandler? ScrollToTopRequested;

    private void RefreshStarterPrompts()
    {
        StarterPrompts.Clear();
        foreach (var key in new[] { "starter_1", "starter_2", "starter_3", "starter_4" })
        {
            var text = L.T(key);
            if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, key, StringComparison.Ordinal))
                StarterPrompts.Add(text);
        }
    }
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
    public string ComposerHint => _modeSwitchActive
        ? (_modeSwitchReason ?? L.T("mode_switching_composer"))
        : IsStreaming ? L.T("composer_streaming") : L.T("composer_hint");
    public bool CanSend => _current != null && !IsStreaming && !_modeSwitchActive &&
                           (!string.IsNullOrWhiteSpace(_composerText) || Attachments.Count > 0 || IsEditing);

    public string TitleText => _current?.Title ?? L.T("chats");
    public string CurrentSubtitle => _current == null ? "" :
        $"{Fmt.Ago(_current.UpdatedAt)} · {L.T("messages_count")}: {Messages.Count}";
    public string StorageKind => _repo.Kind;

    public ICollectionView ChatView { get; }

    public string ChatSummaryText => L.F("chats_summary", Chats.Count);
    public string ChatTokenSummaryText
    {
        get
        {
            long total = Chats.Sum(c => (long)(c.TokenCount ?? 0));
            return total > 0
                ? L.F("chats_token_summary", total.ToString("N0", System.Globalization.CultureInfo.CurrentCulture))
                : StorageKind;
        }
    }

    // ---------------- Mode / runtime state ----------------

    public bool IsModeSwitchActive => _modeSwitchActive;
    public bool IsComposerEnabled => !_modeSwitchActive;

    /// <summary>One non-blocking runtime read after a mode switch so the verified DFlash state is fresh.</summary>
    public void RefreshRuntimeState() => _ = PollRuntimeAsync(force: true);

    public void SetModeSwitchState(bool active, string? reason)
    {
        if (_modeSwitchActive == active && string.Equals(_modeSwitchReason, reason, StringComparison.Ordinal)) return;
        _modeSwitchActive = active;
        _modeSwitchReason = reason;
        OnPropertyChanged(nameof(IsModeSwitchActive));
        OnPropertyChanged(nameof(IsComposerEnabled));
        RaiseComposerState();
        OnPropertyChanged(nameof(ComposerHint));
    }

    public void SetActiveMode(string? title, int? contextSize, string? apiModelId)
    {
        _activeModeTitle = title;
        _activeModeContextSize = contextSize;
        _preferredRequestModelId = apiModelId;
        OnPropertyChanged(nameof(ModelChipText));
        OnPropertyChanged(nameof(ModelChipTooltip));
        OnPropertyChanged(nameof(ContextChipText));
        OnPropertyChanged(nameof(TokenCounterText));
    }

    public string ModelChipText => !string.IsNullOrWhiteSpace(_activeModeTitle)
        ? _activeModeTitle!
        : (_selectedModel?.Name ?? L.T("no_model_selected"));

    public string ModelChipTooltip => _preferredRequestModelId ?? _selectedModel?.Id ?? L.T("no_model_selected");

    public string ContextChipText
    {
        get
        {
            var context = _activeModeContextSize ?? ContextSize;
            return context > 0 ? FormatContextToken(context) + " ctx" : "";
        }
    }

    public string TokenCounterText
    {
        get
        {
            var context = _activeModeContextSize ?? ContextSize;
            var used = Messages.Sum(m => m.Tokens ?? 0) + (int)Math.Ceiling(ComposerText.Length / 4.0);
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            return context > 0
                ? used.ToString("N0", culture) + " / " + context.ToString("N0", culture)
                : used.ToString("N0", culture);
        }
    }

    private static string FormatContextToken(int context)
    {
        if (context <= 0) return "";
        if (context % 1024 == 0)
        {
            var k = context / 1024;
            return k >= 128 ? "128K" : k + "K";
        }
        return context.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (!Set(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);
    public System.Windows.Input.ICommand DismissErrorCommand { get; }

    public bool IsRuntimeLive { get => _isRuntimeLive; private set => Set(ref _isRuntimeLive, value); }
    public bool HasRuntimeStats => _runtime != null || IsStreaming;
    public string RuntimeDecodeText { get => _runtimeDecodeText; private set => Set(ref _runtimeDecodeText, value); }
    public string RuntimePrefillText { get => _runtimePrefillText; private set => Set(ref _runtimePrefillText, value); }
    public string RuntimeTtftText { get => _runtimeTtftText; private set => Set(ref _runtimeTtftText, value); }
    public string RuntimeVramText { get => _runtimeVramText; private set => Set(ref _runtimeVramText, value); }
    public string RuntimeContextText { get => _runtimeContextText; private set => Set(ref _runtimeContextText, value); }
    public string RuntimeReusedText { get => _runtimeReusedText; private set => Set(ref _runtimeReusedText, value); }

    // Verified speculative-decoding state. Three real states plus an explicit unknown.
    public string DraftIndicatorText { get => _draftIndicatorText; private set => Set(ref _draftIndicatorText, value); }
    public string DraftTooltip { get => _draftTooltip; private set => Set(ref _draftTooltip, value); }
    public bool IsDraftActive { get => _isDraftActive; private set => Set(ref _isDraftActive, value); }
    public bool IsDraftInactive { get => _isDraftInactive; private set => Set(ref _isDraftInactive, value); }

    /// <summary>Requested draft state for the active mode, used only to explain an inactive draft.</summary>
    public void SetDraftRequested(bool requested, string? reason = null)
    {
        _draftRequested = requested;
        if (!string.IsNullOrWhiteSpace(reason)) _draftReason = reason;
        UpdateDraftIndicator();
    }

    /// <summary>
    /// Seeds the indicator from <c>GET /api/modes</c>, whose <c>draftActive</c> is verified by the
    /// supervisor. A null value means "not reported" and keeps the unknown state.
    /// </summary>
    public void SetDraftState(bool? verifiedActive, bool requested, string? reason = null)
    {
        if (verifiedActive is bool active) _draftActive = active;
        else _draftActive = null; // "not reported" for this mode: never inherit the previous mode's state.
        _draftRequested = requested;
        if (!string.IsNullOrWhiteSpace(reason)) _draftReason = reason;
        UpdateDraftIndicator();
    }

    private void UpdateDraftIndicator()
    {
        if (_draftActive is bool active)
        {
            IsDraftActive = active;
            IsDraftInactive = !active && _draftRequested;
            DraftIndicatorText = active
                ? L.T("dflash_on")
                : IsDraftInactive ? L.T("dflash_inactive") : L.T("dflash_off");
            DraftTooltip = active
                ? L.T("dflash_tooltip_on")
                : IsDraftInactive
                    ? (string.IsNullOrWhiteSpace(_draftReason) ? L.T("dflash_tooltip_inactive") : _draftReason!)
                    : L.T("dflash_tooltip_off");
        }
        else
        {
            IsDraftActive = false;
            IsDraftInactive = false;
            DraftIndicatorText = L.T("dflash_unknown");
            DraftTooltip = L.T("dflash_tooltip_unknown");
        }
    }

    // ---------------- Context engine (panel, budget, compaction) ----------------

    private static CultureInfo UiCulture => CultureInfo.CurrentCulture;

    /// <summary>Active mode context when known, otherwise the chat's configured context.</summary>
    public int EffectiveContext => _activeModeContextSize is > 0
        ? _activeModeContextSize.Value
        : Math.Max(1, ContextSize);

    public bool IsContextPanelOpen { get => _contextPanelOpen; set => Set(ref _contextPanelOpen, value); }
    public bool IsCompactPreviewOpen { get => _compactPreviewOpen; private set => Set(ref _compactPreviewOpen, value); }
    public bool IsMemoryOpen { get => _memoryOpen; private set => Set(ref _memoryOpen, value); }

    public bool IsContextBusy
    {
        get => _isContextBusy;
        private set
        {
            if (!Set(ref _isContextBusy, value)) return;
            RaiseContextCommands();
        }
    }

    public string? ContextStatus
    {
        get => _contextStatus;
        private set
        {
            if (!Set(ref _contextStatus, value)) return;
            OnPropertyChanged(nameof(HasContextStatus));
        }
    }

    public bool HasContextStatus => !string.IsNullOrWhiteSpace(_contextStatus);

    public string? MemoryStatus
    {
        get => _memoryStatus;
        private set
        {
            if (!Set(ref _memoryStatus, value)) return;
            OnPropertyChanged(nameof(HasMemoryStatus));
        }
    }

    public bool HasMemoryStatus => !string.IsNullOrWhiteSpace(_memoryStatus);

    private int EstimatedUsedTokens()
    {
        if (_contextBudget != null) return _contextBudget.Used;
        if (_assembledContext != null) return _assembledContext.TotalTokens;
        return TokenEstimator.EstimateMessages(Messages.Where(m => !m.IsStreaming).Select(m => m.Content));
    }

    public int ReusedTokensNow() => (int)(
        _runtime?.ReusedTokens ?? _runtime?.Last?.ReusedTokens
        ?? _runtime?.CachedTokens ?? _runtime?.Last?.CachedTokens ?? 0);

    private double MeasuredPrefillTps()
    {
        var tps = _promptTps ?? _runtime?.PromptPerSecond ?? _runtime?.PrefillTps ?? _runtime?.Last?.PromptPerSecond;
        return tps is > 0 ? tps.Value : ContextBudget.DefaultPrefillTps;
    }

    public string ContextStripText
    {
        get
        {
            var ctx = EffectiveContext;
            if (ctx <= 0) return L.T("ctx_strip_none");
            var pct = Math.Clamp(EstimatedUsedTokens() * 100.0 / ctx, 0, 100);
            return L.F("ctx_strip", pct.ToString("0", UiCulture));
        }
    }

    public double ContextPercent
    {
        get
        {
            if (_contextBudget != null) return Math.Clamp(_contextBudget.Percent, 0, 100);
            var ctx = EffectiveContext;
            return ctx > 0 ? Math.Clamp(EstimatedUsedTokens() * 100.0 / ctx, 0, 100) : 0;
        }
    }

    public string ContextPercentText => ContextPercent.ToString("0", UiCulture) + "%";
    public string ContextUsedText => (_usedIsMeasured ? "" : "~") + EstimatedUsedTokens().ToString("N0", UiCulture);
    public string ContextMaxText => EffectiveContext.ToString("N0", UiCulture);
    public string ContextRemainText => Math.Max(0, EffectiveContext - EstimatedUsedTokens()).ToString("N0", UiCulture);

    private TokenBreakdown? Breakdown => _assembledContext?.Breakdown;
    private static string Approx(int tokens) => "~" + tokens.ToString("N0", UiCulture);

    public string ContextSystemText => Approx(Breakdown?.System ?? 0);
    public string ContextHistoryText => Approx(Breakdown?.History ?? 0);
    public string ContextFilesText => Approx(Breakdown?.Files ?? 0);
    public string ContextToolsText => Approx(Breakdown?.Tools ?? 0);
    public string ContextReusedText => Approx(ReusedTokensNow());
    public string ContextNewText => Approx(Math.Max(0, EstimatedUsedTokens() - ReusedTokensNow()));

    public string ContextLastCompactText => _lastCompactOp is { } op
        ? L.F("ctx_last_compact", Fmt.Date(op.CreatedAt), op.Freed.ToString("N0", UiCulture))
        : L.T("ctx_never");

    public string ContextMemoryRevisionText =>
        L.F("ctx_memory_revision", _memoryDigest?.Revision ?? _contextState?.Revision ?? 0);

    public bool IsPrefixInvalidated => _assembledContext?.PrefixInvalidated == true;
    public string ContextPrefixText => IsPrefixInvalidated ? L.T("ctx_prefix_invalidated") : L.T("ctx_prefix_ok");

    public string ContextDraftText => _draftActive is bool active
        ? (active ? L.T("ctx_draft_on") : L.T("ctx_draft_off"))
        : L.T("ctx_draft_unknown");

    public string ContextReasonText => _contextBudget is { } budget ? ReasonText(budget) : L.T("ctx_reason_below");

    private string ReasonText(ContextBudgetResult budget)
    {
        if (budget.SkipReason is { } skip)
        {
            return skip switch
            {
                "streaming" => L.T("ctx_reason_streaming"),
                "session-below-8k" => L.T("ctx_reason_short"),
                "already-covered" => L.T("ctx_reason_covered"),
                "previous-compact-failed" => L.T("ctx_reason_failed"),
                _ => L.T("ctx_reason_cooldown")
            };
        }
        return budget.Reason switch
        {
            ContextBudget.ReasonOk => L.F("ctx_reason_ok",
                budget.EstimatedRePrefillSeconds.ToString("0.0", UiCulture)),
            ContextBudget.ReasonPrefixReuseWinning => L.T("ctx_reason_prefix"),
            ContextBudget.ReasonCostTooHigh => L.T("ctx_reason_cost"),
            ContextBudget.ReasonCooldown => L.T("ctx_reason_cooldown"),
            ContextBudget.ReasonOverflowGuard => L.T("ctx_reason_overflow"),
            _ => L.T("ctx_reason_below")
        };
    }

    public bool ShowOverflowBanner => _contextBudget?.OverflowWarning == true;

    public string OverflowBannerText => _contextBudget is { } budget
        ? L.F("ctx_overflow_body",
            budget.Used.ToString("N0", UiCulture),
            budget.EffectiveContext.ToString("N0", UiCulture))
        : "";

    public bool HasCompactHistory => CompactHistory.Count > 0;

    // With the Context Engine off, compaction writes state nothing reads: disable both actions.
    private static bool ContextEngineOn => SettingsService.Instance.Current.ContextEngineEnabled;

    public bool CanCompactManual => ContextEngineOn && HasConversation && !IsStreaming && !IsContextBusy;
    public bool CanApplyCompact => ContextEngineOn && IsCompactPreviewOpen && _pendingCompact != null &&
                                   !IsStreaming && !IsContextBusy;
    public bool CanUndoCompact => ContextEngineOn && HasConversation && CompactHistory.Count > 0 && !IsContextBusy;

    public string CompactTokensBeforeText =>
        _pendingCompact is { } plan ? "~" + plan.TokensBefore.ToString("N0", UiCulture) : "—";
    public string CompactTokensAfterText =>
        _pendingCompact is { } plan ? "~" + plan.TokensAfter.ToString("N0", UiCulture) : "—";
    public string CompactFreedText =>
        _pendingCompact is { } plan ? "~" + plan.Freed.ToString("N0", UiCulture) : "—";
    public string CompactRefillText => _pendingCompact is { } plan
        ? L.F("ctx_refill", plan.RePrefillEstimateSeconds.ToString("0.0", UiCulture))
        : "—";
    public string CompactRefillWarning => _pendingCompact is { } plan
        ? L.F("ctx_refill_warning",
            plan.RePrefillEstimateSeconds.ToString("0.0", UiCulture),
            MeasuredPrefillTps().ToString("0", UiCulture))
        : "";

    public string PerfStripTooltip => _lastCompactOp is { } op
        ? L.F("ctx_last_op", Fmt.Date(op.CreatedAt), op.Freed.ToString("N0", UiCulture), KindText(op.Kind))
        : L.T("ctx_never");

    private static string KindText(string kind) =>
        string.Equals(kind, "auto", StringComparison.OrdinalIgnoreCase) ? L.T("ctx_kind_auto") : L.T("ctx_kind_manual");

    private void RebuildCompactHistory()
    {
        CompactHistory.Clear();
        foreach (var op in _ops.Take(10))
        {
            CompactHistory.Add(new ContextHistoryItem
            {
                TimeText = Fmt.Date(op.CreatedAt),
                FreedText = "~" + op.Freed.ToString("N0", UiCulture),
                KindText = KindText(op.Kind)
            });
        }
    }

    private void RaiseContextCommands()
    {
        (CompactCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ApplyCompactCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UndoCompactCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenMemoryCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (SaveMemoryCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private void RaiseContextState()
    {
        RebuildCompactHistory();
        OnPropertyChanged(nameof(ContextStripText));
        OnPropertyChanged(nameof(ContextPercent));
        OnPropertyChanged(nameof(ContextPercentText));
        OnPropertyChanged(nameof(ContextUsedText));
        OnPropertyChanged(nameof(ContextMaxText));
        OnPropertyChanged(nameof(ContextRemainText));
        OnPropertyChanged(nameof(ContextSystemText));
        OnPropertyChanged(nameof(ContextHistoryText));
        OnPropertyChanged(nameof(ContextFilesText));
        OnPropertyChanged(nameof(ContextToolsText));
        OnPropertyChanged(nameof(ContextReusedText));
        OnPropertyChanged(nameof(ContextNewText));
        OnPropertyChanged(nameof(ContextLastCompactText));
        OnPropertyChanged(nameof(ContextMemoryRevisionText));
        OnPropertyChanged(nameof(IsPrefixInvalidated));
        OnPropertyChanged(nameof(ContextPrefixText));
        OnPropertyChanged(nameof(ContextDraftText));
        OnPropertyChanged(nameof(ContextReasonText));
        OnPropertyChanged(nameof(ShowOverflowBanner));
        OnPropertyChanged(nameof(OverflowBannerText));
        OnPropertyChanged(nameof(HasCompactHistory));
        OnPropertyChanged(nameof(CanCompactManual));
        OnPropertyChanged(nameof(CanApplyCompact));
        OnPropertyChanged(nameof(CanUndoCompact));
        OnPropertyChanged(nameof(CompactTokensBeforeText));
        OnPropertyChanged(nameof(CompactTokensAfterText));
        OnPropertyChanged(nameof(CompactFreedText));
        OnPropertyChanged(nameof(CompactRefillText));
        OnPropertyChanged(nameof(CompactRefillWarning));
        OnPropertyChanged(nameof(PerfStripTooltip));
        RaiseContextCommands();
    }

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
    public System.Windows.Input.ICommand UseStarterCommand { get; }
    public System.Windows.Input.ICommand ToggleContextPanelCommand { get; }
    public System.Windows.Input.ICommand CompactCommand { get; }
    public System.Windows.Input.ICommand ApplyCompactCommand { get; }
    public System.Windows.Input.ICommand CancelCompactCommand { get; }
    public System.Windows.Input.ICommand UndoCompactCommand { get; }
    public System.Windows.Input.ICommand OpenMemoryCommand { get; }
    public System.Windows.Input.ICommand SaveMemoryCommand { get; }
    public System.Windows.Input.ICommand CloseMemoryCommand { get; }
    public System.Windows.Input.ICommand OpenFullHistoryCommand { get; }

    // ---------------- Lifecycle ----------------

    public async Task OnActivatedAsync()
    {
        _isViewVisible = true;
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
        if ((DateTime.UtcNow - _lastGenerationAt).TotalSeconds < 30) StartRuntimePolling();
        else RefreshRuntimeState();
    }

    public void OnDeactivated()
    {
        _isViewVisible = false;
        _searchTimer.Stop();
        _saveTimer.Stop();
        _ = SaveCurrentChatAsync();
        Stop();
    }

    public void SetViewVisible(bool visible)
    {
        _isViewVisible = visible;
        if (visible && ((DateTime.UtcNow - _lastGenerationAt).TotalSeconds < 30 || IsStreaming))
            StartRuntimePolling();
        else if (!visible)
            _runtimeTimer.Stop();
    }

    public void Dispose()
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _searchTimer.Stop();
        _saveTimer.Stop();
        _flushTimer.Stop();
        _runtimeTimer.Stop();
        Stop();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var m in Messages) m.RefreshLocalization();
        foreach (var c in Chats) c.RefreshLocalization();
        ChatView.Refresh();
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(SendLabel));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ModelHint));
        OnPropertyChanged(nameof(ImageAttachTooltip));
        OnPropertyChanged(nameof(StorageKind));
        OnPropertyChanged(nameof(ModelChipText));
        OnPropertyChanged(nameof(ModelChipTooltip));
        OnPropertyChanged(nameof(TokenCounterText));
        OnPropertyChanged(nameof(ChatSummaryText));
        OnPropertyChanged(nameof(ChatTokenSummaryText));
        RefreshStarterPrompts();
        UpdateDraftIndicator();
        RaiseContextState();
    }

    public void RefreshLocalization()
    {
        foreach (var m in Messages) m.RefreshLocalization();
        foreach (var c in Chats) c.RefreshLocalization();
        ChatView.Refresh();
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(SendLabel));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ModelHint));
        OnPropertyChanged(nameof(ImageAttachTooltip));
        OnPropertyChanged(nameof(StorageKind));
        OnPropertyChanged(nameof(ModelChipText));
        OnPropertyChanged(nameof(ModelChipTooltip));
        OnPropertyChanged(nameof(TokenCounterText));
        OnPropertyChanged(nameof(ChatSummaryText));
        OnPropertyChanged(nameof(ChatTokenSummaryText));
        OnPropertyChanged(nameof(ShowEmptyConversation));
        RefreshStarterPrompts();
        UpdateDraftIndicator();
        RaiseContextState();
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
                foreach (var chat in chats)
                {
                    var item = new ChatListItemViewModel(chat);
                    if (_chatSummaries.TryGetValue(chat.Id, out var summary) &&
                        summary.UpdatedAt == chat.UpdatedAt)
                    {
                        item.ApplyDetails(summary.Preview, summary.Tokens);
                    }
                    else
                    {
                        _ = EnrichChatItemAsync(item);
                    }
                    Chats.Add(item);
                }
            }
            finally { _reloadingList = false; }
            OnPropertyChanged(nameof(HasNoChats));
            OnPropertyChanged(nameof(ChatSummaryText));
            OnPropertyChanged(nameof(ChatTokenSummaryText));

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

    /// <summary>
    /// Fills the one-line preview and token counter for a list row. Cached by chat updated_at so a
    /// normal send only re-reads the conversation that changed.
    /// </summary>
    private async Task EnrichChatItemAsync(ChatListItemViewModel item)
    {
        if (string.IsNullOrWhiteSpace(item.Id) || !_enriching.Add(item.Id)) return;
        await _enrichGate.WaitAsync();
        try
        {
            var messages = await _repo.GetMessagesAsync(item.Id);
            var last = messages.LastOrDefault(m => !string.IsNullOrWhiteSpace(m.Content) || m.Attachments.Count > 0);
            var preview = last == null
                ? L.T("empty_chat_preview")
                : (string.IsNullOrWhiteSpace(last.Content)
                    ? L.T("attachment_chat")
                    : last.Content.Replace('\r', ' ').Replace('\n', ' ').Trim());
            if (preview.Length > 90) preview = preview[..90] + "…";
            var tokens = messages.Sum(m => m.Tokens ?? 0);
            _chatSummaries[item.Id] = new ChatSummary(preview, tokens > 0 ? tokens : null, item.UpdatedAt);

            var live = Chats.FirstOrDefault(c => string.Equals(c.Id, item.Id, StringComparison.Ordinal));
            if (live != null && live.UpdatedAt == item.UpdatedAt)
            {
                live.ApplyDetails(preview, tokens > 0 ? tokens : null);
                OnPropertyChanged(nameof(ChatTokenSummaryText));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Chat list preview failed: " + ex.Message);
        }
        finally
        {
            _enriching.Remove(item.Id);
            _enrichGate.Release();
        }
    }

    private async Task UseStarterAsync(string prompt)
    {
        if (_current == null) await NewChatAsync();
        ComposerText = prompt;
        StarterPromptRequested?.Invoke(this, EventArgs.Empty);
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

        // No conversation left: drop context-panel data rather than showing the deleted chat's.
        _assembledContext = null;
        _contextBudget = null;
        _contextState = null;
        _memoryDigest = null;
        _pendingTasks = null;
        _lastCompactOp = null;
        _ops.Clear();
        CompactHistory.Clear();
        ContextStatus = null;
        IsCompactPreviewOpen = false;
        IsMemoryOpen = false;
        RaiseContextState();
    }

    public async Task LoadChatAsync(string id)
    {
        // Switching conversations while a reply streams would leave the composer locked and
        // the delta buffer feeding a message that is no longer in the list.
        if (IsStreaming && !string.Equals(_current?.Id, id, StringComparison.Ordinal))
            Stop();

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
            OnPropertyChanged(nameof(TokenCounterText));
            RaiseConversationState();
            ConversationResetRequested?.Invoke(this, EventArgs.Empty);
            RequestScrollToEnd();

            ResetContextState(chat);
            await RefreshContextStateAsync(chat);
            StartRuntimePolling();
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
        OnPropertyChanged(nameof(CanCompactManual));
        OnPropertyChanged(nameof(CanUndoCompact));
        (SendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (AttachImageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        RaiseContextCommands();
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
        await AttachFilesAsync(dlg.FileNames);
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
        await AttachFilesAsync(dlg.FileNames);
    }

    /// <summary>Shared by the attach dialogs and drag &amp; drop.</summary>
    public async Task AttachFilesAsync(IEnumerable<string> paths)
    {
        if (IsStreaming || _modeSwitchActive) return;
        foreach (var path in paths)
        {
            try
            {
                await AddFileAsync(path);
            }
            catch (Exception ex)
            {
                ErrorText = ex.Message;
                Log.Warn("Attach failed: " + ex.Message);
            }
        }
        RaiseComposerState();
        OnPropertyChanged(nameof(TokenCounterText));
    }

    private async Task AddFileAsync(string path)
    {
        if (!File.Exists(path)) return;
        var info = new FileInfo(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var isImage = extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif";

        if (isImage)
        {
            if (!CanAttachImage)
            {
                ErrorText = L.T("attach_image_disabled");
                return;
            }
            if (info.Length > 12 * 1024 * 1024)
            {
                ErrorText = L.F("file_too_large", info.Name);
                return;
            }
            var bytes = await File.ReadAllBytesAsync(path);
            var mime = extension switch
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
            return;
        }

        if (info.Length > 4 * 1024 * 1024)
        {
            ErrorText = L.F("file_too_large", info.Name);
            return;
        }
        var text = await File.ReadAllTextAsync(path);
        Attachments.Add(new AttachmentViewModel
        {
            Name = info.Name,
            IsImage = false,
            Text = text,
            SizeBytes = info.Length
        });
        try { _retrieval.IndexFile(info.Name, text); }
        catch (Exception ex) { Log.Warn("File index failed: " + ex.Message); }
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

        // `/compact` never sends text to the model: it opens the preview first.
        if (EditingMessage == null &&
            string.Equals(ComposerText.Trim(), "/compact", StringComparison.OrdinalIgnoreCase))
        {
            ComposerText = "";
            IsContextPanelOpen = true;
            await BeginCompactPreviewAsync();
            return;
        }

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
            InvalidatePendingCompact();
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
        InvalidatePendingCompact();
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
        Chats.FirstOrDefault(c => c.Id == chat.Id)?.Apply(chat);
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

        lock (_streamLock)
        {
            _contentBuffer.Clear();
            _reasoningBuffer.Clear();
            _usageTokens = null;
            _usageTps = null;
            _promptTps = null;
            _timingsMs = null;
            _draftN = null;
            _draftNAccepted = null;
            _ttftMs = null;
            _reasoningMs = null;
            _promptTokens = 0;
            _completionTokens = null;
            _totalTokens = null;
            _flushPending = false;
        }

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
        InvalidatePendingCompact();
        RaiseConversationState();
        RequestScrollToEnd();

        _cts = new CancellationTokenSource();
        IsStreaming = true;
        _lastGenerationAt = DateTime.UtcNow;
        StartRuntimePolling();
        StatusMessage = null;
        _streamWatch.Restart();
        _flushTimer.Start();

        try
        {
            AssembledContext? assembled = null;
            if (SettingsService.Instance.Current.ContextEngineEnabled)
            {
                try
                {
                    assembled = await PrepareWorkingContextAsync(chat, _cts?.Token ?? CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The engine is additive: a broken digest/index must not block the chat.
                    Log.Warn("Context assembly failed; using the raw history: " + ex.Message);
                    assembled = null;
                }
            }

            var body = BuildChatRequest(chat, model, assembled);
            await _api.StreamChatAsync(body, chunk => OnChunk(chunk, assistant), _cts!.Token);

            if (!HasStreamedText())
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
                // Message already carries a readable reason (429/503, upstream error, timeout).
                StatusMessage = ex.Message;
                Log.Warn($"Chat request failed ({ex.Status?.ToString() ?? "no status"}): {ex.Message}");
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

            int? tokens;
            double? serverTps, serverPromptTps, serverTimingsMs, draftN, draftAccepted;
            lock (_streamLock)
            {
                tokens = _usageTokens;
                serverTps = _usageTps;
                serverPromptTps = _promptTps;
                serverTimingsMs = _timingsMs;
                draftN = _draftN;
                draftAccepted = _draftNAccepted;
            }

            assistant.Tokens = tokens ?? assistant.Tokens;
            assistant.PromptTps = serverPromptTps;
            assistant.DraftN = draftN;
            assistant.DraftNAccepted = draftAccepted;
            assistant.TtftMs = _ttftMs;
            assistant.ReasoningMs = _reasoningMs;

            if (serverTps is > 0)
            {
                // Authoritative: llama-server timings.predicted_per_second.
                assistant.Tps = serverTps;
                assistant.TpsEstimated = false;
            }
            else if (assistant.Tokens is int generated && generated > 0 && _streamWatch.Elapsed.TotalSeconds > 0.2)
            {
                // No timings in the stream: estimated from wall-clock, and labelled as such.
                assistant.Tps = generated / _streamWatch.Elapsed.TotalSeconds;
                assistant.TpsEstimated = true;
            }

            assistant.ElapsedMs = serverTimingsMs is > 0
                ? serverTimingsMs
                : assistant.ElapsedMs ?? _streamWatch.Elapsed.TotalMilliseconds;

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
                // Persist the chat that produced this reply, not whatever chat is open now:
                // the user may have switched conversations while the stream was finishing.
                await _repo.UpsertChatAsync(chat);
                Chats.FirstOrDefault(c => c.Id == chat.Id)?.Apply(chat);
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
                _lastGenerationAt = DateTime.UtcNow;
                RaiseConversationState();
                RequestScrollToEnd();
                _ = EvaluateContextAfterResponseAsync(chat);
            }
        }
    }

    private object BuildChatRequest(ChatSession chat, ModelDto model, AssembledContext? assembled)
    {
        var msgs = new List<object>();
        if (assembled != null)
        {
            // Context Engine: the working list is produced by ContextAssembler. Images on the
            // retained messages are re-attached as OpenAI content parts; stored messages are
            // never modified. System blocks carry synthetic ids and have no attachments.
            var withImages = Messages
                .Where(m => !m.IsStreaming && m.Attachments.Any(a => a.IsImage && !string.IsNullOrEmpty(a.DataUrl)))
                .GroupBy(m => m.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var message in assembled.Messages)
            {
                if (withImages.TryGetValue(message.Id, out var source))
                {
                    var parts = new List<object>();
                    if (!string.IsNullOrWhiteSpace(message.Content))
                        parts.Add(new { type = "text", text = message.Content });
                    foreach (var img in source.Attachments.Where(a => a.IsImage && !string.IsNullOrEmpty(a.DataUrl)))
                        parts.Add(new { type = "image_url", image_url = new { url = img.DataUrl } });
                    msgs.Add(new { role = message.Role, content = parts });
                }
                else
                {
                    msgs.Add(new { role = message.Role, content = message.Content });
                }
            }
        }
        else
        {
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
        }

        return new
        {
            model = _preferredRequestModelId ?? model.Id,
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
        // Called from the streaming loop, which runs off the UI thread (see ControlApi).
        bool changed = false;
        lock (_streamLock)
        {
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

            // Generated tokens, not prompt+generated: prefer completion_tokens / predicted_n.
            // Keep completion and total apart so the budget never adds prompt + total.
            if (chunk.CompletionTokens != null) _completionTokens = chunk.CompletionTokens;
            if (chunk.TotalTokens != null) _totalTokens = chunk.TotalTokens;
            if (chunk.CompletionTokens != null) _usageTokens = chunk.CompletionTokens;
            else if (chunk.TotalTokens != null) _usageTokens ??= chunk.TotalTokens;
            if (chunk.PromptTokens != null) _promptTokens = chunk.PromptTokens.Value;

            if (chunk.PredictedPerSecond is > 0) _usageTps = chunk.PredictedPerSecond;
            if (chunk.PromptPerSecond is > 0) _promptTps = chunk.PromptPerSecond;
            if (chunk.DraftN is > 0) _draftN = chunk.DraftN;
            if (chunk.DraftNAccepted != null) _draftNAccepted = chunk.DraftNAccepted;
            if (chunk.PredictedMs is > 0 || chunk.PromptMs is > 0)
                _timingsMs = (chunk.PromptMs ?? 0) + (chunk.PredictedMs ?? 0);

            if (changed) _flushPending = true;

            if (changed && _ttftMs == null)
            {
                // Server prompt timing is the authoritative prefill→first-token delay; fall back to
                // the wall clock so the footer still has a real number when timings are absent.
                _ttftMs = chunk.PromptMs is > 0 ? chunk.PromptMs : _streamWatch.Elapsed.TotalMilliseconds;
            }
            if (!string.IsNullOrEmpty(chunk.Content) && _reasoningMs == null && _reasoningBuffer.Length > 0)
            {
                _reasoningMs = _streamWatch.Elapsed.TotalMilliseconds;
            }
        }
    }

    private bool HasStreamedText()
    {
        lock (_streamLock)
            return _contentBuffer.Length > 0 || _reasoningBuffer.Length > 0;
    }

    private void FlushStreamBuffers()
    {
        var target = _streamTarget;
        if (target == null) return;

        string raw;
        string reasoning;
        bool pending;
        int? tokens;
        double? tps;
        lock (_streamLock)
        {
            raw = _contentBuffer.ToString();
            reasoning = _reasoningBuffer.ToString();
            pending = _flushPending;
            _flushPending = false;
            tokens = _usageTokens;
            tps = _usageTps;
        }

        if (!pending && target.Content.Length > 0) return;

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

        target.Content = raw.TrimStart();
        target.Reasoning = reasoning.Trim();
        target.Tokens = tokens;
        target.Tps = tps;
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
        InvalidatePendingCompact();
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
        InvalidatePendingCompact();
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
        OnPropertyChanged(nameof(ShowIntro));
        OnPropertyChanged(nameof(CurrentSubtitle));
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentsCount));
        OnPropertyChanged(nameof(HasNoChats));
    }

    // ---------------- Runtime strip ----------------

    private void StartRuntimePolling()
    {
        if (!_isViewVisible) return;
        if (!_runtimeTimer.IsEnabled) _runtimeTimer.Start();
        _ = PollRuntimeAsync(force: true);
    }

    private async Task PollRuntimeAsync(bool force = false)
    {
        if (_runtimeFetching) return;
        if (_current == null)
        {
            // There is no conversation to show runtime stats for; wait for a chat to open.
            _runtimeTimer.Stop();
            IsRuntimeLive = false;
            return;
        }
        if (!_isViewVisible)
        {
            _runtimeTimer.Stop();
            return;
        }
        if (!force && !IsStreaming && (DateTime.UtcNow - _lastGenerationAt).TotalSeconds > 30)
        {
            _runtimeTimer.Stop();
            IsRuntimeLive = false;
            return;
        }

        _runtimeFetching = true;
        try
        {
            var stats = await _api.GetRuntimeStatsAsync();
            if (stats == null)
            {
                IsRuntimeLive = false;
                _draftActive = null;
                UpdateDraftIndicator();
                return;
            }

            _runtime = stats;
            var sample = stats.Last;
            IsRuntimeLive = stats.Live ?? !(stats.Stale ?? sample?.Stale ?? false);
            var culture = System.Globalization.CultureInfo.CurrentCulture;

            var decode = stats.PredictedPerSecond ?? stats.DecodeTps ?? sample?.PredictedPerSecond;
            var prefill = stats.PromptPerSecond ?? stats.PrefillTps ?? sample?.PromptPerSecond;
            var ttft = stats.TtftMs ?? sample?.TtftMs;

            RuntimeDecodeText = decode is > 0
                ? decode.Value.ToString("0.0", culture) + " t/s"
                : "—";
            RuntimePrefillText = prefill is > 0
                ? prefill.Value.ToString("N0", culture) + " t/s"
                : "—";
            RuntimeTtftText = ttft is > 0
                ? (ttft.Value >= 1000
                    ? (ttft.Value / 1000.0).ToString("0.0", culture) + " s"
                    : ttft.Value.ToString("0", culture) + " ms")
                : "—";

            var used = stats.VramUsedMb;
            var total = stats.VramTotalMb;
            var free = stats.FreeVramMb ?? stats.VramFreeMb;
            RuntimeVramText = used is > 0 && total is > 0
                ? (used.Value / 1024.0).ToString("0.0", culture) + " / " +
                  (total.Value / 1024.0).ToString("0.0", culture) + " GB"
                : free is > 0
                    ? (free.Value / 1024.0).ToString("0.0", culture) + " GB free"
                    : used is > 0
                        ? (used.Value / 1024.0).ToString("0.0", culture) + " GB"
                        : "—";

            var ctxUsed = stats.ContextTokens ?? stats.ContextUsed ?? sample?.ContextTokens;
            var ctxSize = stats.ContextSize ?? (long?)_activeModeContextSize ?? ContextSize;
            var ctxUsedValue = ctxUsed ?? 0;
            RuntimeContextText = ctxUsedValue > 0 && ctxSize > 0
                ? Math.Min(100, Math.Round(ctxUsedValue * 100.0 / ctxSize)).ToString("0", culture) + "%"
                : "—";

            var reused = stats.ReusedTokens ?? sample?.ReusedTokens ?? stats.CachedTokens ?? sample?.CachedTokens;
            RuntimeReusedText = reused is > 0
                ? L.F("runtime_reused", reused.Value.ToString("N0", culture))
                : "—";

            // Draft state is whatever the supervisor verified, never the requested switch.
            _draftActive = stats.DraftActive;
            _draftReason = stats.DraftReason ?? stats.DraftWarning;
            UpdateDraftIndicator();
            RaiseContextState();

            OnPropertyChanged(nameof(HasRuntimeStats));
        }
        catch (Exception ex)
        {
            IsRuntimeLive = false;
            _draftActive = null;
            UpdateDraftIndicator();
            RaiseContextState();
            Log.Warn("Runtime stats failed: " + ex.Message);
        }
        finally
        {
            _runtimeFetching = false;
        }
    }

    // ---------------- Context engine ----------------

    private void ResetContextState(ChatSession chat)
    {
        _projectId = chat.Id;
        _pendingTasks = null;
        _contextState = null;
        _memoryDigest = null;
        _assembledContext = null;
        _contextBudget = null;
        _lastCompactOp = null;
        _pendingCompact = null;
        _ops.Clear();
        CompactHistory.Clear();
        CompactPreviewSections.Clear();
        MemorySections.Clear();
        _memoryOriginal.Clear();
        ContextStatus = null;
        MemoryStatus = null;
        _usedIsMeasured = false;
        _promptTokens = 0;
        _completionTokens = null;
        _totalTokens = null;
        IsCompactPreviewOpen = false;
        IsMemoryOpen = false;
        _retrieval.ClearFileIndex();
        RaiseContextState();
    }

    private List<ContextMessage> BuildContextHistory()
    {
        var history = new List<ContextMessage>(Messages.Count);
        foreach (var m in Messages.Where(m => !m.IsStreaming))
            history.Add(ToContextMessage(m));
        return history;
    }

    private static ContextMessage ToContextMessage(ChatMessageViewModel message)
    {
        var text = message.Content;
        if (message.Attachments.Count > 0)
        {
            var suffix = string.Concat(message.Attachments
                .Where(a => !a.IsImage && !string.IsNullOrEmpty(a.Text))
                .Select(a => $"\n\n--- {L.T("attached_file")}: {a.Name} ---\n{a.Text}"));
            if (suffix.Length > 0) text += suffix;
        }
        return new ContextMessage(message.Id, message.Seq, message.Role, text);
    }

    private string ProjectIdFor(ChatSession chat) =>
        string.IsNullOrWhiteSpace(_projectId) || !string.Equals(_projectId, chat.Id, StringComparison.Ordinal)
            ? chat.Id
            : _projectId!;

    /// <summary>
    /// Builds the working message list through <see cref="ContextAssembler"/> without touching
    /// the stored conversation. Retrieval stays off above 40% context use to protect reuse.
    /// </summary>
    private async Task<AssembledContext?> PrepareWorkingContextAsync(ChatSession chat, CancellationToken ct)
    {
        var history = BuildContextHistory();
        var projectId = ProjectIdFor(chat);

        // Microsoft.Data.Sqlite runs synchronously even through its *Async APIs, so every
        // store call is pushed to the thread pool; only the property writes stay on the UI thread.
        _contextState = await Task.Run(() => _memory.GetContextStateAsync(chat.Id, ct), ct);
        var state = _contextState;
        _memoryDigest = await Task.Run(() => _memory.BuildDigestAsync(projectId, 800, ct), ct);
        var digest = _memoryDigest;

        _memoryRevisions.TryGetValue(chat.Id, out var previousRevision);

        AssembledContext Build(IReadOnlyList<RetrievedSnippet> snippets, bool retrievalEnabled) =>
            ContextAssembler.Build(new ContextAssemblyRequest
            {
                SystemPrompt = SystemPrompt,
                MemoryDigest = digest.Text,
                MemoryRevision = digest.Revision,
                PreviousMemoryRevision = previousRevision == 0 ? null : previousRevision,
                Summary = state?.Summary,
                CoveredToSeq = state?.CoveredToSeq,
                History = history,
                KeepRecent = ContextAssembler.DefaultKeepRecent,
                PendingTasks = _pendingTasks,
                Retrieved = snippets,
                RetrievalEnabled = retrievalEnabled
            });

        // The 40% retrieval gate uses the assembled working size, not Messages.Count: compaction
        // shrinks the working list while the stored messages stay in place forever.
        var effective = EffectiveContext;
        var assembled = Build(Array.Empty<RetrievedSnippet>(), false);
        var share = effective > 0 ? assembled.TotalTokens / (double)effective : 1;
        var retrievalEnabled = share < 0.40;

        if (retrievalEnabled)
        {
            var snippets = new List<RetrievedSnippet>();
            var query = history.LastOrDefault(m =>
                string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content;
            if (!string.IsNullOrWhiteSpace(query))
            {
                snippets = await Task.Run(() => SearchSnippetsAsync(chat.Id, query, ct), ct);
            }
            assembled = Build(snippets, true);
        }

        _memoryRevisions[chat.Id] = assembled.MemoryRevision;
        _assembledContext = assembled;
        RaiseContextState();
        return assembled;
    }

    private async Task<List<RetrievedSnippet>> SearchSnippetsAsync(string chatId, string query, CancellationToken ct)
    {
        var snippets = new List<RetrievedSnippet>();
        try
        {
            snippets.AddRange(await _retrieval.SearchAsync(chatId, query, 4, ct));
            snippets.AddRange(_retrieval.SearchFiles(query, 2));
        }
        catch (Exception ex)
        {
            Log.Warn("Context retrieval failed: " + ex.Message);
        }
        return snippets;
    }

    private async Task RefreshContextStateAsync(ChatSession chat)
    {
        try
        {
            await RefreshOpsAsync(chat.Id);

            foreach (var message in Messages)
            {
                foreach (var attachment in message.Attachments)
                {
                    if (!attachment.IsImage && !string.IsNullOrEmpty(attachment.Text))
                        _retrieval.IndexFile(attachment.Name, attachment.Text);
                }
            }

            var projectId = ProjectIdFor(chat);
            // Once per chat load; PreparedWorkingContext must not repeat it on every send.
            await Task.Run(() => _memory.EnsureProjectAsync(projectId, chat.Title, null));
            var digest = await Task.Run(() => _memory.BuildDigestAsync(projectId, 800));
            _memoryDigest = digest;
            var state = await Task.Run(() => _memory.GetContextStateAsync(chat.Id));
            _contextState = state;
            _pendingTasks = await Task.Run(() => LoadPendingTasksAsync(projectId));

            var history = BuildContextHistory();
            var assembled = ContextAssembler.Build(new ContextAssemblyRequest
            {
                SystemPrompt = SystemPrompt,
                MemoryDigest = digest.Text,
                MemoryRevision = digest.Revision,
                Summary = state?.Summary,
                CoveredToSeq = state?.CoveredToSeq,
                History = history,
                KeepRecent = ContextAssembler.DefaultKeepRecent,
                PendingTasks = _pendingTasks,
                RetrievalEnabled = false
            });
            _assembledContext = assembled;
            if (assembled.MemoryRevision > 0) _memoryRevisions[chat.Id] = assembled.MemoryRevision;
            _contextBudget = null;
            _usedIsMeasured = false;
            RaiseContextState();

            // Index after load (not on every send) so retrieval has the full chat available.
            _ = IndexMessagesSafeAsync(chat.Id, history);
        }
        catch (Exception ex)
        {
            Log.Warn("Context state load failed: " + ex.Message);
            RaiseContextState();
        }
    }

    private async Task IndexMessagesSafeAsync(string chatId, IReadOnlyList<ContextMessage> history)
    {
        try
        {
            await Task.Run(() => _retrieval.IndexMessagesAsync(chatId, history));
        }
        catch (Exception ex)
        {
            Log.Warn("Message index failed: " + ex.Message);
        }
    }

    /// <summary>Current Tasks memory section, injected as a system block by the assembler.</summary>
    private async Task<string?> LoadPendingTasksAsync(string projectId)
    {
        try
        {
            var sections = await _memory.GetSectionsAsync(projectId);
            var tasks = sections.FirstOrDefault(s =>
                string.Equals(s.Section, "Current Tasks", StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrWhiteSpace(tasks?.Content) ? null : tasks.Content;
        }
        catch (Exception ex)
        {
            Log.Warn("Pending tasks load failed: " + ex.Message);
            return null;
        }
    }

    private async Task RefreshOpsAsync(string chatId)
    {
        IReadOnlyList<ContextOpRecord> ops;
        try
        {
            ops = await Task.Run(() => _memory.GetOpsAsync(chatId, 10));
        }
        catch (Exception ex)
        {
            Log.Warn("Context history load failed: " + ex.Message);
            return;
        }
        _ops.Clear();
        _ops.AddRange(ops);
        _lastCompactOp = ops.FirstOrDefault();
        RebuildCompactHistory();
    }

    /// <summary>Cheap post-response evaluation; auto-apply runs only when the policy allows it.</summary>
    private async Task EvaluateContextAfterResponseAsync(ChatSession chat)
    {
        try
        {
            if (_current?.Id != chat.Id) return;
            if (!SettingsService.Instance.Current.ContextEngineEnabled)
            {
                RaiseContextState();
                return;
            }

            var history = BuildContextHistory();
            if (history.Count == 0) return;

            var state = _contextState ?? await Task.Run(() => _memory.GetContextStateAsync(chat.Id));
            _contextState = state;

            var assembledTokens = _assembledContext?.TotalTokens
                                  ?? TokenEstimator.EstimateMessages(history.Select(m => m.Content));
            // Never add prompt + total: a total already includes the prompt. Keep the completion
            // count separate and only fall back to the total when it is the sole measurement.
            int measured;
            if (_totalTokens is int total) measured = total;
            else if (_promptTokens > 0 && _completionTokens is int completed) measured = _promptTokens + completed;
            else if (_promptTokens > 0) measured = _promptTokens;
            else measured = 0;
            var used = measured > 0 ? measured : assembledTokens;
            _usedIsMeasured = measured > 0;

            var ordered = history.OrderBy(m => m.Seq).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
            var end = CompactionService.SelectCoverableEnd(ordered, CompactionService.DefaultKeepRecent);
            long? candidate = end > 0 ? ordered[end - 1].Seq : null;
            var summaryBudget = CompactionService.DefaultMaxSummaryTokens;
            var coveredTokens = end > 0
                ? TokenEstimator.EstimateMessages(ordered.Take(end).Select(m => m.Content))
                : 0;
            var freed = Math.Max(0, coveredTokens - summaryBudget);
            var after = Math.Max(0, used - freed);

            var turns = history.Count(m =>
                string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) &&
                m.Seq > (state?.CoveredToSeq ?? 0));

            var settings = SettingsService.Instance.Current;
            var apply = Math.Clamp(settings.CompactApplyPercent, 1, 100) / 100.0;
            var suggest = Math.Clamp(settings.CompactSuggestPercent, 1, 100) / 100.0;
            if (suggest > apply) suggest = apply;

            _contextBudget = ContextBudget.Evaluate(new ContextBudgetInput
            {
                EffectiveContext = EffectiveContext,
                UsedTokens = used,
                SessionTokens = assembledTokens,
                IsStreaming = IsStreaming,
                LastCompactAt = state?.LastCompactAt,
                UserTurnsSinceCompact = turns,
                CurrentCoveredToSeq = state?.CoveredToSeq ?? 0,
                CandidateCoveredToSeq = candidate,
                EstimatedTokensFreed = freed,
                EstimatedTokensAfter = after,
                ReusedTokens = ReusedTokensNow(),
                PromptTokens = _promptTokens,
                PrefillTps = MeasuredPrefillTps(),
                AutoCompactEnabled = settings.AutoCompact,
                SuggestThreshold = suggest,
                PrepareThreshold = Math.Min(ContextBudget.DefaultPrepareThreshold, apply),
                ApplyThreshold = apply
            });
            RaiseContextState();

            if (_contextBudget.AutoApplyAllowed && !IsStreaming && _current?.Id == chat.Id)
                await BeginCompactPreviewAsync(auto: true, applyImmediately: true);
        }
        catch (Exception ex)
        {
            Log.Warn("Context budget evaluation failed: " + ex.Message);
        }
    }

    private async Task BeginCompactPreviewAsync(bool auto = false, bool applyImmediately = false)
    {
        if (_current == null || IsStreaming)
        {
            ContextStatus = L.T("ctx_reason_streaming");
            return;
        }
        if (_isContextBusy) return;

        var chat = _current;
        var history = BuildContextHistory();
        if (history.Count < 2)
        {
            ContextStatus = L.T("ctx_nothing_to_compact");
            return;
        }

        IsContextBusy = true;
        ContextStatus = L.T("ctx_compacting");
        try
        {
            var request = new CompactRequest
            {
                ChatId = chat.Id,
                ProjectId = ProjectIdFor(chat),
                ModelName = _preferredRequestModelId ?? SelectedModel?.Id,
                EffectiveContext = EffectiveContext,
                Messages = history,
                KeepRecent = CompactionService.DefaultKeepRecent,
                ChunkTokens = CompactionService.DefaultChunkTokens,
                MaxSummaryTokens = CompactionService.DefaultMaxSummaryTokens,
                PrefillTps = MeasuredPrefillTps(),
                Busy = IsStreaming,
                Auto = auto,
                State = _contextState
            };
            var plan = await Task.Run(() => _compaction.PreviewAsync(request));

            if (plan.IsNoOp)
            {
                ContextStatus = L.T("ctx_nothing_to_compact");
                return;
            }

            _pendingCompact = plan;
            BuildPreviewSections(plan);
            RaiseContextState();

            if (applyImmediately)
            {
                var applied = await ApplyCompactAsync();
                if (auto && applied) ContextStatus = L.T("ctx_compact_done");
                return;
            }

            ContextStatus = null;
            IsContextPanelOpen = true;
            IsCompactPreviewOpen = true;
        }
        catch (InvalidOperationException ex)
        {
            ContextStatus = ex.Message;
        }
        catch (Exception ex)
        {
            ContextStatus = L.F("ctx_compact_failed", ex.Message);
            Log.Warn("Compaction preview failed: " + ex.Message);
        }
        finally
        {
            IsContextBusy = false;
        }
    }

    private void BuildPreviewSections(CompactPlan plan)
    {
        CompactPreviewSections.Clear();
        foreach (var name in ContextSections.All)
        {
            if (!plan.Sections.TryGetValue(name, out var content) || string.IsNullOrWhiteSpace(content))
                continue;
            CompactPreviewSections.Add(new MemorySectionViewModel { Section = name, Content = content });
        }
    }

    private void CancelCompact()
    {
        _pendingCompact = null;
        IsCompactPreviewOpen = false;
        RaiseContextState();
    }

    /// <summary>Drops a preview whose plan no longer matches the conversation history.</summary>
    private void InvalidatePendingCompact()
    {
        if (_pendingCompact == null) return;
        _pendingCompact = null;
        IsCompactPreviewOpen = false;
        RaiseContextState();
    }

    private async Task<bool> ApplyCompactAsync()
    {
        var plan = _pendingCompact;
        if (plan == null || _current == null || IsStreaming)
        {
            // The plan is no longer applicable (generation started or nothing pending).
            _pendingCompact = null;
            IsCompactPreviewOpen = false;
            RaiseContextState();
            return false;
        }

        IsContextBusy = true;
        var applied = false;
        try
        {
            var result = await Task.Run(() => _compaction.ApplyAsync(plan));
            if (result.State != null) _contextState = result.State;
            _pendingCompact = null;
            IsCompactPreviewOpen = false;
            if (result.Applied)
            {
                ContextStatus = L.T("ctx_compact_done");
                applied = true;
            }
            await RefreshOpsAsync(plan.ChatId);
            await RefreshDigestAsync();
            RaiseContextState();
        }
        catch (Exception ex)
        {
            _pendingCompact = null;
            IsCompactPreviewOpen = false;
            ContextStatus = L.F("ctx_compact_failed", ex.Message);
            Log.Warn("Compaction apply failed: " + ex.Message);
            RaiseContextState();
        }
        finally
        {
            IsContextBusy = false;
        }
        return applied;
    }

    private async Task UndoCompactAsync()
    {
        if (_current == null || IsStreaming) return;

        IsContextBusy = true;
        try
        {
            var result = await Task.Run(() => _compaction.UndoAsync(_current.Id));
            if (result.Restored)
            {
                if (result.State != null) _contextState = result.State;
                ContextStatus = L.T("ctx_undone");
                await RefreshOpsAsync(_current.Id);
                await RefreshDigestAsync();
            }
            else
            {
                ContextStatus = L.T("ctx_undo_failed");
            }
            RaiseContextState();
        }
        catch (Exception ex)
        {
            ContextStatus = L.F("ctx_compact_failed", ex.Message);
            Log.Warn("Compaction undo failed: " + ex.Message);
        }
        finally
        {
            IsContextBusy = false;
        }
    }

    private async Task RefreshDigestAsync()
    {
        if (_current == null) return;
        try
        {
            var chat = _current;
            var projectId = ProjectIdFor(chat);
            var digest = await Task.Run(() => _memory.BuildDigestAsync(projectId, 800));
            var state = await Task.Run(() => _memory.GetContextStateAsync(chat.Id));
            var tasks = await Task.Run(() => LoadPendingTasksAsync(projectId));
            _memoryDigest = digest;
            _contextState = state ?? _contextState;
            _pendingTasks = tasks;
        }
        catch (Exception ex)
        {
            Log.Warn("Context digest refresh failed: " + ex.Message);
        }
    }

    private async Task OpenMemoryAsync()
    {
        if (_current == null) return;

        IsContextBusy = true;
        MemoryStatus = null;
        try
        {
            var sections = await Task.Run(() => _memory.GetSectionsAsync(ProjectIdFor(_current)));
            MemorySections.Clear();
            _memoryOriginal.Clear();
            foreach (var section in sections)
            {
                MemorySections.Add(new MemorySectionViewModel
                {
                    Section = section.Section,
                    Content = section.Content
                });
                _memoryOriginal[section.Section] = section.Content;
            }
            IsMemoryOpen = true;
            IsContextPanelOpen = true;
        }
        catch (Exception ex)
        {
            MemoryStatus = ex.Message;
            Log.Warn("Project memory load failed: " + ex.Message);
        }
        finally
        {
            IsContextBusy = false;
        }
    }

    private async Task SaveMemoryAsync()
    {
        if (_current == null) return;

        IsContextBusy = true;
        try
        {
            var projectId = ProjectIdFor(_current);
            var refs = new[] { "chat:" + _current.Id };
            foreach (var section in MemorySections)
            {
                _memoryOriginal.TryGetValue(section.Section, out var original);
                if (string.Equals(original ?? "", section.Content, StringComparison.Ordinal)) continue;
                await Task.Run(() => _memory.PutSectionAsync(projectId, section.Section, section.Content, refs));
                _memoryOriginal[section.Section] = section.Content;
            }
            MemoryStatus = L.T("ctx_memory_saved");
            await RefreshDigestAsync();
            RaiseContextState();
        }
        catch (Exception ex)
        {
            MemoryStatus = L.F("ctx_memory_save_failed", ex.Message);
            Log.Warn("Project memory save failed: " + ex.Message);
        }
        finally
        {
            IsContextBusy = false;
        }
    }

    private void OpenFullHistory()
    {
        IsContextPanelOpen = false;
        IsCompactPreviewOpen = false;
        IsMemoryOpen = false;
        ScrollToTopRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RequestScrollToEnd() => ScrollToEndRequested?.Invoke(this, EventArgs.Empty);
}
