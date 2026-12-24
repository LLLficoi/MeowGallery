using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PicViewer.Core;
using PicViewer.Core.Imaging;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;
using PicViewer.Core.Storage;

namespace PicViewer.ViewModels;

public sealed partial class AppViewModel : ObservableObject, IDisposable
{
    private const double CardWidth = 204;
    private const double CardGap = 14;
    private const double ScrollbarReserve = 20;
    private const int PreviewMaxDimension = 1100;
    private const int LightboxMaxDimension = 2600;

    private readonly AppPaths _paths;
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;
    private LibraryService _library;
    private readonly ThumbnailService _thumbnails;
    private readonly PreviewService _previews;
    private readonly Dispatcher _dispatcher;
    private readonly BootstrapStore _bootstrapStore = new();
    private readonly SemaphoreSlim _storageGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, PhotoItemViewModel> _vmsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, HashSet<int>> _tagFilters = new();
    private readonly Dictionary<int, HashSet<string>> _openTagFilters = new();
    private Dictionary<Guid, Dictionary<int, List<ImageTagAssignment>>> _tagAssignmentsByImage = new();
    private Dictionary<Guid, Dictionary<int, List<ImageOpenTagAssignment>>> _openTagAssignmentsByImage = new();
    private readonly Dictionary<Guid, ImageRecord> _recordsById = new();
    private readonly ObservableCollection<AlbumCardViewModel> _albumCards = new();
    private readonly ObservableCollection<AlbumCandidateSummaryViewModel> _pendingCandidateCards = new();
    private bool _isAlbumsContent;
    private AlbumCardViewModel? _selectedAlbumCard;
    private Guid? _openAlbumId;
    private Guid? _reviewingCandidateId;
    private AlbumCandidate? _reviewingCandidate;
    private readonly List<Guid> _candidateDraftMembers = new();
    private Guid _candidateDraftCover;
    private CoverSource _candidateDraftCoverSource;
    private string _albumRenameDraft = string.Empty;
    private string? _lastGallerySelectedPath;
    private AlbumDiscoveryService? _discoveryService;
    private CancellationTokenSource? _discoveryCts;
    private bool _isDiscoveryRunning;
    private bool _isDiscoveryExecuting;
    private bool _discoveryIndeterminate;
    private string _discoveryStatusText = string.Empty;
    private double _discoveryProgressValue;
    private readonly IAiCredentialStore _aiCredentialStore = new WindowsCredentialStore();
    private readonly AiLocalStateStore _aiLocalState = new();
    private readonly SemaphoreSlim _aiLifecycleGate = new(1, 1);
    private AiWorkerHost? _aiWorkerHost;
    private AiTagQueueService? _aiQueue;
    private bool _isAiQueuePolling;
    private HashSet<Guid> _aiQueuedImageIds = new();
    private string _aiQueueStatusText = "AI 标签队列：空闲";
    private string _aiQueuePerformanceText = "速度：等待估算 · 成功率：— · 预计剩余：等待估算";
    private bool _isAiTagUpdateRunning;
    private string _aiTagUpdateStatusText = string.Empty;
    private double _aiTagUpdateProgressValue;
    private bool _isAiTagUpdateIndeterminate;
    private int _aiQueueVisualRefreshRequested;
    private int _aiQueueVisualRefreshRunning;
    private string _dshCliStatusText = "AI worker：未检测";
    private string _aiCredentialStatusText = "本机 Key：未检测";
    private readonly HashSet<Guid> _batchSelectedIds = new();
    private bool _isBatchMode;

    private List<ImageRecord> _records = new();
    private List<PhotoItemViewModel> _displayPhotos = new();
    private HashSet<Guid> _displayPhotoIds = new();
    private List<PhotoRowViewModel> _rows = new();
    private int _columns = 4;
    private string? _selectedSourcePath;
    private PhotoItemViewModel? _selectedPhoto;

    private PhotoSortField _sortField;
    private bool _sortDescending;
    private GalleryViewMode _viewMode;

    private bool _isScanning;
    private bool _scanIndeterminate;
    private string _scanStatus = string.Empty;
    private double _scanProgressValue;

    private BitmapSource? _previewImage;
    private bool _isPreviewLoading;
    private bool _hasPreviewError;
    private CancellationTokenSource? _previewCts;

    private BitmapSource? _lightboxImage;
    private bool _isLightboxOpen;
    private bool _isLightboxLoading;
    private CancellationTokenSource? _lightboxCts;

    private string _toastMessage = string.Empty;
    private bool _isToastVisible;
    private CancellationTokenSource? _toastCts;

    private string _cacheSummary = "正在统计本地缓存…";
    private long _lastCacheVersion = -1;
    private int _statsRefreshInFlight;
    private string? _startupNotice;
    private bool _isStorageReady;
    private bool _isRelocating;
    private bool _isBackgroundCheckPending;
    private bool _hasStorageError;
    private bool _isEnglishTagDisplay;
    private bool _isTagEditorExpanded;
    private string _storageErrorTitle = string.Empty;
    private string _storageErrorDetails = string.Empty;
    private string _storageOperationMessage = string.Empty;
    private CancellationTokenSource? _backgroundCheckCts;
    private bool _disposed;

    public AppViewModel(AppPaths paths, AppSettings settings)
    {
        _paths = paths;
        _settings = settings;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _settingsStore = new SettingsStore(paths, _aiCredentialStore);

        _sortField = Enum.IsDefined(settings.SortField) ? settings.SortField : PhotoSortField.ModifiedDate;
        _sortDescending = settings.SortDescending;
        _viewMode = Enum.IsDefined(settings.ViewMode) ? settings.ViewMode : GalleryViewMode.Grid;
        _selectedSourcePath = string.IsNullOrWhiteSpace(settings.SelectedSource) ? null : settings.SelectedSource;
        _isEnglishTagDisplay = (settings.TagDisplayLanguage ?? string.Empty)
            .StartsWith("en", StringComparison.OrdinalIgnoreCase);

        _library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        _library.ProgressChanged += OnLibraryProgress;
        _thumbnails = new ThumbnailService(paths.ThumbnailCacheDirectory);
        _previews = new PreviewService();
    }

    public ObservableCollection<SourceFilterViewModel> Sources { get; } = new();
    public ObservableCollection<TagFilterTypeViewModel> TagFilters { get; } = new();
    public ObservableCollection<TagTypeViewModel> SelectedPhotoTags { get; } = new();
    public ObservableCollection<TagTypeViewModel> AppliedPhotoTags { get; } = new();
    public bool HasActiveTagFilters => _tagFilters.Count > 0 || _openTagFilters.Count > 0;

    public IReadOnlyList<BatchActionViewModel> BatchActions { get; } = new[]
    {
        new BatchActionViewModel(
            "update-ai-tags", "更新 AI 标签", "\uE72C", false,
            "按当前策略刷新选中的 {0} 张图片的可写 AI 标签（人工 · Override 保持不变）。"),
        new BatchActionViewModel(
            "fill-ai-tags", "补全缺失标签", "\uE710", false,
            "仅补全选中的 {0} 张图片中缺失或过期的 AI 标签（有效 AI“无”视为已填，人工 · Override 保持不变）。"),
        new BatchActionViewModel(
            "refresh-ai-visual", "重新识别画面", "\uE72C", false,
            "强制重新识别选中的 {0} 张图片的画面标签（封闭类型与 IP/角色，不补查来源）。"),
        new BatchActionViewModel(
            "research-ai-sources", "深度研究来源", "\uE721", false,
            "仅对选中的 {0} 张图片联网研究 Coser、来源平台、原帖和官方 CG 套图链接。"),
        new BatchActionViewModel(
            "retry-ai-failed", "重试失败阶段", "\uE72B", false,
            "仅重试选中的 {0} 张图片中失败的 AI 阶段，不重复已成功阶段。"),
        new BatchActionViewModel(
            "delete-from-library", "从图库删除", "\uE74D", true,
            "仅从图库删除这 {0} 张图片，不会删除或修改原文件。\n\n来自文件夹来源的图片之后 F5 校对不会恢复（写入排除记录）；单文件来源会一并移除。\n\n继续？")
    };

    public bool AutoTagOnImport
    {
        get => _settings.AutoTagOnImport;
        set
        {
            if (_settings.AutoTagOnImport == value)
            {
                return;
            }

            _settings.AutoTagOnImport = value;
            SaveSettingsSafe();
            OnPropertyChanged();
            if (!value)
            {
                _ = CancelQueuedAutoImportRunsAsync();
            }
        }
    }

    public bool UseDeepSeekResearchWorker =>
        string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase);

    public bool UseDshCliWorker =>
        string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase);

    public string CurrentAiEngine => _settings.AiTaggingEngine;

    public AiConnectionProfile? ActiveAiProfileSnapshot => _settings.GetActiveAiProfile()?.Clone();

    public IReadOnlyList<AiConnectionProfile> AiProfilesSnapshot =>
        _settings.AiProfiles.Select(p => p.Clone()).ToList();

    public string AiCredentialStatusText
    {
        get => _aiCredentialStatusText;
        private set => SetProperty(ref _aiCredentialStatusText, value);
    }

    public string AiEngineSummaryText
    {
        get
        {
            if (string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
            {
                return $"当前引擎：DSH CLI（兼容模式）· 模型 {_settings.AiDshModel}。将读取当前 DSH 登录；" +
                       "不会读取或发送其他 AI 连接的本机 Key。";
            }

            if (!string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
            {
                return $"未知 AI 引擎“{_settings.AiTaggingEngine}”，等待在模型连接中选择；队列保持等待，不会自动发送。";
            }

            return "当前引擎：内置 API · " + AiStrategyDisclosure;
        }
    }

    private AiConnectionProfile? PrimaryTaggingProfile => UseDshCliWorker ? null :
        _settings.GetEffectiveTaggingStrategy() == AiTaggingStrategies.Deep
            ? _settings.GetResearchAiProfile()
            : _settings.GetVisualAiProfile();

    public string AiStrategyDisclosure => AiTaggingStrategyRules.BuildDisclosure(_settings);

    public string AiMigrationWarning
    {
        get
        {
            if (_settings.AiMigrationPending || _settings.AiMigrationNeedsCustomEndpointConfirmation ||
                _settings.AiMigrationConflict)
            {
                return _settings.AiMigrationError ??
                       "旧版 DeepSeek API Key 迁移尚未完成；旧设置文件可能仍含明文 Key，AI 任务不会启动。";
            }

            return string.Empty;
        }
    }

    public bool HasAiMigrationWarning => !string.IsNullOrEmpty(AiMigrationWarning);
    public bool DshCredentialCopyExists => DshCredentialCopyService.HasAppPrivateCopy(_paths.StoreRoot);
    public string DshCredentialCopyWarning => DshCredentialCopyExists
        ? "在便携数据目录发现旧版 DSH 应用私有凭据副本（ai-bridge/dsh-cli/home/.credentials.yaml）；" +
          "便携目录可能仍包含旧登录信息。可仅清理这个应用副本，不会触碰你原有的 DSH_HOME。"
        : string.Empty;

    public string AiAutoTagHint =>
        "开启后只对首次进入图库的新图片生成 AI 任务，具体上传目标见下方引擎说明。" +
        "已有图片可通过批量选择或右键更新。人工值不会被覆盖，关闭开关会取消待处理的自动导入任务。";

    public string BuildAiSubmissionConfirmation(int imageCount, string fileName)
        => BuildAiOperationConfirmation(imageCount, fileName, AiTagOperations.Update);

    public string BuildAiBatchConfirmation(int imageCount)
        => BuildAiOperationConfirmation(imageCount, null, AiTagOperations.Update);

    public string BuildAiOperationConfirmation(int imageCount, string? fileName, string operationKind)
    {
        var actionName = AiTagOperations.DisplayName(operationKind);
        var target = string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase)
            ? "本机 DSH CLI 兼容模式（仅支持按策略更新，每任务最多 4 张）"
            : AiTaggingStrategyRules.BuildDisclosure(_settings, operationKind);
        var scope = operationKind switch
        {
            AiTagOperations.FillMissing => "只填写缺失或过期的标签；有效 AI“无”与人工值保持不变。",
            AiTagOperations.VisualRefresh => "只重新识别封闭类型与公开的 IP/角色，不补查来源。",
            AiTagOperations.ResearchSources => "只联网研究 Coser、来源平台、原帖和官方 CG 套图链接，不重跑画面识别。",
            _ => "按当前策略刷新可写标签；人工值保持不变。"
        };
        if (operationKind != AiTagOperations.VisualRefresh &&
            (_settings.AiTaggingEngine == AiEngines.DshCli || operationKind == AiTagOperations.ResearchSources ||
             _settings.GetEffectiveTaggingStrategy() != AiTaggingStrategies.Quick))
        {
            var options = SourceTools.Current;
            var uploads = new List<string>();
            if (options.SauceNao && SourceTools.HasKey(SourceTools.Sauce)) uploads.Add(SourceTools.Sauce);
            if (options.GoogleVision && SourceTools.HasKey(SourceTools.Google)) uploads.Add(SourceTools.Google);
            if (uploads.Count > 0)
                target += $"\n额外反搜会向 {string.Join("、", uploads)} 发送去元数据的缩略图，可能产生费用。";
            var readers = new[] { "微博", "X", "Pixiv", "Bilibili", "小红书" }.Where(options.CanRead).ToList();
            target += readers.Count == 0
                ? "\n未启用平台读取。新原帖仅保留为候选，可在「图片溯源工具」开启核验。"
                : $"\n{(options.AutoApply ? "核验配图与发布者后自动收录" : "原帖仅供审阅")}。已启用读取 {string.Join("、", readers.Select(s => s == "X" ? "X（FxTwitter）" : s))}。";
        }
        var subject = string.IsNullOrWhiteSpace(fileName)
            ? $"选中的 {imageCount} 张图片"
            : $"“{fileName}”";
        return $"对{subject}执行“{actionName}”。\n\n{scope}\n人工值（包括“无”）和原图保持不变。\n\n目标与状态：\n{target}\n\n继续？";
    }

    private AppSettings CreateAiSettingsSnapshot()
    {
        var snapshot = new AppSettings
        {
            AiSettingsVersion = _settings.AiSettingsVersion,
            AiTaggingEngine = _settings.AiTaggingEngine,
            ActiveAiProfileId = _settings.ActiveAiProfileId,
            AiProfiles = _settings.AiProfiles.Select(p => p.Clone()).ToList(),
            AiDshExecutable = _settings.AiDshExecutable,
            AiDshInstallDirectory = _settings.AiDshInstallDirectory,
            AiDshHome = _settings.AiDshHome,
            AiDshProvider = _settings.AiDshProvider,
            AiDshModel = _settings.AiDshModel,
            AiDshReasoningEffort = _settings.AiDshReasoningEffort,
            AiDshTimeoutSeconds = _settings.AiDshTimeoutSeconds,
            AiDshUseStoredAuth = _settings.AiDshUseStoredAuth,
            AiTaggingStrategy = _settings.AiTaggingStrategy,
            AiVisualProfileId = _settings.AiVisualProfileId,
            AiResearchProfileId = _settings.AiResearchProfileId,
            AiSmartRecheckCoser = _settings.AiSmartRecheckCoser,
            AiSmartRecheckSourcePlatform = _settings.AiSmartRecheckSourcePlatform,
            AiSmartRecheckSourceUrl = _settings.AiSmartRecheckSourceUrl,
            AiSmartSetAcceleration = _settings.AiSmartSetAcceleration,
            AiMaxConcurrency = _settings.AiMaxConcurrency,
            AiMigrationPending = _settings.AiMigrationPending,
            AiMigrationNeedsCustomEndpointConfirmation = _settings.AiMigrationNeedsCustomEndpointConfirmation,
            AiMigrationConflict = _settings.AiMigrationConflict,
            AiMigrationError = _settings.AiMigrationError,
            AiMigrationCustomEndpoint = _settings.AiMigrationCustomEndpoint
        };
        return snapshot;
    }

    private void NotifyAiProperties()
    {
        OnPropertyChanged(nameof(UseDeepSeekResearchWorker));
        OnPropertyChanged(nameof(UseDshCliWorker));
        OnPropertyChanged(nameof(CurrentAiEngine));
        OnPropertyChanged(nameof(ActiveAiProfileSnapshot));
        OnPropertyChanged(nameof(AiProfilesSnapshot));
        OnPropertyChanged(nameof(AiCredentialStatusText));
        OnPropertyChanged(nameof(AiEngineSummaryText));
        OnPropertyChanged(nameof(AiMigrationWarning));
        OnPropertyChanged(nameof(HasAiMigrationWarning));
        OnPropertyChanged(nameof(DshCredentialCopyExists));
        OnPropertyChanged(nameof(DshCredentialCopyWarning));
        OnPropertyChanged(nameof(AiAutoTagHint));
        OnPropertyChanged(nameof(DshCliStatusText));
        OnPropertyChanged(nameof(AiQueueStatusText));
        OnPropertyChanged(nameof(AiQueuePerformanceText));
        OnPropertyChanged(nameof(IsAiTagUpdateRunning));
        OnPropertyChanged(nameof(AiTagUpdateStatusText));
        OnPropertyChanged(nameof(AiTagUpdateProgressValue));
        OnPropertyChanged(nameof(IsAiTagUpdateIndeterminate));
        OnPropertyChanged(nameof(AiStrategyDisclosure));
        OnPropertyChanged(nameof(SelectedPhotoAiPending));
    }

    /// <summary>
    /// Display language for tag type/value labels in the side filter, right tag panel and source
    /// badges. Storage keys are always English; Chinese and optional English labels come from the
    /// active tag library. This is a label-language preference only (not a full app localization).
    /// </summary>
    public bool IsEnglishTagDisplay
    {
        get => _isEnglishTagDisplay;
        set
        {
            if (_isEnglishTagDisplay == value)
            {
                return;
            }

            _isEnglishTagDisplay = value;
            _settings.TagDisplayLanguage = value ? "en-US" : "zh-CN";
            SaveSettingsSafe();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsChineseTagDisplay));
            OnPropertyChanged(nameof(TagFilterHeader));
            OnPropertyChanged(nameof(ClearTagFiltersText));
            OnPropertyChanged(nameof(TagPanelTitle));
            OnPropertyChanged(nameof(TagDetailsButtonText));
            OnPropertyChanged(nameof(AiTagPendingLabel));
            var selectedPath = _selectedPhoto?.Record.FilePath;
            RebuildTagFilters();
            RefreshSelectedPhotoTags();
            RebuildProjection(selectedPath);
            NotifyEmptyState();
        }
    }

    public bool IsChineseTagDisplay
    {
        get => !_isEnglishTagDisplay;
        set => IsEnglishTagDisplay = !value;
    }

    public string TagFilterHeader => _isEnglishTagDisplay ? "Tag filters" : "标签筛选";
    public string ClearTagFiltersText => _isEnglishTagDisplay ? "Clear" : "清除";
    public string TagPanelTitle => _isEnglishTagDisplay ? "Tags" : "标签";
    public bool IsTagEditorExpanded
    {
        get => _isTagEditorExpanded;
        set
        {
            if (SetProperty(ref _isTagEditorExpanded, value))
            {
                OnPropertyChanged(nameof(TagDetailsButtonText));
            }
        }
    }

    public string TagDetailsButtonText => _isTagEditorExpanded
        ? (_isEnglishTagDisplay ? "Hide tag details" : "收起标签详情")
        : (_isEnglishTagDisplay ? "View tag details" : "查看标签详情");

    public void ToggleTagDetails() => IsTagEditorExpanded = !IsTagEditorExpanded;

    public string AiTagPendingLabel => _isEnglishTagDisplay ? "AI tagging is queued for this photo…" : "AI 标签任务等待中…";

    private string TypeDisplayName(TagTypeDefinition type)
        => _isEnglishTagDisplay ? type.NameEnOrKey : (string.IsNullOrWhiteSpace(type.Name) ? type.Key : type.Name);

    private string ValueDisplayName(TagValueDefinition value)
        => _isEnglishTagDisplay ? value.NameEnOrKey : (string.IsNullOrWhiteSpace(value.Name) ? value.Key : value.Name);

    public string AiQueueStatusText
    {
        get => _aiQueueStatusText;
        private set => SetProperty(ref _aiQueueStatusText, value);
    }

    public string AiQueuePerformanceText
    {
        get => _aiQueuePerformanceText;
        private set => SetProperty(ref _aiQueuePerformanceText, value);
    }

    public bool IsAiTagUpdateRunning
    {
        get => _isAiTagUpdateRunning;
        private set => SetProperty(ref _isAiTagUpdateRunning, value);
    }

    public string AiTagUpdateStatusText
    {
        get => _aiTagUpdateStatusText;
        private set => SetProperty(ref _aiTagUpdateStatusText, value);
    }

    public double AiTagUpdateProgressValue
    {
        get => _aiTagUpdateProgressValue;
        private set => SetProperty(ref _aiTagUpdateProgressValue, value);
    }

    public bool IsAiTagUpdateIndeterminate
    {
        get => _isAiTagUpdateIndeterminate;
        private set => SetProperty(ref _isAiTagUpdateIndeterminate, value);
    }

    public string AiBridgeDirectoryDisplay => Path.Combine(_paths.StoreRoot, "ai-bridge");
    public string DshCliStatusText
    {
        get => _dshCliStatusText;
        private set => SetProperty(ref _dshCliStatusText, value);
    }
    public bool SelectedPhotoAiPending =>
        _selectedPhoto is not null && _aiQueuedImageIds.Contains(_selectedPhoto.Record.ImageId);

    public bool IsBatchMode => _isBatchMode;
    public bool IsBatchActionBarVisible => _isBatchMode;
    public string BatchModeButtonText => _isBatchMode ? "退出批量" : "批量选择";
    public int BatchSelectedCount => _batchSelectedIds.Count;
    public bool HasBatchSelection => _batchSelectedIds.Count > 0;
    public bool CanCreateAlbumFromSelection => _batchSelectedIds.Count >= 2;
    public bool CanAddSelectionToAlbum => _batchSelectedIds.Count >= 1 && _library.Albums.Count > 0;
    public bool CanRecognizeSelection => _batchSelectedIds.Count >= 2 ||
        (_batchSelectedIds.Count == 1 && _library.Albums.Count > 0);
    public string BatchSelectionCountText => $"已选 {_batchSelectedIds.Count} 张";

    public IReadOnlyList<AlbumCardViewModel> AlbumCards => _albumCards;
    public IReadOnlyList<AlbumCandidateSummaryViewModel> PendingCandidates => _pendingCandidateCards;
    public bool IsAlbumsContent
    {
        get => _isAlbumsContent;
        set
        {
            if (value)
            {
                SetContentMode(true);
            }
        }
    }

    public bool IsGalleryContent
    {
        get => !_isAlbumsContent;
        set
        {
            if (value)
            {
                SetContentMode(false);
            }
        }
    }

    public bool IsAlbumsHomeView => _isAlbumsContent && _openAlbumId is null && _reviewingCandidateId is null;
    public bool IsAlbumOpen => _isAlbumsContent && _openAlbumId is not null && _reviewingCandidateId is null;
    public bool IsCandidateReviewOpen => _isAlbumsContent && _reviewingCandidateId is not null;
    public bool IsAlbumsEmptyVisible => IsAlbumsHomeView && _albumCards.Count == 0 &&
                                        _pendingCandidateCards.Count == 0 && !IsScanning && !_isRelocating && !_hasStorageError;
    public bool IsInspectorEmptyVisible => IsPhotoInspectorVisible && !HasSelection;
    public bool IsPhotoDetailsVisible => IsPhotoInspectorVisible && HasSelection;
    public bool CanMoveSelectedAlbumMemberUp =>
        IsAlbumOpen && OpenAlbum is { } album2 && _selectedPhoto is { } p2 &&
        album2.ImageIds.ToList().IndexOf(p2.Record.ImageId) > 0;
    public bool CanMoveSelectedAlbumMemberDown =>
        IsAlbumOpen && OpenAlbum is { } album2 && _selectedPhoto is { } p2 &&
        album2.ImageIds.ToList().IndexOf(p2.Record.ImageId) is var idx && idx >= 0 &&
        idx < album2.ImageIds.Length - 1;
    public bool ShowPhotoGrid => !IsAlbumsHomeView && IsGridView;
    public bool ShowPhotoList => !IsAlbumsHomeView && IsListView;
    public bool ShowAlbumGrid => IsAlbumsHomeView && IsGridView;
    public bool ShowAlbumList => IsAlbumsHomeView && IsListView;
    public bool CanUseBatchMode => IsGalleryContent || IsAlbumOpen;
    public AlbumCardViewModel? SelectedAlbumCard => _selectedAlbumCard;
    public bool IsAlbumPreviewVisible => IsAlbumsHomeView && _selectedAlbumCard is not null;
    public bool IsPhotoInspectorVisible => !IsAlbumPreviewVisible && !IsCandidateReviewOpen;
    public string SelectedAlbumName => _selectedAlbumCard?.Name ?? string.Empty;
    public string SelectedAlbumCountText => _selectedAlbumCard is null ? string.Empty
        : _selectedAlbumCard.IsFiltered
            ? $"当前筛选命中 {_selectedAlbumCard.MatchedCount} / 共 {_selectedAlbumCard.TotalCount} 张"
            : $"共 {_selectedAlbumCard.TotalCount} 张";
    public string SelectedAlbumCoverSourceLabel => _selectedAlbumCard?.CoverSourceLabel ?? string.Empty;
    public bool HasAlbumFilteredMembers => _selectedAlbumCard?.IsFiltered == true;
    public string OpenSelectedAlbumButtonText => HasAlbumFilteredMembers ? "查看整套" : "打开相册集";
    public PhotoAlbum? OpenAlbum => _openAlbumId is { } id ? _library.FindAlbum(id) : null;
    public bool IsSelectedPhotoAlbumMember =>
        OpenAlbum is { } album && _selectedPhoto is { } photo && album.ImageIds.Contains(photo.Record.ImageId);
    public bool IsSelectedPhotoAlbumCover =>
        OpenAlbum is { } album && _selectedPhoto is { } photo && album.CoverImageId == photo.Record.ImageId;
    public string OpenAlbumCountText => OpenAlbum is { } album ? $"{album.ImageIds.Length} 张" : string.Empty;
    public string OpenAlbumCoverSourceLabel => OpenAlbum is { } album
        ? $"{AlbumCardViewModel.FormatCoverSource(album.CoverSource)}（{CoverPropertyName(album.CoverSource)}）"
        : string.Empty;
    public string AlbumRenameDraft
    {
        get => _albumRenameDraft;
        set => SetProperty(ref _albumRenameDraft, value);
    }
    public string PendingCandidatesButtonText => $"待确认 {_pendingCandidateCards.Count}";
    public bool HasPendingCandidates => _pendingCandidateCards.Count > 0;
    public bool IsCandidateReviewOpenInspector => IsCandidateReviewOpen;
    private bool ReviewingAddition => _reviewingCandidate?.IsAddition == true;
    public bool CanChooseCandidateCover => !ReviewingAddition;
    public string CandidateConfirmText => ReviewingAddition ? "确认加入相册集" : "确认创建相册集";
    public string CandidateReviewHint => ReviewingAddition
        ? "只显示待加入的新图，可剔除或调整顺序。忽略不会改变原相册集。"
        : "可剔除误入图片、调整顺序或改封，确认后才会创建相册集。";
    public string CandidateReviewTitle => ReviewingAddition ? "待追加图片" : "待确认套图";
    public string CandidateReviewCountText => _candidateDraftMembers.Count == 0 ? string.Empty : $"{_candidateDraftMembers.Count} 张";
    public string CandidateReviewConfidenceText => _reviewingCandidate is null
        ? string.Empty
        : $"置信度 {Math.Round(_reviewingCandidate.Confidence * 100)}%";
    public string CandidateReviewEvidenceText => _reviewingCandidate is null
        ? string.Empty
        : _reviewingCandidate.Evidence.Length == 0
            ? "模型未给出具体依据"
            : string.Join(" · ", _reviewingCandidate.Evidence.Select(FormatEvidence));
    public string CandidateReviewOverlapText
    {
        get
        {
            if (_reviewingCandidate is null)
            {
                return string.Empty;
            }

            if (_reviewingCandidate.TargetAlbumId is { } id)
            {
                var album = _library.FindAlbum(id);
                return album?.Revision == _reviewingCandidate.TargetRevision && album != null
                    ? $"加入「{album.Name}」 · 原有 {album.ImageIds.Length} 张"
                    : "原相册集已变更，请忽略此建议并重新识别。";
            }

            var overlaps = _library.GetOverlappingAlbums(_reviewingCandidate.ImageIds);
            return overlaps.Count == 0
                ? "与现有相册集无重叠"
                : "与现有相册集部分重叠：" + string.Join("、", overlaps.Take(4).Select(a => $"「{a.Name}」")) +
                  (overlaps.Count > 4 ? $" 等 {overlaps.Count} 个" : string.Empty);
        }
    }
    public string CandidateReviewCoverLabel => ReviewingAddition ? "保留原相册集的顺序和封面" : _candidateDraftCoverSource switch
    {
        CoverSource.Manual => "人工选择的封面",
        CoverSource.AI => "AI 建议封面",
        _ => "临时封面（未完成 AI 选封）"
    };
    public bool CanSetSelectedCandidateCover =>
        IsCandidateReviewOpen && !ReviewingAddition && _selectedPhoto is { } selectedCandidatePhoto &&
        _candidateDraftMembers.Contains(selectedCandidatePhoto.Record.ImageId);
    public bool CanRemoveSelectedCandidateMember =>
        IsCandidateReviewOpen && _candidateDraftMembers.Count > (_reviewingCandidate?.MinimumMembers ?? 2) && HasSelection;
    public bool CanMoveSelectedCandidateMemberUp =>
        IsCandidateReviewOpen && SelectedCandidateMemberIndex > 0;
    public bool CanMoveSelectedCandidateMemberDown =>
        IsCandidateReviewOpen && SelectedCandidateMemberIndex >= 0 &&
        SelectedCandidateMemberIndex < _candidateDraftMembers.Count - 1;
    private int SelectedCandidateMemberIndex => _selectedPhoto is null
        ? -1
        : _candidateDraftMembers.IndexOf(_selectedPhoto.Record.ImageId);

    public bool IsDiscoveryRunning
    {
        get => _isDiscoveryRunning;
        private set => SetProperty(ref _isDiscoveryRunning, value);
    }

    public string DiscoveryStatusText
    {
        get => _discoveryStatusText;
        private set => SetProperty(ref _discoveryStatusText, value);
    }

    public double DiscoveryProgressValue
    {
        get => _discoveryProgressValue;
        private set => SetProperty(ref _discoveryProgressValue, value);
    }

    public bool HasDiscoveryProgress => _isDiscoveryRunning && !_discoveryIndeterminate;
    public bool IsDiscoveryIndeterminate => _isDiscoveryRunning && _discoveryIndeterminate;

    public IReadOnlyList<PhotoItemViewModel> Photos => _displayPhotos;
    public IReadOnlyList<PhotoRowViewModel> Rows => _rows;
    public PhotoItemViewModel? SelectedPhoto => _selectedPhoto;

    public string StartupNotice => _startupNotice ?? string.Empty;

    public bool IsStorageReady => _isStorageReady && !_hasStorageError;
    public bool HasStorageError => _hasStorageError;
    public string StorageErrorTitle => _storageErrorTitle;
    public string StorageErrorDetails => _storageErrorDetails;
    public bool IsRelocating => _isRelocating;
    public string StorageOperationMessage
    {
        get => _storageOperationMessage;
        private set => SetProperty(ref _storageOperationMessage, value);
    }

    public string DataLocationDisplay => _paths.StoreRoot;
    public string DataLocationKindDisplay => _paths.IsIsolatedSession
        ? "临时/隔离数据位置"
        : _paths.IsUsingConfiguredStore ? "用户指定的数据位置" : "默认数据位置";
    public string StoreIdDisplay => _library.StoreId == Guid.Empty ? "尚未建立数据区" : _library.StoreId.ToString("N")[..12];
    public string StoreRevisionDisplay => _library.IsInitialized ? $"修订 {_library.StoreRevision}" : "—";
    public string PreviousStoreDisplay => _paths.Bootstrap?.PreviousStore ?? string.Empty;
    public bool CanRestorePreviousStore =>
        !_paths.IsIsolatedSession &&
        !string.IsNullOrWhiteSpace(_paths.Bootstrap?.PreviousStore) &&
        !string.Equals(_paths.Bootstrap!.PreviousStore, _paths.StoreRoot, StringComparison.OrdinalIgnoreCase) &&
        StoreDescriptorStore.IsValidStore(_paths.Bootstrap.PreviousStore);

    public StartupCheckMode StartupMode
    {
        get => _settings.StartupCheckMode;
        set
        {
            if (_settings.StartupCheckMode == value)
            {
                return;
            }

            _settings.StartupCheckMode = value;
            if (value != StartupCheckMode.Background)
            {
                CancelBackgroundCheck();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsStartupBackgroundMode));
            OnPropertyChanged(nameof(IsStartupManualMode));
            OnPropertyChanged(nameof(IsStartupAlwaysMode));
            SaveSettingsSafe();
        }
    }

    public bool IsStartupBackgroundMode
    {
        get => StartupMode == StartupCheckMode.Background;
        set { if (value) StartupMode = StartupCheckMode.Background; }
    }

    public bool IsStartupManualMode
    {
        get => StartupMode == StartupCheckMode.Manual;
        set { if (value) StartupMode = StartupCheckMode.Manual; }
    }

    public bool IsStartupAlwaysMode
    {
        get => StartupMode == StartupCheckMode.Always;
        set { if (value) StartupMode = StartupCheckMode.Always; }
    }

    public int CurrentColumns => _columns;
    public int RowIndexForCurrentSelection =>
        _selectedPhoto is null ? -1 : _selectedPhoto.DisplayIndex / Math.Max(1, _columns);

    // ---------------------------------------------------------------------
    // Lifecycle
    // ---------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        await _storageGate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            CancelBackgroundCheck();
            CancelAlbumDiscoveryInternal(resetImmediately: true);
            DisposeDiscoveryService();
            await StopAiQueueCoreAsync().ConfigureAwait(true);
            DetachLibrary(_library);
            _library = new LibraryService(_paths, new WindowsPropertyMetadataReader());
            _library.ProgressChanged += OnLibraryProgress;
            SetStorageError(null);
            _isStorageReady = false;
            try
            {
                await _library.InitializeAsync(_lifetimeCts.Token);
                _isStorageReady = true;
                _startupNotice = _library.StartupRecoveryNotice ?? _paths.BootstrapNotice;
                _thumbnails.SetCacheDirectory(_paths.ThumbnailCacheDirectory);
                RefreshFromLibrary(null);
                await RefreshCacheStatsAsync(force: true);
                NotifyEmptyState();
                NotifyStorageProperties();
                await InitializeAiQueueAsync();
            }
            catch (Exception ex) when (ex is LibraryStorageException or IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
            {
                _isStorageReady = false;
                await StopAiQueueCoreAsync().ConfigureAwait(true);
                SetStorageError(ex);
                NotifyEmptyState();
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            _storageGate.Release();
        }
    }

    public async Task OnLoadedAsync(IReadOnlyList<string> startupFolders)
    {
        if (!IsStorageReady)
        {
            return;
        }

        if (startupFolders.Count > 0)
        {
            await AddPathsAsync(startupFolders);
            return;
        }

        if (_library.Sources.Count == 0)
        {
            NotifyEmptyState();
            return;
        }

        switch (StartupMode)
        {
            case StartupCheckMode.Manual:
                break;
            case StartupCheckMode.Always:
                await RunStartupReconcileAsync();
                break;
            default:
                ScheduleBackgroundReconcile();
                break;
        }
    }

    private void ScheduleBackgroundReconcile()
    {
        CancelBackgroundCheck();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _backgroundCheckCts = cts;
        _isBackgroundCheckPending = true;
        OnPropertyChanged(nameof(IsBackgroundCheckPending));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(850, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                _ = _dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (cts.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    _isBackgroundCheckPending = false;
                    OnPropertyChanged(nameof(IsBackgroundCheckPending));
                    await RunStartupReconcileAsync();
                }));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
        });
    }

    private void CancelBackgroundCheck()
    {
        var cts = Interlocked.Exchange(ref _backgroundCheckCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        finally
        {
            cts.Dispose();
        }

        if (_isBackgroundCheckPending)
        {
            _isBackgroundCheckPending = false;
            OnPropertyChanged(nameof(IsBackgroundCheckPending));
        }
    }

    public bool IsBackgroundCheckPending => _isBackgroundCheckPending;

    private async Task RunStartupReconcileAsync()
    {
        if (!IsStorageReady || _disposed)
        {
            return;
        }

        var previousSelection = _selectedPhoto?.Record.FilePath;
        var summary = await RunScanAsync(
            token => _library.RescanAsync(token),
            showSummary: false,
            preferredSelectionPath: previousSelection);
        if (summary is null || _disposed || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        if (summary.MetadataRead > 0)
        {
            ShowToast($"图库已更新 · {summary.MetadataRead:N0} 张新增或变化的照片");
        }
        else if (summary.UnavailableSources > 0)
        {
            ShowToast($"{summary.UnavailableSources} 个来源文件夹当前不可用，已保留上次索引");
        }
    }

    public void Shutdown(double windowWidth, double windowHeight, bool isMaximized)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.WindowWidth = windowWidth;
        _settings.WindowHeight = windowHeight;
        _settings.IsMaximized = isMaximized;
        SaveSettingsSafe();

        CancelBackgroundCheck();
        CancelAlbumDiscoveryInternal(resetImmediately: true);
        DisposeDiscoveryService();
        StopAiQueue();
        _lifetimeCts.Cancel();
        _previewCts?.Cancel();
        _lightboxCts?.Cancel();
        _toastCts?.Cancel();
        DetachLibrary(_library);
        _thumbnails.Dispose();
        _previews.Dispose();
        _lifetimeCts.Dispose();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            Shutdown(_settings.WindowWidth, _settings.WindowHeight, _settings.IsMaximized);
        }
    }

    private void DetachLibrary(LibraryService library)
    {
        library.ProgressChanged -= OnLibraryProgress;
        try
        {
            library.Shutdown();
        }
        catch (Exception)
        {
        }
    }

    private void SetStorageError(Exception? error)
    {
        if (error is null)
        {
            _hasStorageError = false;
            _storageErrorTitle = string.Empty;
            _storageErrorDetails = string.Empty;
            return;
        }

        _hasStorageError = true;
        if (error is StoreInUseException)
        {
            _storageErrorTitle = "图库数据区正在被使用";
            _storageErrorDetails = error.Message + "\n\n请关闭另一个正在使用该图库的实例后重试。";
        }
        else if (error is StoreCorruptedException)
        {
            _storageErrorTitle = "图库索引无法读取";
            _storageErrorDetails = error.Message + "\n\n原图没有被改动。可以重试、选择其他数据位置，或在默认位置新建一个空图库（旧数据不会被删除）。";
        }
        else
        {
            _storageErrorTitle = "无法打开图库数据位置";
            _storageErrorDetails = error.Message + "\n\n原图没有被改动。请确认数据盘/目录可用且可写，然后重试或选择其他位置。";
        }

        OnPropertyChanged(nameof(HasStorageError));
        OnPropertyChanged(nameof(StorageErrorTitle));
        OnPropertyChanged(nameof(StorageErrorDetails));
        NotifyStorageProperties();
    }

    private void NotifyStorageProperties()
    {
        OnPropertyChanged(nameof(IsStorageReady));
        OnPropertyChanged(nameof(HasStorageError));
        OnPropertyChanged(nameof(StorageErrorTitle));
        OnPropertyChanged(nameof(StorageErrorDetails));
        OnPropertyChanged(nameof(DataLocationDisplay));
        OnPropertyChanged(nameof(DataLocationKindDisplay));
        OnPropertyChanged(nameof(StoreIdDisplay));
        OnPropertyChanged(nameof(StoreRevisionDisplay));
        OnPropertyChanged(nameof(PreviousStoreDisplay));
        OnPropertyChanged(nameof(CanRestorePreviousStore));
        OnPropertyChanged(nameof(CanScan));
        OnPropertyChanged(nameof(IndexSummary));
    }

    private void SetRelocating(bool value)
    {
        if (_isRelocating == value)
        {
            return;
        }

        _isRelocating = value;
        OnPropertyChanged(nameof(IsRelocating));
        OnPropertyChanged(nameof(CanScan));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }

    public async Task RetryStorageAsync()
    {
        await InitializeAsync();
        if (IsStorageReady)
        {
            await OnLoadedAsync(Array.Empty<string>());
        }
    }

    private async Task<bool> SwitchActiveStoreCoreAsync(
        string targetRoot,
        string? previousStore,
        string successToast,
        CancellationToken cancellationToken)
    {
        var oldRoot = _paths.StoreRoot;
        var oldBootstrap = _paths.Bootstrap;
        var oldStoreId = _library.StoreId;
        var oldPrevious = oldBootstrap?.PreviousStore;
        var wasReady = IsStorageReady;
        targetRoot = Path.GetFullPath(targetRoot);
        ExitBatchMode();

        var targetStore = new SqliteCatalogStore(targetRoot);
        var targetStoreId = targetStore.OpenExistingStore();
        var newBootstrap = _bootstrapStore.Save(_paths.ConfigRoot, targetRoot, previousStore ?? oldRoot, targetStoreId.ToString("N"));
        _paths.ApplyBootstrap(newBootstrap, targetRoot);

        CancelBackgroundCheck();
        CancelAlbumDiscoveryInternal(resetImmediately: true);
        DisposeDiscoveryService();
        await StopAiQueueCoreAsync().ConfigureAwait(true);
        ExitBatchMode();
        DetachLibrary(_library);
        var newLibrary = new LibraryService(_paths, new WindowsPropertyMetadataReader());
        newLibrary.ProgressChanged += OnLibraryProgress;
        try
        {
            await newLibrary.InitializeAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Best-effort rollback to the previous pointer and store.
            try
            {
                var rollback = _bootstrapStore.Save(_paths.ConfigRoot, oldRoot, oldPrevious,
                    oldStoreId == Guid.Empty ? null : oldStoreId.ToString("N"));
                _paths.ApplyBootstrap(rollback, oldRoot);
                var restored = new LibraryService(_paths, new WindowsPropertyMetadataReader());
                restored.ProgressChanged += OnLibraryProgress;
                await restored.InitializeAsync(CancellationToken.None);
                _library = restored;
                _isStorageReady = true;
                _thumbnails.SetCacheDirectory(_paths.ThumbnailCacheDirectory);
                RefreshFromLibrary(null);
                NotifyStorageProperties();
                await InitializeAiQueueAsync();
            }
            catch (Exception)
            {
                _library = newLibrary;
                _isStorageReady = false;
                await StopAiQueueCoreAsync().ConfigureAwait(true);
                SetStorageError(ex);
            }

            throw;
        }

        _library = newLibrary;
        _isStorageReady = true;
        SetStorageError(null);
        _thumbnails.SetCacheDirectory(_paths.ThumbnailCacheDirectory);
        RefreshFromLibrary(null);
        await RefreshCacheStatsAsync(force: true);
        NotifyEmptyState();
        NotifyStorageProperties();
        await InitializeAiQueueAsync();
        if (!string.IsNullOrWhiteSpace(successToast))
        {
            ShowToast(successToast);
        }

        if (!wasReady)
        {
            await OnLoadedAsync(Array.Empty<string>());
        }

        return true;
    }

    public async Task RelocateStoreAsync(string targetRoot)
    {
        await _storageGate.WaitAsync();
        try
        {
            if (_disposed || !IsStorageReady)
            {
                throw new InvalidOperationException("图库尚未就绪，无法迁移数据位置。");
            }

            if (IsScanning)
            {
                throw new InvalidOperationException("正在扫描来源，请等待扫描完成后再迁移数据位置。");
            }

            targetRoot = Path.GetFullPath(targetRoot);
            if (string.Equals(targetRoot, _paths.StoreRoot, StringComparison.OrdinalIgnoreCase))
            {
                ShowToast("新位置与当前数据位置相同。");
                return;
            }

            SetRelocating(true);
            StorageOperationMessage = "正在准备复制图库数据…";
            try
            {
                var progress = new Progress<string>(message =>
                {
                    try
                    {
                        _dispatcher.BeginInvoke(new Action(() => StorageOperationMessage = message));
                    }
                    catch (Exception)
                    {
                    }
                });
                var copy = await StoreRelocationService.CopyCurrentStoreAsync(
                    _paths, targetRoot, progress, _lifetimeCts.Token);
                StorageOperationMessage = "复制完成，正在切换到新位置…";
                await SwitchActiveStoreCoreAsync(
                    targetRoot,
                    previousStore: _paths.StoreRoot,
                    successToast: $"图库数据位置已切换：{Path.GetFullPath(targetRoot)}。旧缓存保留用于回滚。",
                    _lifetimeCts.Token);
            }
            finally
            {
                SetRelocating(false);
                StorageOperationMessage = string.Empty;
            }
        }
        finally
        {
            _storageGate.Release();
        }
    }

    public async Task SwitchToExistingStoreAsync(string targetRoot)
    {
        await _storageGate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            if (IsScanning)
            {
                throw new InvalidOperationException("正在扫描来源，请等待扫描完成后再切换数据位置。");
            }

            targetRoot = Path.GetFullPath(targetRoot);
            if (!StoreDescriptorStore.IsValidStore(targetRoot))
            {
                throw new InvalidOperationException("所选目录不是有效的喵喵图库数据区。");
            }

            if (string.Equals(targetRoot, _paths.StoreRoot, StringComparison.OrdinalIgnoreCase) && IsStorageReady)
            {
                ShowToast("已经在使用该图库数据区。");
                return;
            }

            await SwitchActiveStoreCoreAsync(
                targetRoot,
                previousStore: _paths.IsUsingConfiguredStore || IsStorageReady ? _paths.StoreRoot : null,
                successToast: $"已切换到图库数据位置：{targetRoot}。",
                _lifetimeCts.Token);
        }
        finally
        {
            _storageGate.Release();
        }
    }

    public async Task CreateNewStoreAtAsync(string targetRoot)
    {
        await _storageGate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            if (IsScanning)
            {
                throw new InvalidOperationException("正在扫描来源，请等待扫描完成后再新建数据位置。");
            }

            targetRoot = Path.GetFullPath(targetRoot);
            if (Directory.Exists(targetRoot) && Directory.EnumerateFileSystemEntries(targetRoot).Any())
            {
                throw new IOException($"目标目录不是空目录，未新建图库：{targetRoot}");
            }

            new SqliteCatalogStore(targetRoot).CreateNewStore();
            await SwitchActiveStoreCoreAsync(
                targetRoot,
                previousStore: IsStorageReady ? _paths.StoreRoot : null,
                successToast: $"已在 {targetRoot} 新建图库数据区。",
                _lifetimeCts.Token);
        }
        finally
        {
            _storageGate.Release();
        }
    }

    public async Task RestorePreviousStoreAsync()
    {
        var previous = _paths.Bootstrap?.PreviousStore;
        if (string.IsNullOrWhiteSpace(previous))
        {
            ShowToast("没有可恢复的上一数据位置。");
            return;
        }

        if (!StoreDescriptorStore.IsValidStore(previous))
        {
            ShowToast("上一数据位置当前不可用，无法恢复。");
            return;
        }

        await SwitchToExistingStoreAsync(previous);
    }

    public async Task RecoverWithDefaultStoreAsync()
    {
        await _storageGate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            if (_paths.IsIsolatedSession)
            {
                throw new InvalidOperationException("当前是命令行指定的临时数据会话，请在启动参数中更换数据目录。");
            }

            var target = Path.GetFullPath(_paths.ConfigRoot);
            Directory.CreateDirectory(target);
            var dbPath = Path.Combine(target, "library.sqlite");
            if (File.Exists(dbPath) && !StoreDescriptorStore.IsValidStore(target))
            {
                if (!string.Equals(target, _paths.StoreRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("默认位置已有无法读取的数据，未覆盖；请选择其他位置。");
                }

                ArchiveCorruptStoreFiles(target);
            }

            if (!StoreDescriptorStore.IsValidStore(target))
            {
                if (File.Exists(Path.Combine(target, "catalog.bin")))
                {
                    throw new InvalidOperationException("默认位置存在旧版索引，请先点击重试完成升级，或选择其他位置。");
                }

                new SqliteCatalogStore(target).CreateNewStore();
            }

            await SwitchActiveStoreCoreAsync(
                target,
                previousStore: _paths.StoreRoot,
                successToast: "已在默认位置建立图库数据区；旧数据未被删除。",
                _lifetimeCts.Token);
        }
        finally
        {
            _storageGate.Release();
        }
    }

    private static void ArchiveCorruptStoreFiles(string storeRoot)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (var name in new[]
                 {
                     "library.sqlite", "library.sqlite-wal", "library.sqlite-shm", "library.sqlite-journal",
                     "library.prev.sqlite", "store.json"
                 })
        {
            var path = Path.Combine(storeRoot, name);
            if (!File.Exists(path))
            {
                continue;
            }

            File.Move(path, path + ".corrupt-" + stamp, overwrite: true);
        }
    }

    private void SaveSettingsSafe()
    {
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
    }

    // ---------------------------------------------------------------------
    // Library data and projections
    // ---------------------------------------------------------------------

    private void RefreshFromLibrary(string? preferredSelectionPath)
    {
        var previousSelectionPath = preferredSelectionPath ?? _selectedPhoto?.Record.FilePath;
        _records = _library.Images.ToList();
        _recordsById.Clear();
        foreach (var record in _records)
        {
            _recordsById[record.ImageId] = record;
        }

        LoadTagAssignmentsFromLibrary();
        RebuildTagFilters();

        var nextVms = new Dictionary<string, PhotoItemViewModel>(_records.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var record in _records)
        {
            if (_vmsByPath.TryGetValue(record.FilePath, out var oldVm) && ReferenceEquals(oldVm.Record, record))
            {
                nextVms[record.FilePath] = oldVm;
            }
            else
            {
                nextVms[record.FilePath] = new PhotoItemViewModel(record, _thumbnails);
            }
        }

        _vmsByPath.Clear();
        foreach (var pair in nextVms)
        {
            _vmsByPath[pair.Key] = pair.Value;
        }

        SyncBatchSelectionAfterRefresh();
        OnPropertyChanged(nameof(IndexSummary));
        RefreshSourceFilters();
        RefreshAlbumViews(selectFirstIfNeeded: _isAlbumsContent && _openAlbumId is null && _reviewingCandidateId is null);
        RebuildProjection(previousSelectionPath);
        RefreshSelectedPhotoTags();
        NotifyEmptyState();
        NotifyContentState();
    }

    private void LoadTagAssignmentsFromLibrary()
    {
        var byImage = new Dictionary<Guid, Dictionary<int, List<ImageTagAssignment>>>();
        foreach (var assignment in _library.TagAssignments)
        {
            if (!byImage.TryGetValue(assignment.ImageId, out var byType))
            {
                byType = new Dictionary<int, List<ImageTagAssignment>>();
                byImage[assignment.ImageId] = byType;
            }

            if (!byType.TryGetValue(assignment.TypeId, out var list))
            {
                list = new List<ImageTagAssignment>();
                byType[assignment.TypeId] = list;
            }

            list.Add(assignment);
        }

        _tagAssignmentsByImage = byImage;

        var openByImage = new Dictionary<Guid, Dictionary<int, List<ImageOpenTagAssignment>>>();
        foreach (var assignment in _library.OpenTagAssignments)
        {
            if (!openByImage.TryGetValue(assignment.ImageId, out var byType))
            {
                byType = new Dictionary<int, List<ImageOpenTagAssignment>>();
                openByImage[assignment.ImageId] = byType;
            }

            if (!byType.TryGetValue(assignment.TypeId, out var list))
            {
                list = new List<ImageOpenTagAssignment>();
                byType[assignment.TypeId] = list;
            }

            list.Add(assignment);
        }

        _openTagAssignmentsByImage = openByImage;
    }

    private void RebuildTagFilters()
    {
        var valid = new HashSet<(int TypeId, int ValueId)>();
        foreach (var type in _library.TagLibrary.Types.Where(t => !t.IsOpen))
        {
            foreach (var value in type.Values)
            {
                valid.Add((type.TypeId, value.ValueId));
            }
        }

        foreach (var typeId in _tagFilters.Keys.ToList())
        {
            var set = _tagFilters[typeId];
            set.RemoveWhere(valueId => !valid.Contains((typeId, valueId)));
            if (set.Count == 0)
            {
                _tagFilters.Remove(typeId);
            }
        }

        var openTypes = _library.TagLibrary.Types.Where(t => t.IsOpen).ToDictionary(t => t.TypeId);
        var validOpenValues = openTypes.Keys.ToDictionary(typeId => typeId,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OpenTagRules.NoneFilterKey });
        foreach (var assignment in _library.OpenTagAssignments)
        {
            if (assignment.IsNone || !openTypes.ContainsKey(assignment.TypeId) ||
                TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, assignment))
            {
                continue;
            }

            validOpenValues[assignment.TypeId].Add(assignment.Value);
        }

        foreach (var typeId in _openTagFilters.Keys.ToList())
        {
            if (!validOpenValues.TryGetValue(typeId, out var validSet))
            {
                _openTagFilters.Remove(typeId);
                continue;
            }

            var set = _openTagFilters[typeId];
            set.RemoveWhere(value => !validSet.Contains(value));
            if (set.Count == 0)
            {
                _openTagFilters.Remove(typeId);
            }
        }

        TagFilters.Clear();
        foreach (var type in _library.TagLibrary.Types.OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId))
        {
            var typeName = TypeDisplayName(type);
            if (type.IsOpen)
            {
                var selected = _openTagFilters.TryGetValue(type.TypeId, out var selectedOpen)
                    ? selectedOpen
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var openOptions = new List<TagFilterOptionViewModel>
                {
                    new()
                    {
                        TypeId = type.TypeId, Name = _isEnglishTagDisplay ? "All" : "全部",
                        GroupName = $"TagFilter_{type.TypeId}",
                        AccessibleName = _isEnglishTagDisplay ? $"{typeName} filter: All" : $"{typeName}筛选：全部",
                        IsSelected = selected.Count == 0, IsMultiSelect = type.MultiSelect,
                        IsOpenType = true, IsAll = true
                    }
                };
                foreach (var value in validOpenValues[type.TypeId]
                             .Where(v => !string.Equals(v, OpenTagRules.NoneFilterKey, StringComparison.Ordinal))
                             .OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
                {
                    openOptions.Add(new TagFilterOptionViewModel
                    {
                        TypeId = type.TypeId, Name = value,
                        GroupName = $"TagFilter_{type.TypeId}",
                        AccessibleName = _isEnglishTagDisplay ? $"{typeName} filter: {value}" : $"{typeName}筛选：{value}",
                        IsSelected = selected.Contains(value), IsMultiSelect = type.MultiSelect,
                        IsOpenType = true, FreeText = value
                    });
                }

                var openNoneName = ValueDisplayName(type.NoneValue);
                openOptions.Add(new TagFilterOptionViewModel
                {
                    TypeId = type.TypeId, ValueId = type.NoneValue.ValueId, Name = openNoneName,
                    GroupName = $"TagFilter_{type.TypeId}",
                    AccessibleName = _isEnglishTagDisplay ? $"{typeName} filter: {openNoneName}" : $"{typeName}筛选：{openNoneName}",
                    IsSelected = selected.Contains(OpenTagRules.NoneFilterKey), IsMultiSelect = type.MultiSelect,
                    IsOpenType = true, IsNone = true
                });
                TagFilters.Add(new TagFilterTypeViewModel(type.TypeId, typeName, openOptions, type.MultiSelect));
                continue;
            }

            var selectedValues = _tagFilters.TryGetValue(type.TypeId, out var values)
                ? values
                : new HashSet<int>();
            var options = new List<TagFilterOptionViewModel>
            {
                new()
                {
                    TypeId = type.TypeId, ValueId = 0, Name = _isEnglishTagDisplay ? "All" : "全部",
                    GroupName = $"TagFilter_{type.TypeId}",
                    AccessibleName = _isEnglishTagDisplay ? $"{typeName} filter: All" : $"{typeName}筛选：全部",
                    IsSelected = selectedValues.Count == 0,
                    IsMultiSelect = type.MultiSelect, IsAll = true
                }
            };
            foreach (var value in type.Values.OrderBy(v => v.DisplayOrder))
            {
                var valueName = ValueDisplayName(value);
                options.Add(new TagFilterOptionViewModel
                {
                    TypeId = type.TypeId, ValueId = value.ValueId, Name = valueName,
                    GroupName = $"TagFilter_{type.TypeId}",
                    AccessibleName = _isEnglishTagDisplay ? $"{typeName} filter: {valueName}" : $"{typeName}筛选：{valueName}",
                    IsSelected = selectedValues.Contains(value.ValueId),
                    IsMultiSelect = type.MultiSelect, IsNone = value.IsNone
                });
            }

            TagFilters.Add(new TagFilterTypeViewModel(type.TypeId, typeName, options, type.MultiSelect));
        }

        OnPropertyChanged(nameof(HasActiveTagFilters));
    }

    private void RefreshSelectedPhotoTags()
    {
        SelectedPhotoTags.Clear();
        AppliedPhotoTags.Clear();
        OnPropertyChanged(nameof(SelectedPhotoAiPending));
        var photo = _selectedPhoto;
        if (photo is null)
        {
            return;
        }

        _tagAssignmentsByImage.TryGetValue(photo.Record.ImageId, out var byType);
        _openTagAssignmentsByImage.TryGetValue(photo.Record.ImageId, out var openByType);
        var paletteIndex = 0;
        foreach (var type in _library.TagLibrary.Types.OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId))
        {
            var typePaletteIndex = paletteIndex++;
            var hasStoredAiSource = _library.HasStoredAiSource(photo.Record.ImageId, type.TypeId);
            var revertToAiLabel = _isEnglishTagDisplay ? "Revert to AI" : "恢复为 AI";
            var revertToAiToolTip = hasStoredAiSource
                ? (_isEnglishTagDisplay
                    ? "Remove the manual Override and restore the saved AI recognition result."
                    : "移除人工 Override，并恢复为已保存的 AI 识别结果")
                : (_isEnglishTagDisplay
                    ? "Remove the manual Override; no saved AI result exists, so this type returns to unlabeled/none."
                    : "移除人工 Override；没有已保存的 AI 识别结果，恢复后回到未标注/无");
            if (type.IsOpen)
            {
                List<ImageOpenTagAssignment>? typeOpen = null;
                openByType?.TryGetValue(type.TypeId, out typeOpen);
                typeOpen ??= new List<ImageOpenTagAssignment>();
                var activeOpen = typeOpen
                    .Where(a => !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
                    .ToList();
                var isExpiredOpen = typeOpen.Any(a => TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a));
                var selectedTexts = activeOpen
                    .Where(a => !a.IsNone)
                    .Select(a => a.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var openOptions = selectedTexts.Select(value => new TagOptionViewModel
                {
                    TypeId = type.TypeId, ValueId = 0, Name = value, FreeText = value,
                    IsNone = false, IsMultiSelect = type.MultiSelect, IsOpenType = true, IsSelected = true
                }).ToList();
                openOptions.Add(new TagOptionViewModel
                {
                    TypeId = type.TypeId, ValueId = type.NoneValue.ValueId,
                    Name = ValueDisplayName(type.NoneValue), IsNone = true,
                    IsMultiSelect = type.MultiSelect, IsOpenType = true,
                    IsSelected = selectedTexts.Count == 0
                });
                var isManualOpen = activeOpen.Any(a => a.IsManual);
                var isAiOpen = activeOpen.Any(a => a.IsAi);
                var sourceLabelOpen = isExpiredOpen
                    ? (_isEnglishTagDisplay ? "Expired · Pending update" : "过期 · 待更新")
                    : activeOpen.Count == 0
                        ? string.Empty
                        : isManualOpen
                            ? (_isEnglishTagDisplay ? "Manual · Override" : "人工 · Override")
                            : "AI";
                var sourceTooltipOpen = isExpiredOpen
                    ? (_isEnglishTagDisplay
                        ? "The open type definition changed, so old open tags expired. The next AI update for this photo will clear them and research again."
                        : "开放式标签类型的名称/说明/选项模式已修改；旧开放标签已过期，下次更新这张图片的 AI 标签时会被清除并重新研究。")
                    : isManualOpen
                        ? (_isEnglishTagDisplay
                            ? "Manual open tag (Override) — click a value to toggle or add one below; later AI research will not overwrite this type."
                            : "人工开放式标签（Override）——点击值可增减，或在下方输入添加；之后 AI 不会覆盖这个类型")
                        : isAiOpen
                            ? (_isEnglishTagDisplay
                                ? "AI-researched open tag (can be replaced by manual editing)."
                                : "AI 研究生成的开放式标签（可被人工添加或点击覆盖）")
                            : (_isEnglishTagDisplay
                                ? "Not set; add a value below or let AI research this open type."
                                : "尚未设置；可在下方输入添加，或在更新 AI 标签时由模型研究");
                if (type.Key == "source_url" && !isExpiredOpen && isAiOpen && selectedTexts.Count == 0)
                {
                    var pending = _library.GetImageUnverifiedTags(photo.Record.ImageId)
                        .Where(u => u.TypeId == type.TypeId && !u.IsNone)
                        .Select(u => u.ValueKey).ToList();
                    if (pending.Count > 0)
                    {
                        sourceLabelOpen = _isEnglishTagDisplay ? "Pending review" : "待确认";
                        sourceTooltipOpen = (_isEnglishTagDisplay
                            ? "These candidates are unconfirmed. Retry source research or enter a confirmed URL.\n"
                            : "以下候选尚未确认。可重新研究来源或手动填写正确链接。\n") +
                            string.Join("\n", pending);
                    }
                }
                var openTypeViewModel = new TagTypeViewModel(
                    type.TypeId, TypeDisplayName(type), openOptions, sourceLabelOpen,
                    isManual: isManualOpen && !isExpiredOpen,
                    isAi: isAiOpen && !isExpiredOpen,
                    isExpired: isExpiredOpen, sourceToolTip: sourceTooltipOpen,
                    isMultiSelect: type.MultiSelect, isOpen: true,
                    paletteIndex: typePaletteIndex,
                    revertToAiLabel: revertToAiLabel, revertToAiToolTip: revertToAiToolTip);
                SelectedPhotoTags.Add(openTypeViewModel);
                if (openTypeViewModel.HasAppliedTags)
                {
                    AppliedPhotoTags.Add(openTypeViewModel);
                }
                continue;
            }

            List<ImageTagAssignment>? typeAssignments = null;
            byType?.TryGetValue(type.TypeId, out typeAssignments);
            typeAssignments ??= new List<ImageTagAssignment>();
            var active = typeAssignments
                .Where(a => !TagLibraryRules.IsAssignmentExpired(_library.TagLibrary, a))
                .ToList();
            var isExpired = typeAssignments.Any(a => TagLibraryRules.IsAssignmentExpired(_library.TagLibrary, a));
            var selectedValues = active.Select(a => a.ValueId).ToHashSet();
            if (selectedValues.Count == 0)
            {
                // Unlabeled (and fully expired) types show the type's none value. Partial expired
                // tombstones in a multi type are hidden while still-active values stay visible.
                selectedValues.Add(type.NoneValue.ValueId);
            }
            else if (type.MultiSelect && selectedValues.Count > 1 && selectedValues.Contains(type.NoneValue.ValueId))
            {
                selectedValues.Remove(type.NoneValue.ValueId);
            }
            var options = type.Values
                .OrderBy(v => v.DisplayOrder).ThenBy(v => v.ValueId)
                .Select(v => new TagOptionViewModel
                {
                    TypeId = type.TypeId,
                    ValueId = v.ValueId,
                    Name = ValueDisplayName(v),
                    IsNone = v.IsNone,
                    IsMultiSelect = type.MultiSelect,
                    IsSelected = selectedValues.Contains(v.ValueId)
                })
                .ToList();
            var isManual = active.Any(a => a.IsManual);
            var isAi = active.Any(a => a.IsAi);
            var hasActiveAssignment = active.Count > 0;
            var sourceLabel = isExpired
                ? (_isEnglishTagDisplay ? "Expired · Pending update" : "过期 · 待更新")
                : !hasActiveAssignment
                    ? string.Empty
                    : isManual
                        ? (_isEnglishTagDisplay ? "Manual · Override" : "人工 · Override")
                        : "AI";
            var sourceTooltip = isExpired
                ? (_isEnglishTagDisplay
                    ? "The tag library definition changed, so an old tag has expired. The next AI update for this photo will clear expired values and reclassify."
                    : "标签库中的类型名称、值名称、说明或“无”属性已修改；旧标签已过期，下次更新这张图片的 AI 标签时会被清除并重新判断。")
                : isManual
                    ? (_isEnglishTagDisplay
                        ? (type.MultiSelect
                            ? "Manual multi-selection (Override) — click values to toggle; later AI tags will not overwrite this type."
                            : "Manual choice (Override) — later AI tags will not overwrite this type.")
                        : (type.MultiSelect
                            ? "人工多选（Override）——再点可增减本类型的选中值；之后 AI 自动标签不会覆盖这个类型"
                            : "人工选择（Override）——之后 AI 自动标签不会覆盖这个类型"))
                    : isAi
                        ? (_isEnglishTagDisplay
                            ? "AI tag (can be replaced by a manual choice)."
                            : "AI 自动标签（可被人工选择覆盖）")
                        : (_isEnglishTagDisplay
                            ? "Not set; displays this type's None value by default."
                            : "尚未设置，默认显示该类型的“无”属性");
            var typeViewModel = new TagTypeViewModel(
                type.TypeId, TypeDisplayName(type), options, sourceLabel,
                isManual: isManual && !isExpired,
                isAi: isAi && !isExpired,
                isExpired: isExpired, sourceToolTip: sourceTooltip,
                isMultiSelect: type.MultiSelect, paletteIndex: typePaletteIndex,
                revertToAiLabel: revertToAiLabel, revertToAiToolTip: revertToAiToolTip);
            SelectedPhotoTags.Add(typeViewModel);
            if (typeViewModel.HasAppliedTags)
            {
                AppliedPhotoTags.Add(typeViewModel);
            }
        }
    }

    private bool MatchesTagFilters(ImageRecord record)
    {
        if (_tagFilters.Count == 0 && _openTagFilters.Count == 0)
        {
            return true;
        }

        _tagAssignmentsByImage.TryGetValue(record.ImageId, out var byType);
        foreach (var filter in _tagFilters)
        {
            var type = _library.TagLibrary.FindType(filter.Key);
            if (type is null)
            {
                continue;
            }

            var effectiveValues = new HashSet<int> { type.NoneValue.ValueId };
            if (byType is not null && byType.TryGetValue(filter.Key, out var assignments))
            {
                var activeValues = assignments
                    .Where(a => !TagLibraryRules.IsAssignmentExpired(_library.TagLibrary, a))
                    .Select(a => a.ValueId).ToHashSet();
                if (activeValues.Count > 0)
                {
                    effectiveValues = activeValues;
                    if (type.MultiSelect && effectiveValues.Count > 1 && effectiveValues.Contains(type.NoneValue.ValueId))
                    {
                        effectiveValues.Remove(type.NoneValue.ValueId);
                    }
                }
            }

            if (!effectiveValues.Overlaps(filter.Value))
            {
                return false;
            }
        }

        _openTagAssignmentsByImage.TryGetValue(record.ImageId, out var openByType);
        foreach (var filter in _openTagFilters)
        {
            var type = _library.TagLibrary.FindType(filter.Key);
            if (type is null || !type.IsOpen)
            {
                continue;
            }

            var effectiveValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OpenTagRules.NoneFilterKey };
            if (openByType is not null && openByType.TryGetValue(filter.Key, out var assignments))
            {
                var activeValues = assignments
                    .Where(a => !a.IsNone && !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
                    .Select(a => a.Value)
                    .Where(v => !string.IsNullOrEmpty(v))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (activeValues.Count > 0)
                {
                    effectiveValues = activeValues;
                }
            }

            if (!effectiveValues.Overlaps(filter.Value))
            {
                return false;
            }
        }

        return true;
    }

    public void SetTagFilter(int typeId, int valueId)
    {
        var type = _library.TagLibrary.FindType(typeId);
        if (type is null)
        {
            return;
        }

        if (type.MultiSelect)
        {
            ToggleTagFilter(typeId, valueId);
            return;
        }

        if (valueId <= 0)
        {
            _tagFilters.Remove(typeId);
        }
        else
        {
            if (type.FindValue(valueId) is null)
            {
                return;
            }

            _tagFilters[typeId] = new HashSet<int> { valueId };
        }

        ApplyTagFilterChanges();
    }

    /// <summary>Multi-select filter toggles individual values; single-select types behave as radio.</summary>
    public void ToggleTagFilter(int typeId, int valueId)
    {
        var type = _library.TagLibrary.FindType(typeId);
        if (type is null)
        {
            return;
        }

        if (!type.MultiSelect)
        {
            SetTagFilter(typeId, valueId);
            return;
        }

        if (valueId <= 0)
        {
            _tagFilters.Remove(typeId);
        }
        else
        {
            if (type.FindValue(valueId) is null)
            {
                return;
            }

            if (!_tagFilters.TryGetValue(typeId, out var selected))
            {
                selected = new HashSet<int>();
                _tagFilters[typeId] = selected;
            }
            if (!selected.Add(valueId))
            {
                selected.Remove(valueId);
            }

            if (selected.Count == 0)
            {
                _tagFilters.Remove(typeId);
            }
        }

        ApplyTagFilterChanges();
    }

    public void ToggleOpenTagFilter(int typeId, string? freeText, bool isNone, bool isAll)
    {
        var type = _library.TagLibrary.FindType(typeId);
        if (type is null || !type.IsOpen)
        {
            return;
        }

        if (isAll)
        {
            _openTagFilters.Remove(typeId);
            ApplyTagFilterChanges();
            return;
        }

        var key = isNone ? OpenTagRules.NoneFilterKey : freeText;
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        if (!type.MultiSelect)
        {
            _openTagFilters[typeId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key };
            ApplyTagFilterChanges();
            return;
        }

        if (!_openTagFilters.TryGetValue(typeId, out var selected))
        {
            selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _openTagFilters[typeId] = selected;
        }

        if (!selected.Add(key))
        {
            selected.Remove(key);
        }

        if (selected.Count == 0)
        {
            _openTagFilters.Remove(typeId);
        }

        ApplyTagFilterChanges();
    }

    private void ApplyTagFilterChanges()
    {
        ExitBatchMode();
        foreach (var typeVm in TagFilters)
        {
            foreach (var option in typeVm.Options)
            {
                if (option.IsOpenType)
                {
                    var selected = _openTagFilters.TryGetValue(option.TypeId, out var openValues) ? openValues : null;
                    option.IsSelected = option.IsAll
                        ? selected is null || selected.Count == 0
                        : option.IsNone
                            ? selected?.Contains(OpenTagRules.NoneFilterKey) == true
                            : selected?.Contains(option.FreeText ?? string.Empty) == true;
                }
                else
                {
                    var selected = _tagFilters.TryGetValue(option.TypeId, out var values) ? values : null;
                    option.IsSelected = option.IsAll
                        ? selected is null || selected.Count == 0
                        : selected?.Contains(option.ValueId) == true;
                }
            }
        }

        OnPropertyChanged(nameof(HasActiveTagFilters));
        RefreshAlbumViews();
        RebuildProjection();
        NotifyEmptyState();
        NotifyContentState();
    }

    public void ClearTagFilters()
    {
        if (_tagFilters.Count == 0 && _openTagFilters.Count == 0)
        {
            return;
        }

        ExitBatchMode();
        _tagFilters.Clear();
        _openTagFilters.Clear();
        foreach (var option in TagFilters.SelectMany(t => t.Options))
        {
            option.IsSelected = option.IsAll;
        }

        OnPropertyChanged(nameof(HasActiveTagFilters));
        RefreshAlbumViews();
        RebuildProjection();
        NotifyEmptyState();
        NotifyContentState();
    }

    public async Task<TagLibraryUpdateResult?> ApplyTagLibraryAsync(TagLibrary draft, string? explicitVersion = null)
    {
        if (_disposed || !_isStorageReady)
        {
            ShowToast("图库尚未就绪。");
            return null;
        }

        if (IsRelocating || IsScanning)
        {
            ShowToast("正在扫描或迁移，请等待当前操作完成后再修改标签库。");
            return null;
        }

        var validation = TagLibraryRules.Validate(draft.Types);
        if (validation.Count > 0)
        {
            MessageBox.Show("标签库配置无效：\n\n" + string.Join("\n", validation),
                "无法保存标签库", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        try
        {
            var equal = TagLibraryRules.DefinitionsEqual(_library.TagLibrary, draft.Types);
            if (!equal && _aiQueue is not null)
            {
                await _aiQueue.CancelQueuedRunsForLibraryChangeAsync(_lifetimeCts.Token);
            }

            var result = await _library.ApplyTagLibraryAsync(draft, explicitVersion, _lifetimeCts.Token);
            if (!result.Changed)
            {
                ShowToast("标签库没有变化。");
                return result;
            }

            var selectedPath = _selectedPhoto?.Record.FilePath;
            LoadTagAssignmentsFromLibrary();
            RebuildTagFilters();
            RefreshSourceFilters();
            RebuildProjection(selectedPath);
            RefreshSelectedPhotoTags();
            NotifyEmptyState();
            RefreshAiQueueVisualState();
            OnPropertyChanged(nameof(CurrentTagLibraryVersion));
            var change = result.Change;
            var removedAll = change.RemovedAssignments + change.RemovedOpenAssignments;
            var removedManualAll = change.RemovedManualAssignments + change.RemovedManualOpenAssignments;
            var expiredAll = change.ExpiredAssignments + change.ExpiredOpenAssignments;
            var expiredManualAll = change.ExpiredManualAssignments + change.ExpiredManualOpenAssignments;
            var details = change.HasDestructiveChanges
                ? $" · 移除 {change.RemovedTypes} 类型/{change.RemovedValues} 值 · 清除 {removedAll} 条分配（人工 {removedManualAll}）" +
                  (expiredAll > 0
                      ? $" · 标记过期 {expiredAll} 条（人工 {expiredManualAll}），下次更新时清除"
                      : string.Empty)
                : string.Empty;
            ShowToast($"标签库已更新：{result.Library.Version} · {result.Library.Types.Count} 个类型{details}");
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or SqliteException)
        {
            ShowToast($"保存标签库失败：{ex.Message}");
            return null;
        }
    }

    public string CurrentTagLibraryVersion => _library.TagLibrary.Version;
    public TagLibrary CurrentTagLibrary => _library.TagLibrary;

    public TagLibraryChangeSummary PreviewTagLibraryChange(TagLibrary draft)
        => TagLibraryRules.PreviewChange(_library.TagLibrary, draft.Types, _library.TagAssignments, _library.OpenTagAssignments);

    public async Task RevertPhotoTagToAiAsync(int typeId)
    {
        var photo = _selectedPhoto;
        if (photo is null || !IsStorageReady)
        {
            return;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return;
        }

        try
        {
            var type = _library.TagLibrary.FindType(typeId);
            if (type is null)
            {
                return;
            }

            var hadStoredAiSource = _library.HasStoredAiSource(photo.Record.ImageId, typeId);
            if (!await _library.RevertImageTagToAiAsync(photo.Record.ImageId, typeId, _lifetimeCts.Token))
            {
                ShowToast("当前没有可回退的人工 Override。");
                return;
            }

            RefreshAfterTagChange(photo.Record.FilePath);
            ShowToast(hadStoredAiSource
                ? (_isEnglishTagDisplay
                    ? $"Reverted to AI result: {TypeDisplayName(type)}"
                    : $"已恢复为 AI 识别结果：{TypeDisplayName(type)}")
                : (_isEnglishTagDisplay
                    ? $"Cleared manual Override: {TypeDisplayName(type)} (no saved AI result)"
                    : $"已清除人工 Override：{TypeDisplayName(type)}（无已保存 AI 结果）"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or LibraryStorageException or SqliteException)
        {
            RefreshSelectedPhotoTags();
            ShowToast($"回退标签失败：{ex.Message}");
        }
    }

    public async Task SetPhotoTagAsync(int typeId, int valueId)
    {
        var photo = _selectedPhoto;
        if (photo is null || !IsStorageReady)
        {
            return;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return;
        }

        try
        {
            var typeBefore = _library.TagLibrary.FindType(typeId);
            if (typeBefore?.MultiSelect == true)
            {
                await _library.ToggleImageTagAsync(photo.Record.ImageId, typeId, valueId, _lifetimeCts.Token);
            }
            else
            {
                await _library.SetImageTagAsync(photo.Record.ImageId, typeId, valueId, _lifetimeCts.Token);
            }

            LoadTagAssignmentsFromLibrary();
            RefreshSelectedPhotoTags();
            RebuildProjection(photo.Record.FilePath);
            NotifyEmptyState();
            var type = _library.TagLibrary.FindType(typeId);
            var value = type?.FindValue(valueId);
            if (type?.MultiSelect == true)
            {
                var selected = _library.TagAssignments
                    .Where(a => a.ImageId == photo.Record.ImageId && a.TypeId == typeId &&
                                !TagLibraryRules.IsAssignmentExpired(_library.TagLibrary, a))
                    .Select(a => _library.TagLibrary.FindType(typeId)?.FindValue(a.ValueId)?.Name)
                    .Where(n => n is not null);
                ShowToast($"已人工多选更新：{TypeDisplayName(type)} = {string.Join(" / ", selected)}（Override）");
            }
            else
            {
                ShowToast($"已人工设置标签：{TypeDisplayName(type!)} = {ValueDisplayName(value!)}（Override）");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or LibraryStorageException or SqliteException)
        {
            RefreshSelectedPhotoTags();
            ShowToast($"保存标签失败：{ex.Message}");
        }
    }

    public async Task TogglePhotoOpenTagAsync(int typeId, string? freeText)
    {
        var photo = _selectedPhoto;
        if (photo is null || !IsStorageReady)
        {
            return;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return;
        }

        try
        {
            var type = _library.TagLibrary.FindType(typeId);
            if (type is null || !type.IsOpen)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(freeText))
            {
                await _library.SetImageOpenTagsAsync(photo.Record.ImageId, typeId, Array.Empty<string>(), _lifetimeCts.Token);
            }
            else
            {
                await _library.ToggleImageOpenTagAsync(photo.Record.ImageId, typeId, freeText, _lifetimeCts.Token);
            }

            RefreshAfterTagChange(photo.Record.FilePath);
            var active = _library.OpenTagAssignments
                .Where(a => a.ImageId == photo.Record.ImageId && a.TypeId == typeId &&
                            !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
                .Select(a => a.IsNone ? ValueDisplayName(type.NoneValue) : a.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            ShowToast($"已人工更新开放标签：{TypeDisplayName(type)} = {string.Join(" / ", active)}（Override）");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or LibraryStorageException or SqliteException)
        {
            RefreshSelectedPhotoTags();
            ShowToast($"保存标签失败：{ex.Message}");
        }
    }

    public async Task<bool> UpdatePhotoOpenTagAsync(int typeId, string oldValue, string newValue)
    {
        var photo = _selectedPhoto;
        if (photo is null || !IsStorageReady)
        {
            return false;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return false;
        }

        try
        {
            var type = _library.TagLibrary.FindType(typeId);
            if (type is null || !type.IsOpen)
            {
                return false;
            }

            if (!OpenTagRules.TryNormalizeValue(newValue, out var normalized, out var error))
            {
                ShowToast(error);
                return false;
            }

            if (OpenTagRules.IsNoneKey(type, normalized))
            {
                ShowToast("该值是无属性保留 key，不能作为正向开放标签。");
                return false;
            }

            var activeValues = ActiveOpenValues(photo.Record.ImageId, typeId);
            var index = activeValues.FindIndex(v => string.Equals(v, oldValue, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                RefreshSelectedPhotoTags();
                ShowToast("要编辑的开放标签已不存在，请重试。");
                return false;
            }

            if (activeValues.Where((_, i) => i != index)
                .Any(v => string.Equals(v, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                ShowToast($"该类型已存在相同的开放标签：{normalized}");
                return false;
            }

            activeValues[index] = normalized;
            await _library.SetImageOpenTagsAsync(photo.Record.ImageId, typeId, activeValues, _lifetimeCts.Token);
            RefreshAfterTagChange(photo.Record.FilePath);
            ShowToast($"已人工更新开放标签：{TypeDisplayName(type)} = {normalized}（Override）");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or LibraryStorageException or SqliteException)
        {
            RefreshSelectedPhotoTags();
            ShowToast($"保存标签失败：{ex.Message}");
            return false;
        }
    }

    public async Task<bool> RemovePhotoOpenTagAsync(int typeId, string oldValue)
    {
        var photo = _selectedPhoto;
        if (photo is null || !IsStorageReady)
        {
            return false;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return false;
        }

        try
        {
            var type = _library.TagLibrary.FindType(typeId);
            if (type is null || !type.IsOpen)
            {
                return false;
            }

            var activeValues = ActiveOpenValues(photo.Record.ImageId, typeId);
            var index = activeValues.FindIndex(v => string.Equals(v, oldValue, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                RefreshSelectedPhotoTags();
                ShowToast("要移除的开放标签已不存在，请重试。");
                return false;
            }

            activeValues.RemoveAt(index);
            await _library.SetImageOpenTagsAsync(photo.Record.ImageId, typeId, activeValues, _lifetimeCts.Token);
            RefreshAfterTagChange(photo.Record.FilePath);
            var remaining = activeValues.Count == 0
                ? ValueDisplayName(type.NoneValue)
                : string.Join(" / ", activeValues);
            ShowToast($"已人工移除开放标签：{TypeDisplayName(type)} = {remaining}（Override）");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or LibraryStorageException or SqliteException)
        {
            RefreshSelectedPhotoTags();
            ShowToast($"保存标签失败：{ex.Message}");
            return false;
        }
    }

    private List<string> ActiveOpenValues(Guid imageId, int typeId)
        => _library.OpenTagAssignments
            .Where(a => a.ImageId == imageId && a.TypeId == typeId && !a.IsNone &&
                        !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
            .Select(a => a.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public async Task<bool> AddPhotoOpenTagAsync(int typeId, string rawValue)
    {
        var photo = _selectedPhoto;
        if (photo is null || !IsStorageReady)
        {
            return false;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return false;
        }

        try
        {
            var type = _library.TagLibrary.FindType(typeId);
            if (type is null || !type.IsOpen)
            {
                return false;
            }

            if (!OpenTagRules.TryNormalizeValue(rawValue, out var value, out var error))
            {
                ShowToast(error);
                return false;
            }

            if (OpenTagRules.IsNoneKey(type, value))
            {
                ShowToast("该值是无属性保留 key，请直接点击“无”。");
                return false;
            }

            var selectedValues = new List<string>();
            if (type.MultiSelect)
            {
                selectedValues.AddRange(_library.OpenTagAssignments
                    .Where(a => a.ImageId == photo.Record.ImageId && a.TypeId == typeId && !a.IsNone &&
                                !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
                    .Select(a => a.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            }

            if (!selectedValues.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                selectedValues.Add(value);
            }

            await _library.SetImageOpenTagsAsync(photo.Record.ImageId, typeId, selectedValues, _lifetimeCts.Token);
            RefreshAfterTagChange(photo.Record.FilePath);
            ShowToast($"已人工添加开放标签：{TypeDisplayName(type)} = {value}（Override）");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or LibraryStorageException or SqliteException)
        {
            RefreshSelectedPhotoTags();
            ShowToast($"保存标签失败：{ex.Message}");
            return false;
        }
    }

    private void RefreshAfterTagChange(string selectedPath)
    {
        LoadTagAssignmentsFromLibrary();
        RebuildTagFilters();
        RefreshSelectedPhotoTags();
        RebuildProjection(selectedPath);
        NotifyEmptyState();
    }

    private static string OpenAssignmentSignature(ImageOpenTagAssignment assignment)
        => assignment.TypeId + "|" + (assignment.IsNone ? "<none>" : assignment.Value);

    private void RefreshAfterAiTagsApplied(IReadOnlyList<Guid> imageIds)
    {
        var affected = imageIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (affected.Count == 0)
        {
            RefreshSelectedPhotoTags();
            return;
        }

        var oldOpen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var imageId in affected)
        {
            if (!_openTagAssignmentsByImage.TryGetValue(imageId, out var byType))
            {
                continue;
            }

            foreach (var rows in byType.Values)
            {
                foreach (var assignment in rows)
                {
                    oldOpen.Add(OpenAssignmentSignature(assignment));
                }
            }
        }

        foreach (var imageId in affected)
        {
            _tagAssignmentsByImage.Remove(imageId);
            _openTagAssignmentsByImage.Remove(imageId);
            var closedByType = new Dictionary<int, List<ImageTagAssignment>>();
            foreach (var assignment in _library.GetImageTagAssignments(imageId))
            {
                if (!closedByType.TryGetValue(assignment.TypeId, out var rows))
                {
                    rows = new List<ImageTagAssignment>();
                    closedByType[assignment.TypeId] = rows;
                }

                rows.Add(assignment);
            }

            if (closedByType.Count > 0)
            {
                _tagAssignmentsByImage[imageId] = closedByType;
            }

            var openByType = new Dictionary<int, List<ImageOpenTagAssignment>>();
            foreach (var assignment in _library.GetImageOpenTagAssignments(imageId))
            {
                if (!openByType.TryGetValue(assignment.TypeId, out var rows))
                {
                    rows = new List<ImageOpenTagAssignment>();
                    openByType[assignment.TypeId] = rows;
                }

                rows.Add(assignment);
            }

            if (openByType.Count > 0)
            {
                _openTagAssignmentsByImage[imageId] = openByType;
            }
        }

        var newOpen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var imageId in affected)
        {
            if (!_openTagAssignmentsByImage.TryGetValue(imageId, out var byType))
            {
                continue;
            }

            foreach (var rows in byType.Values)
            {
                foreach (var assignment in rows)
                {
                    newOpen.Add(OpenAssignmentSignature(assignment));
                }
            }
        }

        if (!oldOpen.SetEquals(newOpen))
        {
            RebuildTagFilters();
        }

        var projectionChanged = false;
        if (!_isAlbumsContent && HasActiveTagFilters)
        {
            foreach (var imageId in affected)
            {
                if (!_recordsById.TryGetValue(imageId, out var record))
                {
                    continue;
                }

                var matches = MatchesGalleryFilters(record);
                if (_displayPhotoIds.Contains(imageId) != matches)
                {
                    projectionChanged = true;
                    break;
                }
            }
        }

        if (projectionChanged)
        {
            RebuildProjection(_selectedPhoto?.Record.FilePath);
            NotifyEmptyState();
            NotifyContentState();
        }

        if (_selectedPhoto is not null && affected.Contains(_selectedPhoto.Record.ImageId))
        {
            RefreshSelectedPhotoTags();
        }
    }

    // -----------------------------------------------------------------
    // AI bridge queue: automatic import, single/batch updates, polling
    // -----------------------------------------------------------------

    private async Task InitializeAiQueueAsync()
    {
        await _aiLifecycleGate.WaitAsync();
        try
        {
            await StopAiQueueCoreAsync();
            await StartAiQueueCoreAsync();
        }
        finally
        {
            _aiLifecycleGate.Release();
        }
    }

    private async Task StartAiQueueCoreAsync()
    {
        if (_disposed || !_isStorageReady)
        {
            return;
        }

        try
        {
            var queue = new AiTagQueueService(_paths, _library);
            await queue.InitializeAsync(_lifetimeCts.Token).ConfigureAwait(true);
            _aiQueue = queue;
            // Existing inbox results are applied without any network access or API key.
            await PollAiQueueOnceAsync(queue, _lifetimeCts.Token).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }

            var host = new AiWorkerHost();
            var snapshot = CreateAiSettingsSnapshot();
            host.StateChanged += OnAiHostStateChanged;
            host.PollCompleted += OnAiHostPollCompleted;
            host.OutcomeObserved += OnAiHostOutcomeObserved;
            _aiWorkerHost = host;
            await host.StartAsync(
                    queue,
                    q => CreateAiTaggingWorker(q, snapshot),
                    _lifetimeCts.Token)
                .ConfigureAwait(true);
            RefreshAiWorkerStatus();
            RefreshAiQueueVisualState();
            NotifyAiProperties();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            await StopAiQueueCoreAsync().ConfigureAwait(true);
            AiQueueStatusText = "AI 标签队列：不可用";
            DshCliStatusText = "AI worker：未就绪";
            AiCredentialStatusText = ComputeAiCredentialStatus(null);
            OnPropertyChanged(nameof(SelectedPhotoAiPending));
        }
    }

    private IAiTaggingWorker CreateAiTaggingWorker(AiTagQueueService queue, AppSettings snapshot)
    {
        if (snapshot.AiMigrationPending || snapshot.AiMigrationNeedsCustomEndpointConfirmation)
        {
            return new UnavailableAiTaggingWorker(
                "旧版 AI 凭据迁移尚未完成，API 任务保持等待；请在设置 → 标签与 AI → 模型连接中完成迁移。");
        }

        if (string.Equals(snapshot.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
        {
            return new DshCliTagWorker(queue, snapshot);
        }

        if (string.Equals(snapshot.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            return new BuiltinApiTagWorker(
                queue, _library, snapshot, null, _aiCredentialStore, _aiLocalState);
        }

        return new UnavailableAiTaggingWorker(
            $"未知 AI 引擎“{snapshot.AiTaggingEngine}”，等待在模型连接中选择；不会自动发送任务。");
    }

    private void OnAiHostStateChanged()
    {
        if (_disposed)
        {
            return;
        }

        RefreshAiWorkerStatus();
        ScheduleAiQueueVisualStateRefresh();
    }

    private void OnAiHostPollCompleted(AiTagPollResult result)
    {
        if (_disposed)
        {
            return;
        }

        HandleAiPollResult(result);
    }

    private void OnAiHostOutcomeObserved(AiTagWorkerOutcome outcome)
    {
        if (_disposed)
        {
            return;
        }

        ScheduleAiQueueVisualStateRefresh();
        if (outcome.Success)
        {
            return;
        }

        RefreshAiWorkerStatus();
        if (outcome.Paused)
        {
            var message = string.IsNullOrWhiteSpace(outcome.Error) ? "等待凭据" : outcome.Error;
            if (message.Length > 160)
            {
                message = message[..160] + "…";
            }

            ShowToast("AI 连接已暂停（任务保持 queued）：" + message);
            return;
        }

        if (!string.IsNullOrWhiteSpace(outcome.Error))
        {
            var message = outcome.Error.Length > 220 ? outcome.Error[..220] + "…" : outcome.Error;
            ShowToast(message.StartsWith("AI ", StringComparison.Ordinal) ? message : "AI 标签处理失败：" + message);
        }
    }

    private void HandleAiPollResult(AiTagPollResult result)
    {
        ScheduleAiQueueVisualStateRefresh();
        if (result.AppliedThisPoll > 0)
        {
            if (result.AppliedImageIds.Count > 0)
            {
                RefreshAfterAiTagsApplied(result.AppliedImageIds);
            }
            else
            {
                RefreshFromLibrary(_selectedPhoto?.Record.FilePath);
                NotifyEmptyState();
            }

            ShowToast($"AI 标签已更新 · {result.AppliedThisPoll} 个阶段已应用（画面标签立即可筛选，人工 Override 保持不变）");
        }
        else if (result.FailedThisPoll > 0)
        {
            ShowToast($"AI 标签结果有 {result.FailedThisPoll} 个任务校验失败，已归档");
        }
    }

    private async Task StopAiQueueCoreAsync()
    {
        var host = _aiWorkerHost;
        _aiWorkerHost = null;
        if (host is not null)
        {
            host.StateChanged -= OnAiHostStateChanged;
            host.PollCompleted -= OnAiHostPollCompleted;
            host.OutcomeObserved -= OnAiHostOutcomeObserved;
            try
            {
                await host.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception)
            {
            }
        }

        _aiQueue = null;
        _isAiQueuePolling = false;
        _aiQueuedImageIds.Clear();
        AiQueueStatusText = "AI 标签队列：空闲";
        AiQueuePerformanceText = "速度：等待估算 · 成功率：— · 预计剩余：等待估算";
        IsAiTagUpdateRunning = false;
        IsAiTagUpdateIndeterminate = false;
        AiTagUpdateProgressValue = 0;
        AiTagUpdateStatusText = string.Empty;
        DshCliStatusText = "AI worker：未检测";
        _aiCredentialStatusText = ComputeAiCredentialStatus(PrimaryTaggingProfile);
        OnPropertyChanged(nameof(SelectedPhotoAiPending));
    }

    private void StopAiQueue()
    {
        var host = _aiWorkerHost;
        _aiWorkerHost = null;
        if (host is not null)
        {
            host.StateChanged -= OnAiHostStateChanged;
            host.PollCompleted -= OnAiHostPollCompleted;
            host.OutcomeObserved -= OnAiHostOutcomeObserved;
            try
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        _aiQueue = null;
        _isAiQueuePolling = false;
        _aiQueuedImageIds.Clear();
        AiQueueStatusText = "AI 标签队列：空闲";
        AiQueuePerformanceText = "速度：等待估算 · 成功率：— · 预计剩余：等待估算";
        IsAiTagUpdateRunning = false;
        IsAiTagUpdateIndeterminate = false;
        AiTagUpdateProgressValue = 0;
        AiTagUpdateStatusText = string.Empty;
        DshCliStatusText = "AI worker：未检测";
        _aiCredentialStatusText = ComputeAiCredentialStatus(PrimaryTaggingProfile);
        OnPropertyChanged(nameof(SelectedPhotoAiPending));
    }

    private async Task PollAiQueueOnceAsync(AiTagQueueService queue, CancellationToken cancellationToken)
    {
        if (_disposed || !_isStorageReady || !ReferenceEquals(queue, _aiQueue) || _isAiQueuePolling)
        {
            return;
        }

        _isAiQueuePolling = true;
        try
        {
            var result = await queue.PollAndApplyAsync(cancellationToken).ConfigureAwait(true);
            HandleAiPollResult(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            AiQueueStatusText = "AI 标签队列：读取结果失败（错误已脱敏）";
        }
        finally
        {
            _isAiQueuePolling = false;
        }
    }

    private void RefreshAiWorkerStatus()
    {
        var worker = _aiWorkerHost?.Worker;
        DshCliStatusText = worker?.DisplayStatus ??
                           (string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase)
                               ? "内置 API：未就绪"
                               : "AI worker：未检测");
        AiCredentialStatusText = ComputeAiCredentialStatus(PrimaryTaggingProfile, worker);
    }

    public string ComputeAiCredentialStatus(AiConnectionProfile? profile, IAiTaggingWorker? worker = null)
    {
        if (profile is null)
        {
            return string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase)
                ? "DSH 登录：由兼容 CLI 管理"
                : "本机 Key：未配置（未选择连接）";
        }

        if (!AiCredentialService.TryGetTargetName(profile, out _, out _))
        {
            return "本机 Key：连接配置无效";
        }

        var pauseKey = profile.Id + "/" + AiEndpoint.GetEndpointHash(profile);
        var pauseReason = worker is BuiltinApiTagWorker builtin && builtin.PauseReason is not null
            ? builtin.PauseReason
            : _aiLocalState.GetPauseReason(pauseKey);
        if (pauseReason == AiPauseReasons.StateUnavailable)
        {
            return "无法读取本机暂停状态，已停止发送。";
        }

        if (pauseReason == AiPauseReasons.Authentication)
        {
            return "本机 Key：鉴权失败（连接已暂停，等待替换或恢复）";
        }

        var resolution = AiCredentialService.Resolve(_aiCredentialStore, profile);
        if (resolution.StorageUnavailable)
        {
            return "本机 Key：凭据库不可用";
        }

        if (resolution.Source == AiCredentialSource.SavedLocal)
        {
            return pauseReason == AiPauseReasons.UserKeepPaused
                ? "本机 Key：已保存 · 连接已暂停"
                : "本机 Key：已保存（当前 Windows 用户本机）";
        }

        if (resolution.Source == AiCredentialSource.EnvironmentFallback)
        {
            return "本机 Key：未保存 · 使用环境变量 DEEPSEEK_API_KEY";
        }

        return pauseReason == AiPauseReasons.UserKeepPaused
            ? "本机 Key：未配置 · 连接已暂停"
            : "本机 Key：未配置";
    }

    private sealed record AiQueueVisualSnapshot(
        HashSet<Guid> QueuedImageIds,
        string StatusText,
        string PerformanceText,
        bool IsUpdateRunning,
        string UpdateStatusText,
        double UpdateProgressValue,
        bool UpdateIndeterminate);

    private static AiQueueVisualSnapshot EmptyAiQueueSnapshot(string status = "AI 标签队列：空闲")
        => new(new HashSet<Guid>(), status,
            "速度：等待估算 · 成功率：— · 预计剩余：等待估算",
            false, string.Empty, 0, false);

    private void RefreshAiQueueVisualState()
    {
        if (_disposed)
        {
            return;
        }

        var snapshot = BuildAiQueueVisualSnapshot(_aiQueue, _aiWorkerHost, CreateAiSettingsSnapshot());
        ApplyAiQueueVisualSnapshot(snapshot);
    }

    private void ScheduleAiQueueVisualStateRefresh()
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Increment(ref _aiQueueVisualRefreshRequested);
        KickAiQueueVisualRefreshLoop();
    }

    private void KickAiQueueVisualRefreshLoop()
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _aiQueueVisualRefreshRunning, 1, 0) == 0)
        {
            _ = RunAiQueueVisualRefreshLoopAsync();
        }
    }

    private async Task RunAiQueueVisualRefreshLoopAsync()
    {
        var handled = -1;
        try
        {
            while (!_disposed)
            {
                await Task.Delay(60).ConfigureAwait(false);
                if (_disposed)
                {
                    break;
                }

                handled = Volatile.Read(ref _aiQueueVisualRefreshRequested);
                AiTagQueueService? queue = null;
                AiWorkerHost? host = null;
                AppSettings? settings = null;
                await _dispatcher.InvokeAsync(new Action(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    queue = _aiQueue;
                    host = _aiWorkerHost;
                    settings = CreateAiSettingsSnapshot();
                }));
                if (_disposed)
                {
                    break;
                }

                var snapshot = queue is null || settings is null
                    ? EmptyAiQueueSnapshot()
                    : await Task.Run(() => BuildAiQueueVisualSnapshot(queue, host, settings)).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(new Action(() =>
                {
                    if (!_disposed && ReferenceEquals(queue, _aiQueue))
                    {
                        ApplyAiQueueVisualSnapshot(snapshot);
                    }
                }));

                if (Volatile.Read(ref _aiQueueVisualRefreshRequested) == handled)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            handled = Volatile.Read(ref _aiQueueVisualRefreshRequested);
        }
        finally
        {
            Interlocked.Exchange(ref _aiQueueVisualRefreshRunning, 0);
            if (!_disposed && Volatile.Read(ref _aiQueueVisualRefreshRequested) != handled)
            {
                KickAiQueueVisualRefreshLoop();
            }
        }
    }

    private void ApplyAiQueueVisualSnapshot(AiQueueVisualSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            try
            {
                _dispatcher.BeginInvoke(new Action(() => ApplyAiQueueVisualSnapshot(snapshot)));
            }
            catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
            {
            }

            return;
        }

        _aiQueuedImageIds = snapshot.QueuedImageIds;
        AiQueueStatusText = snapshot.StatusText;
        AiQueuePerformanceText = snapshot.PerformanceText;
        IsAiTagUpdateRunning = snapshot.IsUpdateRunning;
        IsAiTagUpdateIndeterminate = snapshot.UpdateIndeterminate;
        AiTagUpdateProgressValue = snapshot.UpdateProgressValue;
        AiTagUpdateStatusText = snapshot.UpdateStatusText;
        OnPropertyChanged(nameof(SelectedPhotoAiPending));
    }

    private static AiQueueVisualSnapshot BuildAiQueueVisualSnapshot(
        AiTagQueueService? queue,
        AiWorkerHost? host,
        AppSettings settings)
    {
        if (queue is null)
        {
            return EmptyAiQueueSnapshot();
        }

        try
        {
            var queuedIds = new HashSet<Guid>(queue.GetQueuedImageIds());
            var builtin = host?.Worker as BuiltinApiTagWorker;
            IReadOnlyDictionary<string, string>? pausedReasons = null;
            try
            {
                pausedReasons = builtin?.PausedConnectionReasons;
            }
            catch (Exception)
            {
            }

            var dsh = string.Equals(settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase);
            var batchId = dsh ? null : queue.GetDisplayBatchId();
            if (batchId is null)
            {
                var legacy = queue.GetSummary(legacyOnly: true);
                var engine = dsh ? "DSH CLI" : "兼容任务";
                var status = $"{engine}：等待 {legacy.QueuedCount} · 已应用 {legacy.AppliedCount} · 失败 {legacy.FailedCount}" +
                             (host?.IsProcessing == true ? " · 处理中" : "");
                var active = legacy.QueuedCount > 0;
                return new AiQueueVisualSnapshot(
                    queuedIds,
                    status,
                    string.Empty,
                    active,
                    active
                        ? $"AI 标签更新（{engine}） · 等待 {legacy.QueuedCount} · 已应用 {legacy.AppliedCount} · 失败 {legacy.FailedCount}"
                        : string.Empty,
                    0,
                    active);
            }

            var summary = queue.GetBatchSummary(
                batchId: batchId,
                pausedProfiles: pausedReasons?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                concurrency: Math.Clamp(settings.AiMaxConcurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : settings.AiMaxConcurrency, 1, 8));
            var pausedCount = summary.PausedCount;
            string statusText;
            if (summary.ImageCount == 0)
            {
                statusText = "AI 标签队列：空闲";
            }
            else
            {
                statusText =
                    $"AI 标签（当前批次）：等待 {summary.QueuedCount} · 画面已可用 {summary.VisualAvailableCount} · 待研究 {summary.ResearchPendingCount} · " +
                    $"运行中 {summary.RunningCount} · 暂停 {summary.PausedCount} · 失败 {summary.FailedCount}" +
                    (summary.ResearchFailedCount > 0 ? $"（画面已保存/研究失败 {summary.ResearchFailedCount}）" : string.Empty) +
                    $" · 完成 {summary.CompletedCount} · 取消/取代 {summary.CancelledOrSupersededCount}";
                statusText += $" · 画面请求 {summary.VisualRequestCount} · 研究请求 {summary.ResearchRequestCount} · 重试 {summary.RetryCount}";
                if (summary.SetAccelerationEnabled)
                {
                    statusText += $" · 套图预判 {summary.SetScreeningRequestCount} · 套图比较 {summary.SetComparisonRequestCount} · 复用字段 {summary.SetReusedFieldCount} · 套图回退 {summary.SetFallbackCount}";
                }
            }

            if (pausedCount > 0 && builtin is not null)
            {
                var names = (pausedReasons ?? builtin.PausedConnectionReasons).Keys
                    .Select(id => settings.FindAiProfile(id)?.Name ?? "模型连接");
                statusText += " · 暂停连接：" + string.Join("、", names);
            }
            else if (host?.IsProcessing == true)
            {
                statusText += " · AI 处理中";
            }

            var throughput = summary.ImagesPerMinute is { } perMinute
                ? $"{perMinute:0.0} 张/分"
                : "等待估算";
            var successRate = summary.SuccessRate is { } rate
                ? $"{rate * 100:0}%"
                : "—";
            var eta = summary.EstimateUnavailable || summary.EstimatedRemaining is null
                ? "等待估算"
                : summary.EstimatedRemaining.Value <= TimeSpan.Zero
                    ? "已完成"
                    : summary.EstimatedRemaining.Value.TotalHours >= 1
                        ? $"{summary.EstimatedRemaining.Value.TotalHours:0.0} 小时"
                        : summary.EstimatedRemaining.Value.TotalMinutes >= 1
                            ? $"{summary.EstimatedRemaining.Value.TotalMinutes:0.0} 分钟"
                            : $"{Math.Ceiling(summary.EstimatedRemaining.Value.TotalSeconds):0} 秒";
            var stageText = string.Join("；", summary.StageDurations
                .Where(kv => kv.Value.HttpAttempts > 0 || kv.Value.WritebackMilliseconds > 0)
                .Select(kv =>
                    $"{(kv.Key == AiTagStages.Visual ? "画面" : "研究")} 排队 {kv.Value.QueueMilliseconds}ms / " +
                    $"编码 {kv.Value.EncodeMilliseconds}ms / HTTP {kv.Value.HttpMilliseconds}ms / " +
                    $"退避 {kv.Value.BackoffMilliseconds}ms / 校验 {kv.Value.ValidationMilliseconds}ms / " +
                    $"写回 {kv.Value.WritebackMilliseconds}ms"));
            var performanceText =
                $"速度：{throughput} · 成功率：{successRate} · 预计剩余：{eta}（{summary.EstimateNote}）" +
                (stageText.Length > 0 ? "\n阶段平均耗时：" + stageText : string.Empty);

            var total = summary.ImageCount;
            var resolved = Math.Clamp(summary.ResolvedCount, 0, total);
            var updateRunning = total > 0 && resolved < total;
            var waiting = summary.QueuedCount + summary.ResearchPendingCount;
            var updateStatus = updateRunning
                ? $"AI 标签更新 · 完成 {resolved}/{total} · 运行中 {summary.RunningCount} · 等待 {waiting} · " +
                  $"画面已可用 {Math.Min(total, summary.VisualAvailableCount)} · 失败 {summary.FailedCount}" +
                  (summary.PausedCount > 0 ? $" · 暂停 {summary.PausedCount}" : string.Empty)
                : string.Empty;
            var progressValue = total > 0 ? Math.Clamp(resolved * 100.0 / total, 0, 100) : 0;
            return new AiQueueVisualSnapshot(
                queuedIds,
                statusText,
                performanceText,
                updateRunning,
                updateStatus,
                progressValue,
                false);
        }
        catch (Exception)
        {
            return new AiQueueVisualSnapshot(
                new HashSet<Guid>(),
                "AI 标签队列：读取结果失败（错误已脱敏）",
                "速度：等待估算 · 成功率：— · 预计剩余：等待估算",
                false,
                string.Empty,
                0,
                false);
        }
    }

    public async Task<AiTagEnqueueResult?> EnqueueAiTagUpdateAsync(IReadOnlyList<Guid> imageIds, string reason)
    {
        if (string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
        {
            return await EnqueueLegacyDshAsync(imageIds, reason).ConfigureAwait(true);
        }

        var operationKind = reason == AiTagRunReasons.AutoImport
            ? AiTagOperations.FillMissing
            : AiTagOperations.Update;
        var result = await EnqueueAiTagOperationAsync(imageIds, operationKind, reason).ConfigureAwait(true);
        if (result is null)
        {
            return null;
        }

        return new AiTagEnqueueResult(
            null,
            result.SupersededRunIds,
            result.SkippedImageIds);
    }

    public async Task<AiTagScopedEnqueueResult?> EnqueueAiTagOperationAsync(
        IReadOnlyList<Guid> imageIds,
        string operationKind,
        string reason)
    {
        if (_disposed || !_isStorageReady || _aiQueue is null)
        {
            ShowToast("AI 标签队列尚未就绪。");
            return null;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return null;
        }

        if (!string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
            {
                if (operationKind == AiTagOperations.Update && reason != AiTagRunReasons.AutoImport)
                {
                    await EnqueueLegacyDshAsync(imageIds, reason).ConfigureAwait(true);
                    return new AiTagScopedEnqueueResult(Guid.NewGuid(), Array.Empty<AiTagOperation>(),
                        Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), null);
                }

                ShowToast("DSH CLI 兼容模式仅支持“更新 AI 标签”，不支持分阶段操作。");
                return null;
            }

            ShowToast("当前 AI 引擎未知，请先在模型连接中选择内置 API 或 DSH CLI。");
            return null;
        }

        try
        {
            var distinct = imageIds.Distinct().ToList();
            if (distinct.Count == 0)
            {
                ShowToast("没有可提交的图片。");
                return null;
            }

            var snapshot = CreateAiSettingsSnapshot();
            var result = await _aiQueue.EnqueueScopedAsync(
                snapshot,
                new AiTagOperationRequest(distinct, reason, operationKind),
                _lifetimeCts.Token).ConfigureAwait(true);
            RefreshAiQueueVisualState();
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                ShowToast(result.Error);
                return result;
            }

            if (result.Operations.Count == 0)
            {
                ShowToast(result.SkippedImageIds.Count > 0
                    ? "没有可执行的 AI 目标：类型已被人工 Override、已有有效 AI 值或不在图库中。"
                    : "所选图片已不在图库中。");
                return result;
            }

            var skippedText = result.SkippedImageIds.Count > 0
                ? $" · 跳过 {result.SkippedImageIds.Count} 张（无可执行目标）"
                : string.Empty;
            ShowToast($"已提交“{AiTagOperations.DisplayName(operationKind)}”（{result.Operations.Count} 张）{skippedText}，按当前策略分阶段处理…");
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or SqliteException)
        {
            ShowToast($"提交 AI 标签任务失败：{ex.Message}");
            return null;
        }
    }

    public async Task<bool> RetryFailedAiStagesAsync(IReadOnlyList<Guid> imageIds)
    {
        if (_disposed || !_isStorageReady || _aiQueue is null)
        {
            ShowToast("AI 标签队列尚未就绪。");
            return false;
        }

        if (!string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("仅内置 API 支持按阶段重试失败任务。");
            return false;
        }

        try
        {
            var targetIds = imageIds.ToHashSet();
            var candidates = _aiQueue.GetRetryableOperations()
                .Where(o => targetIds.Contains(o.ImageId)).ToList();
            if (candidates.Count == 0)
            {
                ShowToast("所选图片没有可重试的失败 AI 阶段。");
                return false;
            }

            var retried = 0;
            string? lastError = null;
            foreach (var operation in candidates)
            {
                var result = await _aiQueue.RetryFailedStageAsync(operation.OperationId, _lifetimeCts.Token)
                    .ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    lastError = result.Error;
                    continue;
                }

                if (result.Operations.Count > 0)
                {
                    retried++;
                }
            }

            RefreshAiQueueVisualState();
            if (retried == 0)
            {
                ShowToast(lastError ?? "失败阶段重试时目标已无效，未发送请求。");
                return false;
            }

            ShowToast($"已按原目标重试 {retried} 个失败阶段，不重复已成功阶段。");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or SqliteException)
        {
            ShowToast("重试失败阶段失败：" + ex.Message);
            return false;
        }
    }

    private async Task<AiTagEnqueueResult?> EnqueueLegacyDshAsync(IReadOnlyList<Guid> imageIds, string reason)
    {
        if (_disposed || !_isStorageReady || _aiQueue is null)
        {
            ShowToast("AI 标签队列尚未就绪。");
            return null;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return null;
        }

        var binding = CreateCurrentExecutionBinding(out var bindingError);
        if (binding is null)
        {
            ShowToast(bindingError ?? "请先在设置 → 标签与 AI → 模型连接中完成配置。");
            return null;
        }

        try
        {
            var distinct = imageIds.Distinct().ToList();
            if (distinct.Count == 0)
            {
                ShowToast("没有可提交的图片。");
                return null;
            }

            const int maxImagesPerRun = 4;
            var results = new List<AiTagEnqueueResult>();
            for (var offset = 0; offset < distinct.Count; offset += maxImagesPerRun)
            {
                var chunk = distinct.GetRange(offset, Math.Min(maxImagesPerRun, distinct.Count - offset));
                results.Add(await _aiQueue.EnqueueAsync(chunk, reason, binding, _lifetimeCts.Token));
            }

            RefreshAiQueueVisualState();
            var submittedRuns = results.Where(r => r.Run is not null).Select(r => r.Run!).ToList();
            var skipped = results.Sum(r => r.SkippedAllManualImageIds.Count);
            if (submittedRuns.Count == 0)
            {
                ShowToast(skipped > 0
                    ? "没有可更新的目标类型：所选图片的类型都已被人工 Override，或画面识别已跳过仅开放的自定义类型。"
                    : "所选图片已不在图库中。");
                return results.FirstOrDefault();
            }

            var submittedImages = submittedRuns.Sum(r => r.ImageCount);
            var skippedText = skipped > 0 ? $" · 跳过 {skipped} 张（无可更新目标类型）" : string.Empty;
            var runCount = submittedRuns.Count > 1 ? $"（{submittedRuns.Count} 个任务）" : string.Empty;
            ShowToast($"已提交 AI 标签任务（{submittedImages} 张）{runCount}{skippedText}，DSH CLI 兼容 worker 将按当前连接处理…");
            return new AiTagEnqueueResult(
                submittedRuns[0],
                results.SelectMany(r => r.SupersededRunIds).ToList(),
                results.SelectMany(r => r.SkippedAllManualImageIds).ToList());
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or SqliteException)
        {
            ShowToast($"提交 AI 标签任务失败：{ex.Message}");
            return null;
        }
    }

    public AiTaggingStrategyDraft GetAiTaggingStrategyDraft()
    {
        AiTaggingStrategyRules.NormalizeSettings(_settings);
        return new AiTaggingStrategyDraft(
            _settings.GetEffectiveTaggingStrategy(),
            _settings.AiVisualProfileId ?? _settings.GetVisualAiProfile()?.Id,
            _settings.AiResearchProfileId ?? _settings.GetResearchAiProfile()?.Id,
            _settings.AiSmartRecheckCoser,
            _settings.AiSmartRecheckSourcePlatform,
            _settings.AiSmartRecheckSourceUrl,
            Math.Clamp(_settings.AiMaxConcurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : _settings.AiMaxConcurrency, 1, 8),
            AiTaggingStrategyRules.BuildDisclosure(_settings),
            _settings.AiSmartSetAcceleration);
    }

    public async Task<AiOperationResult> SaveAiTaggingStrategyAsync(
        string strategy,
        string? visualProfileId,
        string? researchProfileId,
        bool recheckCoser,
        bool recheckSourcePlatform,
        bool recheckSourceUrl,
        int maxConcurrency,
        bool? setAcceleration = null)
    {
        await _aiLifecycleGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_aiWorkerHost is { } host)
            {
                await host.StopAsync().ConfigureAwait(true);
            }

            var result = _settingsStore.ApplyAiTaggingStrategyChange(_settings, strategy, visualProfileId,
                researchProfileId, recheckCoser, recheckSourcePlatform, recheckSourceUrl, maxConcurrency,
                setAcceleration);
            await StopAiQueueCoreAsync().ConfigureAwait(true);
            await StartAiQueueCoreAsync().ConfigureAwait(true);
            NotifyAiProperties();
            return result;
        }
        finally
        {
            _aiLifecycleGate.Release();
        }
    }

    public async Task<int> ClearAiVisualCacheAsync()
    {
        if (_aiQueue is null)
        {
            return 0;
        }

        try
        {
            await _aiQueue.ClearVisualCacheAsync(_lifetimeCts.Token).ConfigureAwait(true);
            ShowToast("已清理画面结果复用缓存；已提交标签、研究计划与图库数据保持不变。");
            return 1;
        }
        catch (Exception)
        {
            ShowToast("清理画面结果缓存失败。");
            return 0;
        }
    }

    private AiExecutionBinding? CreateCurrentExecutionBinding(out string? error)
    {
        error = null;
        if (_settings.AiMigrationPending || _settings.AiMigrationNeedsCustomEndpointConfirmation ||
            _settings.AiMigrationConflict)
        {
            error = "旧版 AI 配置迁移尚未完成，请先在设置 → 标签与 AI → 模型连接中处理迁移提示。";
            return null;
        }

        if (string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
        {
            return AiExecutionBinding.ForDsh(_settings);
        }

        if (!string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            error = "当前 AI 引擎未知，请先在模型连接中选择内置 API 或 DSH CLI。";
            return null;
        }

        var profile = _settings.GetActiveAiProfile();
        var errors = AiProfileRules.Validate(profile);
        if (profile is null || errors.Count > 0)
        {
            error = profile is null
                ? "尚未选择模型连接，请先在设置 → 标签与 AI → 模型连接中新建或启用连接。"
                : "模型连接配置无效：" + string.Join(" ", errors);
            return null;
        }

        return AiExecutionBinding.ForProfile(profile);
    }

    public IReadOnlyList<AiConnectionProfile> GetAiProfilesForEditing()
        => _settings.AiProfiles.Select(p => p.Clone()).ToList();

    public AiConnectionProfile? GetSavedAiProfile(string? id)
        => _settings.FindAiProfile(id)?.Clone();

    public string GetAiMigrationWarning() => AiMigrationWarning;


    public async Task<int> CountPendingAiRunsAsync(AiConnectionProfile profile)
    {
        var queue = _aiQueue;
        if (queue is null)
        {
            return 0;
        }

        var normalized = profile.Clone();
        AiProfileRules.Normalize(normalized);
        if (AiProfileRules.Validate(normalized).Count > 0)
        {
            return 0;
        }

        return await queue.CountQueuedRunsMatchingBindingAsync(AiExecutionBinding.ForProfile(normalized))
            .ConfigureAwait(true);
    }

    public async Task<AiOperationResult> ChangeAiProfileAsync(
        AiConnectionProfile draft, AiProfileAction action, string? newKey = null,
        bool clearKey = false, bool confirmReplacement = false, bool resumeConfirmed = false)
    {
        var profile = draft.Clone();
        AiProfileRules.Normalize(profile);
        await _aiLifecycleGate.WaitAsync();
        try
        {
            var restart = UseBuiltinApiForProfile(profile) ||
                          action is AiProfileAction.Activate or AiProfileAction.ActivatePaused;
            if (restart)
            {
                CancelAlbumDiscoveryInternal(resetImmediately: false);
            }

            if (restart && _aiWorkerHost is { } host)
            {
                // Stop network activity before exposing the replacement credential. Keep the
                // queue available until the final pending count is known.
                await host.StopAsync();
            }

            try
            {
                var pending = await CountPendingAiRunsAsync(profile);
                if (pending > 0 && action == AiProfileAction.Activate && !resumeConfirmed)
                {
                    return new(false, "等待中的任务数量已变化，请再次选择是否恢复。");
                }

                return _settingsStore.ApplyAiProfileChange(
                    _settings, _aiLocalState, profile, action, pending > 0,
                    newKey, clearKey, confirmReplacement);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or SqliteException)
            {
                return new(false, "无法确认队列状态，未更新连接。");
            }
            finally
            {
                if (restart)
                {
                    await StopAiQueueCoreAsync();
                    await StartAiQueueCoreAsync();
                }

                RefreshAiWorkerStatus();
                NotifyAiProperties();
            }
        }
        finally
        {
            _aiLifecycleGate.Release();
        }
    }

    private bool UseBuiltinApiForProfile(AiConnectionProfile profile)
        => string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase) &&
           (string.Equals(_settings.ActiveAiProfileId, profile.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_settings.AiVisualProfileId, profile.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_settings.AiResearchProfileId, profile.Id, StringComparison.OrdinalIgnoreCase));

    public Task<AiOperationResult> ClearAiLocalKeyAsync(AiConnectionProfile profile)
        => ChangeAiProfileAsync(profile, AiProfileAction.Save, clearKey: true);

    public Task<AiOperationResult> DeleteAiProfileAsync(AiConnectionProfile profile, bool deleteLocalCredential)
        => ChangeAiProfileAsync(profile, AiProfileAction.Delete, clearKey: deleteLocalCredential);

    public async Task<AiOperationResult> EnableDshAsync()
    {
        CancelAlbumDiscoveryInternal(resetImmediately: false);
        var oldEngine = _settings.AiTaggingEngine;
        _settings.AiTaggingEngine = AiEngines.DshCli;
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _settings.AiTaggingEngine = oldEngine;
            return new(false, "无法保存 AI 引擎选择：" + ex.Message);
        }

        NotifyAiProperties();
        await InitializeAiQueueAsync();
        return new(true, null);
    }

    public async Task<AiOperationResult> ResumeAiPendingAsync()
    {
        await _aiLifecycleGate.WaitAsync();
        try
        {
            if (_aiWorkerHost?.Worker is not BuiltinApiTagWorker builtin)
            {
                return new(false, "请先启用内置 API 连接。");
            }

            try
            {
                builtin.Resume();
            }
            catch (InvalidOperationException ex)
            {
                return new(false, ex.Message);
            }

            RefreshAiWorkerStatus();
            RefreshAiQueueVisualState();
            NotifyAiProperties();
            return new(builtin.IsAvailable, builtin.IsAvailable ? null : builtin.DisplayStatus);
        }
        finally
        {
            _aiLifecycleGate.Release();
        }
    }

    public async Task<AiConnectionTestResult> TestAiConnectionAsync(
        AiConnectionProfile draft,
        string? typedKey)
    {
        var profile = draft.Clone();
        AiProfileRules.Normalize(profile);
        var errors = AiProfileRules.Validate(profile);
        if (errors.Count > 0)
        {
            return new AiConnectionTestResult(false, AiErrorCategory.Configuration,
                "配置错误：" + string.Join(" ", errors));
        }

        string? key = string.IsNullOrWhiteSpace(typedKey) ? null : typedKey.Trim();
        if (key is null)
        {
            var resolution = AiCredentialService.Resolve(_aiCredentialStore, profile);
            if (resolution.StorageUnavailable)
            {
                return new AiConnectionTestResult(false, AiErrorCategory.Configuration,
                    "配置错误：本机凭据库不可用，无法读取已保存的 Key。");
            }

            key = resolution.ApiKey;
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            return new AiConnectionTestResult(false, AiErrorCategory.Configuration,
                "未配置本机 API Key，请输入要测试的 Key（不会保存）。");
        }

        return await AiConnectionTester.TestAsync(profile, key).ConfigureAwait(true);
    }

    public async Task<AiMigrationResult> CompleteAiMigrationAsync(
        bool confirmCustomEndpoint,
        bool overwriteExistingCredential)
    {
        var result = _settingsStore.CompleteLegacyMigration(
            _settings, confirmCustomEndpoint, overwriteExistingCredential);
        NotifyAiProperties();
        if (result.Completed)
        {
            await InitializeAiQueueAsync().ConfigureAwait(true);
        }
        return result;
    }

    public async Task<AiOperationResult> ClearDshCredentialCopyAsync()
    {
        if (!DshCredentialCopyService.TryDeleteAppPrivateCopy(_paths.StoreRoot, out var error))
        {
            return new AiOperationResult(false, error);
        }

        OnPropertyChanged(nameof(DshCredentialCopyExists));
        OnPropertyChanged(nameof(DshCredentialCopyWarning));
        return new AiOperationResult(true, null);
    }

    public IReadOnlyList<string> GetVisualSkippedOpenTypes()
    {
        if (!_isStorageReady)
        {
            return Array.Empty<string>();
        }

        return AiTagScope.GetSkippedVisualOpenTypes(_library.TagLibrary);
    }

    private async Task CancelQueuedAutoImportRunsAsync()
    {
        var queue = _aiQueue;
        if (queue is null || _disposed)
        {
            return;
        }

        try
        {
            var count = await queue.CancelQueuedAutoImportRunsAsync(_lifetimeCts.Token);
            if (count > 0)
            {
                RefreshAiQueueVisualState();
                ShowToast($"已取消 {count} 个等待中的自动 AI 标签任务");
            }
        }
        catch (Exception)
        {
        }
    }

    public async Task CancelAiTagUpdateAsync()
    {
        if (_disposed || !_isStorageReady || _aiQueue is null || IsRelocating)
        {
            ShowToast("当前没有可取消的 AI 标签更新任务。");
            return;
        }

        var queue = _aiQueue;
        try
        {
            int cancelled;
            string message;
            if (string.Equals(_settings.AiTaggingEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
            {
                cancelled = await queue.CancelLegacyQueuedRunsAsync("用户已取消 AI 标签更新。", _lifetimeCts.Token)
                    .ConfigureAwait(true);
                message = cancelled > 0 ? $"已取消 AI 标签更新（{cancelled} 个等待任务）" : "当前没有可取消的 AI 标签更新任务。";
            }
            else
            {
                var batchId = queue.GetDisplayBatchId();
                if (batchId.HasValue)
                {
                    cancelled = await queue.CancelBatchAsync(batchId.Value, "用户已取消 AI 标签更新。", _lifetimeCts.Token)
                        .ConfigureAwait(true);
                    message = cancelled > 0 ? $"已取消 AI 标签更新（{cancelled} 张图片）" : "当前没有可取消的 AI 标签更新任务。";
                }
                else
                {
                    cancelled = await queue.CancelLegacyQueuedRunsAsync("用户已取消 AI 标签更新。", _lifetimeCts.Token)
                        .ConfigureAwait(true);
                    message = cancelled > 0 ? $"已取消 AI 标签更新（{cancelled} 个等待任务）" : "当前没有可取消的 AI 标签更新任务。";
                }
            }

            RefreshAiQueueVisualState();
            ShowToast(message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or SqliteException)
        {
            ShowToast("取消 AI 标签更新失败：" + ex.Message);
        }
    }

    // -----------------------------------------------------------------
    // Generic batch selection + pluggable batch actions
    // -----------------------------------------------------------------

    public void ToggleBatchMode()
    {
        if (_isBatchMode)
        {
            ExitBatchMode();
            return;
        }

        _isBatchMode = true;
        NotifyBatchState();
    }

    public void ExitBatchMode()
    {
        if (!_isBatchMode && _batchSelectedIds.Count == 0)
        {
            return;
        }

        _isBatchMode = false;
        ClearBatchSelectionInternal();
        NotifyBatchState();
    }

    public void ToggleBatchPhoto(PhotoItemViewModel photo)
    {
        if (!_isBatchMode)
        {
            return;
        }

        var id = photo.Record.ImageId;
        if (!_batchSelectedIds.Add(id))
        {
            _batchSelectedIds.Remove(id);
            photo.IsBatchSelected = false;
        }
        else
        {
            photo.IsBatchSelected = true;
        }

        NotifyBatchSelectionChanged();
    }

    public SourceTools SourceTools => _library.SourceTools;
    public HashSet<string> ConfirmedLinks(Guid imageId) => _library.OpenTagAssignments
        .Where(a => a.ImageId == imageId && a.IsManual && !a.IsNone &&
                    a.TypeId == _library.TagLibrary.FindType("source_url")?.TypeId &&
                    !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
        .Select(a => a.Value).ToHashSet();
    public SourceHistory SourceHistoryFor(ImageRecord image) => _library.GetSourceHistory(image);
    public async Task ReviewSourceAsync(ImageRecord image, string link, bool exclude, bool undo)
    {
        var decision = undo ? SourceDecision.UndoExclusion : exclude ? SourceDecision.Exclude : SourceDecision.Confirm;
        await _library.ReviewSourceAsync(image, link, decision, _lifetimeCts.Token);
        RefreshAfterTagChange(image.FilePath);
    }

    public IEnumerable<string> GetPostLinks(Guid imageId)
    {
        if (_library.TagLibrary.FindType("source_url") is not { IsOpen: true } type) return [];
        var links = _library.OpenTagAssignments.Where(a => a.ImageId == imageId && a.TypeId == type.TypeId &&
            !a.IsNone && !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a)).Select(a => a.Value);
        var pending = _library.UnverifiedTags.Where(u => u.ImageId == imageId && u.TypeId == type.TypeId)
            .Select(u => u.ValueKey);
        return links.Concat(pending).Distinct();
    }

    public void SelectSuspectSources()
    {
        if (!_isBatchMode || _library.TagLibrary.FindType("source_url") is not { IsOpen: true } type) return;
        var ids = SourceReview.FindSuspects(_library, type);
        var matches = _displayPhotos.Where(photo => ids.Contains(photo.Record.ImageId)).ToList();
        if (matches.Count == 0)
        {
            ShowToast("当前视图没有待确认、重复或与文件名冲突的 AI 原帖。");
            return;
        }
        ClearBatchSelection();
        foreach (var photo in matches)
        {
            _batchSelectedIds.Add(photo.Record.ImageId);
            photo.IsBatchSelected = true;
        }
        NotifyBatchSelectionChanged();
        ShowToast($"已选 {matches.Count} 张可疑原帖图片，可用「深度研究来源」复核。");
    }

    public void SelectAllVisibleBatch()
    {
        if (!_isBatchMode)
        {
            return;
        }

        foreach (var photo in _displayPhotos)
        {
            _batchSelectedIds.Add(photo.Record.ImageId);
            photo.IsBatchSelected = true;
        }

        NotifyBatchSelectionChanged();
    }

    public void ClearBatchSelection()
    {
        if (_batchSelectedIds.Count == 0)
        {
            return;
        }

        ClearBatchSelectionInternal();
        NotifyBatchSelectionChanged();
    }

    private void ClearBatchSelectionInternal()
    {
        if (_batchSelectedIds.Count > 0)
        {
            var selected = _batchSelectedIds.ToHashSet();
            foreach (var vm in _vmsByPath.Values)
            {
                if (selected.Contains(vm.Record.ImageId))
                {
                    vm.IsBatchSelected = false;
                }
            }
        }

        _batchSelectedIds.Clear();
    }

    private void SyncBatchSelectionAfterRefresh()
    {
        if (_batchSelectedIds.Count > 0)
        {
            var existing = _records.Select(r => r.ImageId).ToHashSet();
            _batchSelectedIds.RemoveWhere(id => !existing.Contains(id));
        }

        foreach (var vm in _vmsByPath.Values)
        {
            vm.IsBatchSelected = _batchSelectedIds.Contains(vm.Record.ImageId);
        }

        NotifyBatchState();
    }

    private void NotifyBatchState()
    {
        OnPropertyChanged(nameof(IsBatchMode));
        OnPropertyChanged(nameof(IsBatchActionBarVisible));
        OnPropertyChanged(nameof(BatchModeButtonText));
        NotifyBatchSelectionChanged();
    }

    private void NotifyBatchSelectionChanged()
    {
        OnPropertyChanged(nameof(BatchSelectedCount));
        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(CanCreateAlbumFromSelection));
        OnPropertyChanged(nameof(CanAddSelectionToAlbum));
        OnPropertyChanged(nameof(CanRecognizeSelection));
        OnPropertyChanged(nameof(BatchSelectionCountText));
    }

    public async Task ExecuteBatchActionAsync(string actionId)
    {
        if (!IsStorageReady)
        {
            ShowToast("图库尚未就绪。");
            return;
        }

        if (IsRelocating)
        {
            ShowToast("正在迁移数据位置，请稍候…");
            return;
        }

        if (_batchSelectedIds.Count == 0)
        {
            ShowToast("请先勾选要处理的图片。");
            return;
        }

        var ids = _batchSelectedIds.ToList();
        switch (actionId)
        {
            case "update-ai-tags":
                await EnqueueAiTagUpdateAsync(ids, AiTagRunReasons.BatchUpdate);
                ExitBatchMode();
                break;
            case "fill-ai-tags":
                await EnqueueAiTagOperationAsync(ids, AiTagOperations.FillMissing, AiTagRunReasons.BatchUpdate);
                ExitBatchMode();
                break;
            case "refresh-ai-visual":
                await EnqueueAiTagOperationAsync(ids, AiTagOperations.VisualRefresh, AiTagRunReasons.BatchUpdate);
                ExitBatchMode();
                break;
            case "research-ai-sources":
                await EnqueueAiTagOperationAsync(ids, AiTagOperations.ResearchSources, AiTagRunReasons.BatchUpdate);
                ExitBatchMode();
                break;
            case "retry-ai-failed":
                await RetryFailedAiStagesAsync(ids);
                ExitBatchMode();
                break;
            case "delete-from-library":
                await RemovePhotosBatchAsync(ids);
                break;
        }
    }

    private async Task RemovePhotosBatchAsync(IReadOnlyList<Guid> ids)
    {
        if (!CanScan)
        {
            ShowToast(_hasStorageError ? "图库数据位置不可用，请先恢复数据位置。" : "正在扫描或迁移，请稍候…");
            return;
        }

        BatchRemoveResult? batch = null;
        var summary = await RunScanAsync(async token =>
        {
            batch = await _library.RemoveImagesAsync(ids, token).ConfigureAwait(true);
            return batch.Scan;
        }, showSummary: false);
        if (summary is null || batch is null)
        {
            return;
        }

        ExitBatchMode();
        if (batch.RemovedCount == 0)
        {
            ShowToast("所选图片已经不在图库中。");
            return;
        }

        var missing = batch.MissingCount > 0 ? $" · 另有 {batch.MissingCount} 张已不在图库" : string.Empty;
        ShowToast($"已从图库移除 {batch.RemovedCount} 张图片 · 原文件未被删除{missing}");
    }

    private void RefreshSourceFilters()
    {
        var filters = new List<SourceFilterViewModel>
        {
            new("全部图片", null, _records.Count, isAll: true, isAvailable: true)
        };

        foreach (var sourceRecord in _library.SourceRecords)
        {
            var source = sourceRecord.RootPath;
            var isSingleFile = sourceRecord.Kind == LibrarySourceKind.File;
            var count = _records.Count(r => IsRecordInSource(r, sourceRecord));
            filters.Add(new SourceFilterViewModel(
                sourceRecord.EffectiveDisplayName,
                source,
                count,
                isAll: false,
                isAvailable: isSingleFile ? File.Exists(source) : Directory.Exists(source),
                sourceId: sourceRecord.SourceId,
                isSingleFile: isSingleFile));
        }

        if (_selectedSourcePath is not null &&
            !filters.Any(f => !f.IsAll && string.Equals(f.FullPath, _selectedSourcePath, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedSourcePath = null;
            _settings.SelectedSource = null;
        }

        foreach (var filter in filters)
        {
            filter.IsSelected = filter.IsAll
                ? _selectedSourcePath is null
                : string.Equals(filter.FullPath, _selectedSourcePath, StringComparison.OrdinalIgnoreCase);
        }

        Sources.Clear();
        foreach (var filter in filters)
        {
            Sources.Add(filter);
        }
    }

    private void RefreshSourceSelection()
    {
        foreach (var filter in Sources)
        {
            filter.IsSelected = filter.IsAll
                ? _selectedSourcePath is null
                : string.Equals(filter.FullPath, _selectedSourcePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SelectSource(SourceFilterViewModel filter)
    {
        var path = filter.IsAll ? null : filter.FullPath;
        if (string.Equals(_selectedSourcePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ExitBatchMode();
        _selectedSourcePath = path;
        _settings.SelectedSource = path;
        RefreshSourceSelection();
        RefreshAlbumViews();
        RebuildProjection();
        NotifyEmptyState();
        NotifyContentState();
        SaveSettingsSafe();
    }

    private void RebuildProjection(string? preferredSelectionPath = null)
    {
        if (_isAlbumsContent)
        {
            RebuildAlbumProjection(preferredSelectionPath);
            return;
        }

        var filtered = new List<ImageRecord>(_records.Count);
        foreach (var record in _records)
        {
            if (MatchesGalleryFilters(record))
            {
                filtered.Add(record);
            }
        }

        filtered.Sort(PhotoComparer.Create(_sortField, _sortDescending));
        var items = new List<PhotoItemViewModel>(filtered.Count);
        for (var i = 0; i < filtered.Count; i++)
        {
            if (_vmsByPath.TryGetValue(filtered[i].FilePath, out var vm))
            {
                vm.DisplayIndex = i;
                items.Add(vm);
            }
        }

        _displayPhotos = items;
        _displayPhotoIds = items.Select(vm => vm.Record.ImageId).ToHashSet();
        OnPropertyChanged(nameof(Photos));
        BuildRows();

        PhotoItemViewModel? target = null;
        if (!string.IsNullOrEmpty(preferredSelectionPath) &&
            _vmsByPath.TryGetValue(preferredSelectionPath, out var preferred) &&
            items.Contains(preferred))
        {
            target = preferred;
        }
        else if (_selectedPhoto is not null && items.Contains(_selectedPhoto))
        {
            target = _selectedPhoto;
        }
        else if (items.Count > 0)
        {
            target = items[0];
        }

        SetSelectedPhoto(target);
        OnPropertyChanged(nameof(SelectedIndexDisplay));
        OnPropertyChanged(nameof(HasPhotos));
        OnPropertyChanged(nameof(IsEmptyVisible));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(ScopeSubtitle));
    }

    private bool MatchesGalleryFilters(ImageRecord record)
    {
        var inSource = true;
        if (_selectedSourcePath is { } sourcePath)
        {
            var selectedSource = _library.SourceRecords.FirstOrDefault(s =>
                string.Equals(s.RootPath, _selectedSourcePath, StringComparison.OrdinalIgnoreCase));
            inSource = selectedSource is not null
                ? IsRecordInSource(record, selectedSource)
                : PathUtility.IsUnder(record.FilePath, sourcePath);
        }

        return inSource && MatchesTagFilters(record);
    }

    private void BuildRows()
    {
        var rows = new List<PhotoRowViewModel>((_displayPhotos.Count + _columns - 1) / Math.Max(1, _columns));
        for (var start = 0; start < _displayPhotos.Count; start += _columns)
        {
            var length = Math.Min(_columns, _displayPhotos.Count - start);
            var items = new PhotoItemViewModel[length];
            for (var j = 0; j < length; j++)
            {
                items[j] = _displayPhotos[start + j];
            }

            rows.Add(new PhotoRowViewModel(items));
        }

        _rows = rows;
        OnPropertyChanged(nameof(Rows));
    }

    /// <summary>Called (debounced) by the window after its grid viewport changes width.</summary>
    public void UpdateAvailableGridWidth(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        var usable = Math.Max(1, viewportWidth - ScrollbarReserve);
        var columns = Math.Max(1, (int)Math.Floor((usable + CardGap) / (CardWidth + CardGap)));
        if (columns == _columns)
        {
            return;
        }

        _columns = columns;
        if (_displayPhotos.Count > 0)
        {
            BuildRows();
        }
    }

    private static bool IsRecordInSource(ImageRecord record, LibrarySource source)
    {
        return source.Kind == LibrarySourceKind.File
            ? record.SourceId == source.SourceId || string.Equals(record.FilePath, source.RootPath, StringComparison.OrdinalIgnoreCase)
            : PathUtility.IsUnder(record.FilePath, source.RootPath);
    }

    public void NotifyEmptyState()
    {
        OnPropertyChanged(nameof(HasPhotos));
        OnPropertyChanged(nameof(IsLibraryEmpty));
        OnPropertyChanged(nameof(IsEmptyVisible));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        OnPropertyChanged(nameof(EmptyActionText));
        OnPropertyChanged(nameof(ShowEmptyAction));
        OnPropertyChanged(nameof(IsAlbumsEmptyVisible));
        OnPropertyChanged(nameof(IsInspectorEmptyVisible));
        OnPropertyChanged(nameof(ShowPhotoGrid));
        OnPropertyChanged(nameof(ShowPhotoList));
        OnPropertyChanged(nameof(ShowAlbumGrid));
        OnPropertyChanged(nameof(ShowAlbumList));
        OnPropertyChanged(nameof(CanUseBatchMode));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(ScopeSubtitle));
        OnPropertyChanged(nameof(IndexSummary));
        OnPropertyChanged(nameof(SelectedIndexDisplay));
    }

    public bool HasPhotos => _displayPhotos.Count > 0;
    public bool HasSelection => _selectedPhoto is not null;
    public bool IsEmptyVisible => !_isAlbumsContent && !HasPhotos && !IsScanning && !_isRelocating && !_hasStorageError;
    public bool IsLibraryEmpty => !_hasStorageError && _records.Count == 0 && _library.Sources.Count == 0;
    public bool ShowEmptyAction => !HasPhotos && !_hasStorageError;
    public string EmptyActionText => _library.Sources.Count == 0 ? "选择照片文件夹" : "添加其他文件夹或图片";

    public string EmptyTitle
    {
        get
        {
            if (IsLibraryEmpty)
            {
                return "把照片留在原处，\n把美好整理出来";
            }

            return _records.Count == 0 ? "这里还没有可预览的图片" : "这个文件夹里还没有图片";
        }
    }

    public string EmptyDescription
    {
        get
        {
            if (IsLibraryEmpty)
            {
                return "添加一个照片文件夹，喵喵会只读扫描图片，并在本机生成缩略图缓存。\n原图、EXIF 拍摄信息、地点与相册信息都保持原样。";
            }

            return _records.Count == 0
                ? "没有在已添加的文件夹中找到支持的图片。可以添加其他文件夹，或检查文件格式与访问权限。"
                : "当前文件夹里没有可显示的图片，请切换到「全部图片」或其他来源。";
        }
    }

    public string ScopeTitle
    {
        get
        {
            if (_isAlbumsContent)
            {
                if (_reviewingCandidateId is not null)
                {
                    return CandidateReviewTitle;
                }

                if (OpenAlbum is { } openAlbum)
                {
                    return openAlbum.Name;
                }

                return "我的相册集";
            }

            return _selectedSourcePath is null
                ? "全部图片"
                : PathUtility.FolderDisplayName(_selectedSourcePath);
        }
    }

    public string ScopeSubtitle
    {
        get
        {
            if (_isAlbumsContent)
            {
                if (_reviewingCandidateId is not null)
                {
                    return ReviewingAddition ? CandidateReviewOverlapText : $"{_candidateDraftMembers.Count} 张候选成员 · 人工调整后确认建集或忽略";
                }

                if (OpenAlbum is { } openAlbum)
                {
                    return $"{openAlbum.ImageIds.Length} 张 · {AlbumCardViewModel.FormatCoverSource(openAlbum.CoverSource)} · 修订 {openAlbum.Revision}";
                }

                var pending = _pendingCandidateCards.Count > 0 ? $" · 待确认 {_pendingCandidateCards.Count} 套" : string.Empty;
                return _albumCards.Count == 0
                    ? "批量手建相册集，或识别套图后在这里复核" + pending
                    : $"共 {_albumCards.Count} 个相册集 · 最近编辑优先{pending}";
            }

            if (_selectedSourcePath is null)
            {
                return _records.Count == 0
                    ? "本地图库 · 只读索引"
                    : $"共 {DisplayFormatter.FormatCount(_records.Count)} 张照片 · 本地图库";
            }

            return $"当前文件夹 {DisplayFormatter.FormatCount(_displayPhotos.Count)} 张 · 全部 {DisplayFormatter.FormatCount(_records.Count)} 张";
        }
    }

    public string IndexSummary => _records.Count == 0
        ? "图库索引为空"
        : $"已索引 {DisplayFormatter.FormatCount(_records.Count)} 张照片";

    public string SelectedIndexDisplay
    {
        get
        {
            if (_selectedPhoto is null)
            {
                return string.Empty;
            }

            return $"{_selectedPhoto.DisplayIndex + 1} / {_displayPhotos.Count}";
        }
    }

    // ---------------------------------------------------------------------
    // Sorting and view mode
    // ---------------------------------------------------------------------

    public bool IsSortByName
    {
        get => _sortField == PhotoSortField.Name;
        set
        {
            if (value)
            {
                SetSortField(PhotoSortField.Name);
            }
        }
    }

    public bool IsSortByModifiedDate
    {
        get => _sortField == PhotoSortField.ModifiedDate;
        set
        {
            if (value)
            {
                SetSortField(PhotoSortField.ModifiedDate);
            }
        }
    }

    public bool SortDescending => _sortDescending;

    public string SortOrderGlyph => _sortDescending ? "↓" : "↑";

    public string SortOrderTooltip => _sortField == PhotoSortField.Name
        ? (_sortDescending ? "名称：Z → A（点击切换为 A → Z）" : "名称：A → Z（点击切换为 Z → A）")
        : (_sortDescending ? "修改日期：新 → 旧（点击切换为旧 → 新）" : "修改日期：旧 → 新（点击切换为新 → 旧）");

    private void SetSortField(PhotoSortField field)
    {
        if (_sortField == field)
        {
            return;
        }

        _sortField = field;
        _settings.SortField = field;
        OnPropertyChanged(nameof(IsSortByName));
        OnPropertyChanged(nameof(IsSortByModifiedDate));
        OnPropertyChanged(nameof(SortOrderTooltip));
        RebuildProjection();
        SaveSettingsSafe();
    }

    public void ToggleSortOrder()
    {
        _sortDescending = !_sortDescending;
        _settings.SortDescending = _sortDescending;
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(SortOrderGlyph));
        OnPropertyChanged(nameof(SortOrderTooltip));
        RebuildProjection();
        SaveSettingsSafe();
    }

    public bool IsGridView
    {
        get => _viewMode == GalleryViewMode.Grid;
        set
        {
            if (value)
            {
                SetViewMode(GalleryViewMode.Grid);
            }
        }
    }

    public bool IsListView
    {
        get => _viewMode == GalleryViewMode.List;
        set
        {
            if (value)
            {
                SetViewMode(GalleryViewMode.List);
            }
        }
    }

    private void SetViewMode(GalleryViewMode mode)
    {
        if (_viewMode == mode)
        {
            return;
        }

        _viewMode = mode;
        _settings.ViewMode = mode;
        OnPropertyChanged(nameof(IsGridView));
        OnPropertyChanged(nameof(IsListView));
        OnPropertyChanged(nameof(ShowPhotoGrid));
        OnPropertyChanged(nameof(ShowPhotoList));
        OnPropertyChanged(nameof(ShowAlbumGrid));
        OnPropertyChanged(nameof(ShowAlbumList));
        OnPropertyChanged(nameof(CanUseBatchMode));
        SaveSettingsSafe();
    }

    // ---------------------------------------------------------------------
    // Selection and preview loading
    // ---------------------------------------------------------------------

    public void SelectPhoto(PhotoItemViewModel? photo)
    {
        if (!ReferenceEquals(_selectedPhoto, photo))
        {
            SetSelectedPhoto(photo);
        }
    }

    private void SetSelectedPhoto(PhotoItemViewModel? photo)
    {
        if (ReferenceEquals(_selectedPhoto, photo))
        {
            return;
        }

        if (_selectedPhoto is not null)
        {
            _selectedPhoto.IsSelected = false;
        }

        _selectedPhoto = photo;
        if (photo is not null)
        {
            photo.IsSelected = true;
        }

        OnPropertyChanged(nameof(SelectedPhoto));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedIndexDisplay));
        if (!_isAlbumsContent && photo is not null)
        {
            _lastGallerySelectedPath = photo.Record.FilePath;
        }

        OnPropertyChanged(nameof(IsSelectedPhotoAlbumMember));
        OnPropertyChanged(nameof(IsSelectedPhotoAlbumCover));
        OnPropertyChanged(nameof(IsInspectorEmptyVisible));
        OnPropertyChanged(nameof(IsPhotoDetailsVisible));
        OnPropertyChanged(nameof(CanMoveSelectedAlbumMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedAlbumMemberDown));
        OnPropertyChanged(nameof(CanSetSelectedCandidateCover));
        OnPropertyChanged(nameof(CanRemoveSelectedCandidateMember));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberDown));
        RefreshSelectedPhotoTags();

        StartPreviewLoad(photo);
        if (IsLightboxOpen)
        {
            StartLightboxLoad(photo);
        }
    }

    public void MoveSelection(int delta, bool wrap = false)
    {
        var count = _displayPhotos.Count;
        if (count == 0)
        {
            return;
        }

        var current = _selectedPhoto?.DisplayIndex ?? -1;
        var next = current + delta;
        if (wrap)
        {
            next = ((next % count) + count) % count;
        }
        else if (next < 0 || next >= count)
        {
            return;
        }

        SetSelectedPhoto(_displayPhotos[next]);
    }

    public void MoveSelectionByPage(int delta, bool wrap = false)
    {
        MoveSelection(delta * Math.Max(1, _columns), wrap);
    }

    public void SelectByIndex(int index)
    {
        if (index >= 0 && index < _displayPhotos.Count)
        {
            SetSelectedPhoto(_displayPhotos[index]);
        }
    }

    public void SelectFirst() => SelectByIndex(0);
    public void SelectLast() => SelectByIndex(_displayPhotos.Count - 1);

    public BitmapSource? PreviewImage
    {
        get => _previewImage;
        private set
        {
            if (SetProperty(ref _previewImage, value))
            {
                OnPropertyChanged(nameof(HasPreviewImage));
            }
        }
    }

    public bool HasPreviewImage => _previewImage is not null;
    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set => SetProperty(ref _isPreviewLoading, value);
    }

    public bool HasPreviewError
    {
        get => _hasPreviewError;
        private set => SetProperty(ref _hasPreviewError, value);
    }

    private async void StartPreviewLoad(PhotoItemViewModel? photo)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        if (photo is null)
        {
            PreviewImage = null;
            IsPreviewLoading = false;
            HasPreviewError = false;
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _previewCts = cts;
        var token = cts.Token;
        PreviewImage = photo.GetLoadedThumbnail();
        HasPreviewError = false;
        IsPreviewLoading = true;

        try
        {
            var bitmap = await _previews.GetPreviewAsync(photo.Record, PreviewMaxDimension, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_selectedPhoto, photo))
            {
                return;
            }

            if (bitmap is null)
            {
                HasPreviewError = true;
            }
            else
            {
                PreviewImage = bitmap;
                HasPreviewError = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_selectedPhoto, photo))
            {
                HasPreviewError = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                IsPreviewLoading = false;
                _previewCts = null;
                cts.Dispose();
            }
        }
    }

    // ---------------------------------------------------------------------
    // Lightbox
    // ---------------------------------------------------------------------

    public bool IsLightboxOpen
    {
        get => _isLightboxOpen;
        private set => SetProperty(ref _isLightboxOpen, value);
    }

    public BitmapSource? LightboxImage
    {
        get => _lightboxImage;
        private set
        {
            if (SetProperty(ref _lightboxImage, value))
            {
                OnPropertyChanged(nameof(HasLightboxImage));
                OnPropertyChanged(nameof(IsLightboxPlaceholderVisible));
            }
        }
    }

    public bool HasLightboxImage => _lightboxImage is not null;
    public bool IsLightboxPlaceholderVisible => _lightboxImage is null;

    public bool IsLightboxLoading
    {
        get => _isLightboxLoading;
        private set
        {
            if (SetProperty(ref _isLightboxLoading, value))
            {
                OnPropertyChanged(nameof(LightboxPlaceholderText));
            }
        }
    }

    public string LightboxPlaceholderText => _isLightboxLoading ? "正在载入原图…" : "无法加载此图片";

    public void OpenLightbox()
    {
        if (_selectedPhoto is null || IsLightboxOpen)
        {
            return;
        }

        IsLightboxOpen = true;
        StartLightboxLoad(_selectedPhoto);
    }

    public void CloseLightbox()
    {
        if (!IsLightboxOpen)
        {
            return;
        }

        IsLightboxOpen = false;
        _lightboxCts?.Cancel();
        IsLightboxLoading = false;
        LightboxImage = null;
    }

    private async void StartLightboxLoad(PhotoItemViewModel? photo)
    {
        _lightboxCts?.Cancel();
        _lightboxCts?.Dispose();
        _lightboxCts = null;

        if (photo is null || !IsLightboxOpen)
        {
            LightboxImage = null;
            IsLightboxLoading = false;
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _lightboxCts = cts;
        var token = cts.Token;
        LightboxImage = PreviewImage ?? photo.GetLoadedThumbnail();
        IsLightboxLoading = true;

        try
        {
            var bitmap = await _previews.GetPreviewAsync(photo.Record, LightboxMaxDimension, token);
            if (token.IsCancellationRequested || !IsLightboxOpen || !ReferenceEquals(_selectedPhoto, photo))
            {
                return;
            }

            if (bitmap is not null)
            {
                LightboxImage = bitmap;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && IsLightboxOpen && ReferenceEquals(_selectedPhoto, photo))
            {
                // The placeholder remains visible when no fallback bitmap exists.
            }
        }
        finally
        {
            if (ReferenceEquals(_lightboxCts, cts))
            {
                IsLightboxLoading = false;
                _lightboxCts = null;
                cts.Dispose();
            }
        }
    }

    // ---------------------------------------------------------------------
    // Scanning and source management
    // ---------------------------------------------------------------------

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(CanScan));
                OnPropertyChanged(nameof(HasScanProgress));
                OnPropertyChanged(nameof(IsEmptyVisible));
                OnPropertyChanged(nameof(IsAlbumsEmptyVisible));
            }
        }
    }

    public bool CanScan => !_isScanning && !_isRelocating && _isStorageReady && !_hasStorageError;
    public bool HasScanProgress => _isScanning && !_scanIndeterminate;

    public string ScanStatus
    {
        get => _scanStatus;
        private set => SetProperty(ref _scanStatus, value);
    }

    public double ScanProgressValue
    {
        get => _scanProgressValue;
        private set => SetProperty(ref _scanProgressValue, value);
    }

    private void OnLibraryProgress(ScanProgress progress)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!IsScanning || _disposed)
                {
                    return;
                }

                ScanStatus = progress.IsIndeterminate
                    ? progress.Phase
                    : $"{progress.Phase}   {progress.Processed:N0} / {progress.Total:N0}";
                ScanProgressValue = progress.Total > 0
                    ? progress.Processed * 100.0 / progress.Total
                    : 0;
                if (_scanIndeterminate != progress.IsIndeterminate)
                {
                    _scanIndeterminate = progress.IsIndeterminate;
                    OnPropertyChanged(nameof(HasScanProgress));
                }
            }));
        }
        catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
        {
        }
    }

    public async Task AddFoldersAsync(IEnumerable<string> paths)
    {
        if (!CanScan)
        {
            ShowToast(_hasStorageError ? "图库数据位置不可用，请先恢复数据位置。" : "正在扫描或迁移，请稍候…");
            return;
        }

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var full = PathUtility.NormalizeDirectory(raw);
                if (File.Exists(full))
                {
                    var parent = Path.GetDirectoryName(full);
                    if (parent is not null)
                    {
                        full = PathUtility.NormalizeDirectory(parent);
                    }
                }

                if (Directory.Exists(full) && seen.Add(full))
                {
                    normalized.Add(full);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (normalized.Count == 0)
        {
            ShowToast("没有找到可用的照片文件夹。");
            return;
        }

        var existing = new HashSet<string>(_library.Sources, StringComparer.OrdinalIgnoreCase);
        if (normalized.All(existing.Contains))
        {
            ShowToast("该文件夹已经在图库中了。");
            return;
        }

        await RunScanAsync(
            token => _library.AddSourcesAndScanAsync(normalized, token),
            showSummary: true);
    }

    /// <summary>Add only the explicitly selected image files (one file source per image).</summary>
    public async Task AddImageFilesAsync(IEnumerable<string> paths)
    {
        if (!CanScan)
        {
            ShowToast(_hasStorageError ? "图库数据位置不可用，请先恢复数据位置。" : "正在扫描或迁移，请稍候…");
            return;
        }

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(raw.Trim().Trim('"'));
                if (File.Exists(full) && ImageFileTypes.IsSupported(full) && seen.Add(full))
                {
                    normalized.Add(full);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (normalized.Count == 0)
        {
            ShowToast("没有找到可用的图片文件。");
            return;
        }

        var existingRoots = new HashSet<string>(_library.Sources, StringComparer.OrdinalIgnoreCase);
        var existingPaths = new HashSet<string>(_library.Images.Select(i => i.FilePath), StringComparer.OrdinalIgnoreCase);
        var folderRoots = _library.SourceRecords
            .Where(s => s.Kind == LibrarySourceKind.Folder)
            .Select(s => s.RootPath)
            .ToList();
        var toAdd = normalized
            .Where(f => !existingRoots.Contains(f) && !existingPaths.Contains(f) &&
                        !folderRoots.Any(root => PathUtility.IsUnder(f, root)))
            .ToList();

        if (toAdd.Count == 0)
        {
            ShowToast(normalized.Count == 1 ? "这张图片已经在图库中了。" : "所选图片已经在图库中了。");
            return;
        }

        await RunScanAsync(
            token => _library.AddFileSourcesAndScanAsync(toAdd, token),
            showSummary: true);
    }

    /// <summary>Routes dropped/CLI paths: directories add recursive folder sources, image files add single-file sources.</summary>
    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        if (!CanScan)
        {
            ShowToast(_hasStorageError ? "图库数据位置不可用，请先恢复数据位置。" : "正在扫描或迁移，请稍候…");
            return;
        }

        var folders = new List<string>();
        var files = new List<string>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unsupported = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(raw.Trim().Trim('"'));
                if (Directory.Exists(full))
                {
                    if (seenFolders.Add(full))
                    {
                        folders.Add(full);
                    }
                }
                else if (File.Exists(full))
                {
                    if (ImageFileTypes.IsSupported(full))
                    {
                        if (seenFiles.Add(full))
                        {
                            files.Add(full);
                        }
                    }
                    else
                    {
                        unsupported++;
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (folders.Count > 0)
        {
            files.RemoveAll(file => folders.Any(folder => PathUtility.IsUnder(file, folder)));
        }

        if (folders.Count == 0 && files.Count == 0)
        {
            ShowToast(unsupported > 0 ? "不支持该文件类型，请选择图片文件。" : "没有找到可用的照片文件夹或图片文件。");
            return;
        }

        if (folders.Count > 0)
        {
            await AddFoldersAsync(folders);
        }

        if (files.Count > 0)
        {
            await AddImageFilesAsync(files);
        }
    }

    public async Task RemoveSourceAsync(string path, Func<string, bool> confirmRemoval)
    {
        if (!CanScan)
        {
            ShowToast(_hasStorageError ? "图库数据位置不可用，请先恢复数据位置。" : "正在扫描或迁移，请稍候…");
            return;
        }

        await RunScanAsync(
            token => _library.RemoveSourceAndScanAsync(path, token, ids =>
                _dispatcher.InvokeAsync(() => confirmRemoval(
                    $"确定从图库移除以下来源吗？\n\n{path}\n\n将移除 {ids.Count} 张照片的索引，原文件会保留。" +
                    BuildAlbumRemovalImpact(ids)), DispatcherPriority.Normal, token).Task),
            showSummary: true);
    }

    public async Task RescanAsync()
    {
        if (!CanScan)
        {
            return;
        }

        if (_library.Sources.Count == 0)
        {
            ShowToast("请先添加一个照片文件夹。");
            return;
        }

        await RunScanAsync(token => _library.RescanAsync(token), showSummary: true);
    }

    public async Task RelinkSourceAsync(SourceFilterViewModel source, string newFolderPath)
    {
        if (!CanScan)
        {
            ShowToast("正在扫描或迁移，请稍候…");
            return;
        }

        if (source.IsAll || source.SourceId == Guid.Empty || string.IsNullOrWhiteSpace(source.FullPath))
        {
            return;
        }

        var oldRoot = source.FullPath;
        var selectedImageId = _selectedPhoto?.Record.ImageId ?? Guid.Empty;
        var summary = await RunScanAsync(async token =>
        {
            var result = await _library.RelinkSourceAsync(source.SourceId, newFolderPath, token).ConfigureAwait(true);
            if (result.SourcesRelocated > 0 && string.Equals(_selectedSourcePath, oldRoot, StringComparison.OrdinalIgnoreCase))
            {
                _selectedSourcePath = PathUtility.NormalizeDirectory(newFolderPath);
                _settings.SelectedSource = _selectedSourcePath;
                SaveSettingsSafe();
            }

            return result;
        }, showSummary: false);

        if (summary is null)
        {
            return;
        }

        if (summary.SourcesRelocated > 0)
        {
            if (selectedImageId != Guid.Empty)
            {
                var selected = _vmsByPath.Values.FirstOrDefault(vm => vm.Record.ImageId == selectedImageId);
                if (selected is not null)
                {
                    SelectPhoto(selected);
                }
            }

            ShowToast($"已重新定位来源 · 复用缓存 {summary.ReusedFromIndex:N0} 张 · 重新读取 {summary.MetadataRead:N0} 张");
        }
    }

    /// <summary>Remove one image from the gallery index only; the source file is never touched.</summary>
    public async Task<bool> RemovePhotoAsync(Guid imageId)
    {
        if (!CanScan)
        {
            ShowToast(_hasStorageError ? "图库数据位置不可用，请先恢复数据位置。" : "正在扫描或迁移，请稍候…");
            return false;
        }

        var before = _library.Images.Count;
        var summary = await RunScanAsync(
            token => _library.RemoveImageAsync(imageId, token),
            showSummary: false);
        if (summary is null)
        {
            return false;
        }

        if (_library.Images.Count < before)
        {
            ShowToast("已从图库移除 · 原文件未被删除");
            return true;
        }

        ShowToast("图片已经不在图库中。");
        return false;
    }

    private async Task<ScanSummary?> RunScanAsync(
        Func<CancellationToken, Task<ScanSummary>> operation,
        bool showSummary,
        string? preferredSelectionPath = null)
    {
        if (IsScanning || _isRelocating || !IsStorageReady)
        {
            return null;
        }

        var preferredPath = preferredSelectionPath ?? _selectedPhoto?.Record.FilePath;
        _scanIndeterminate = true;
        OnPropertyChanged(nameof(HasScanProgress));
        ScanStatus = "正在准备扫描…";
        ScanProgressValue = 0;
        IsScanning = true;

        try
        {
            var summary = await operation(_lifetimeCts.Token);
            RefreshFromLibrary(preferredPath);
            await RefreshCacheStatsAsync(force: true);
            NotifyStorageProperties();
            if (showSummary)
            {
                ShowScanSummary(summary);
            }

            if (_settings.AutoTagOnImport && _aiQueue is not null &&
                summary.AddedImageIds is { Count: > 0 })
            {
                await EnqueueAiTagUpdateAsync(summary.AddedImageIds, AiTagRunReasons.AutoImport);
            }

            return summary;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                      or LibraryStorageException or SqliteException or ArgumentException or InvalidOperationException)
        {
            ShowToast($"操作未完成：{ex.Message}");
            return null;
        }
        finally
        {
            _scanIndeterminate = false;
            ScanStatus = string.Empty;
            ScanProgressValue = 0;
            IsScanning = false;
            OnPropertyChanged(nameof(HasScanProgress));
            NotifyEmptyState();
        }
    }

    private void ShowScanSummary(ScanSummary summary)
    {
        var builder = new StringBuilder();
        if (summary.SourcesRemoved > 0)
        {
            builder.Append("已从图库移除该文件夹，原文件不受影响");
        }
        else if (summary.SourcesAdded > 0)
        {
            if (summary.TotalFiles == 0)
            {
                builder.Append("已添加来源，但没有找到支持的图片");
            }
            else
            {
                builder.Append($"已添加 {summary.SourcesAdded} 个来源 · {DisplayFormatter.FormatCount(summary.TotalFiles)} 张照片");
                builder.Append(summary.MetadataRead > 0
                    ? $" · 新读取 {summary.MetadataRead:N0} 张"
                    : " · 全部来自索引缓存");
            }
        }
        else
        {
            builder.Append($"扫描完成 · {DisplayFormatter.FormatCount(summary.TotalFiles)} 张照片");
            builder.Append(summary.MetadataRead > 0
                ? $" · 更新 {summary.MetadataRead:N0} 张"
                : $" · 复用索引 {summary.ReusedFromIndex:N0} 张");
        }

        if (summary.UnavailableSources > 0)
        {
            builder.Append($" · {summary.UnavailableSources} 个文件夹离线");
        }

        if (summary.FailedMetadata > 0)
        {
            builder.Append($" · {summary.FailedMetadata} 张读取失败");
        }

        ShowToast(builder.ToString());
    }

    // ---------------------------------------------------------------------
    // Cache statistics and toasts
    // ---------------------------------------------------------------------

    public string CacheSummary
    {
        get => _cacheSummary;
        private set => SetProperty(ref _cacheSummary, value);
    }

    public async Task RefreshCacheStatsAsync(bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        if (!force && _lastCacheVersion == _thumbnails.ChangeVersion && _lastCacheVersion >= 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _statsRefreshInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            var version = _thumbnails.ChangeVersion;
            var stats = await _thumbnails.GetStatsAsync();
            if (_disposed)
            {
                return;
            }

            _lastCacheVersion = version;
            CacheSummary = stats.DiskFiles == 0
                ? "尚无缩略图缓存"
                : $"缩略图已缓存 {stats.DiskFiles:N0} 张 · {DisplayFormatter.FormatSize(stats.DiskBytes)}";
        }
        catch (Exception)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _statsRefreshInFlight, 0);
        }
    }

    public async Task ClearCacheAsync()
    {
        try
        {
            await _thumbnails.ClearCacheAsync();
            await RefreshCacheStatsAsync(force: true);
            ShowToast("缩略图缓存已清理，原图未受影响");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"清理缓存失败：{ex.Message}");
        }
    }

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => SetProperty(ref _isToastVisible, value);
    }

    public string ToastMessage
    {
        get => _toastMessage;
        private set => SetProperty(ref _toastMessage, value);
    }

    public void ShowToast(string message)
    {
        if (_disposed)
        {
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            try
            {
                _dispatcher.BeginInvoke(new Action(() => ShowToast(message)));
            }
            catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
            {
            }

            return;
        }

        _toastCts?.Cancel();
        _toastCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _toastCts = cts;
        ToastMessage = message;
        IsToastVisible = true;
        _ = HideToastLaterAsync(cts);
    }

    private async Task HideToastLaterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(3600, cts.Token);
            if (ReferenceEquals(_toastCts, cts))
            {
                IsToastVisible = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
