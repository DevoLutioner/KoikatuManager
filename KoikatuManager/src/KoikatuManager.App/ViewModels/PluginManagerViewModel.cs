using System.IO;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class PluginCatalogItemViewModel(
    PluginCatalogEntry plugin,
    Action<bool>? markChanged = null) : ObservableObject
{
    private readonly Action<bool>? _markChanged = markChanged;
    private bool _isMarked;
    public PluginCatalogEntry Plugin { get; } = plugin;
    public bool IsMarked
    {
        get => _isMarked;
        set
        {
            if (SetProperty(ref _isMarked, value))
            {
                _markChanged?.Invoke(value);
            }
        }
    }
    public string Safety => Plugin.SafetyClass switch
    {
        PluginSafetyClass.Leaf => "可隔离",
        PluginSafetyClass.Foundation => "基础组件",
        PluginSafetyClass.RequiredByOthers => "被依赖",
        PluginSafetyClass.SharedAssembly => "共享 DLL",
        PluginSafetyClass.DuplicateGuid => "GUID 冲突",
        PluginSafetyClass.SupportAssembly => "支持程序集",
        _ => "待确认"
    };
    public string ArtifactType => Plugin.ArtifactKind switch
    {
        PluginArtifactKind.ScriptPlugin => "脚本插件",
        PluginArtifactKind.SupportAssembly => "支持 DLL",
        _ => "BepInEx"
    };
    public string Source => Plugin.SourceLabel;
    public string Name => Plugin.Name;
    public string Guid => string.IsNullOrWhiteSpace(Plugin.Guid) ? "—" : Plugin.Guid;
    public string Version => Plugin.Version ?? "—";
    public string LatestVersion => Plugin.LatestVersion ?? "—";
    public string Category => Plugin.Category;
    public string FunctionSummary => Plugin.FunctionSummary;
    public string Repository => Plugin.Repository ?? "白名单未收录";
    public string OnlineStatus => Plugin.OnlineVerified ? "已联网核验" : "本地/缓存";
    public string FileName => Plugin.FileName;
    public string Path => Plugin.Path;
    public string Size => FormatBytes(Plugin.SizeBytes);
    public string DependencySummary => Plugin.Dependencies.Count == 0
        ? "未声明依赖"
        : string.Join(
            Environment.NewLine,
            Plugin.Dependencies.Select(item =>
                $"• {item.Guid}" +
                (string.IsNullOrWhiteSpace(item.MinimumVersion)
                    ? string.Empty
                    : $" ≥ {item.MinimumVersion}") +
                $"（{DependencyKind(item.Kind)}）"));
    public string DependentSummary => Plugin.DependentGuids.Count == 0
        ? "没有其他插件声明依赖它"
        : string.Join(Environment.NewLine, Plugin.DependentGuids.Select(item => $"• {item}"));
    public string CoHostedSummary => Plugin.ArtifactKind == PluginArtifactKind.ScriptPlugin
        ? "这是独立脚本入口，不承载 BepInPlugin GUID；共用库和设置不会随入口隔离。"
        : Plugin.CoHostedGuids.Count <= 1
        ? "此 DLL 仅承载一个已识别插件"
        : string.Join(Environment.NewLine, Plugin.CoHostedGuids.Select(item => $"• {item}"));

    private static string DependencyKind(PluginDependencyKind kind) => kind switch
    {
        PluginDependencyKind.Hard => "硬依赖",
        PluginDependencyKind.Soft => "软依赖",
        _ => "未识别"
    };

    private static string FormatBytes(long bytes)
    {
        var value = (double)Math.Max(0, bytes);
        var units = new[] { "B", "KB", "MB", "GB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }
}

public sealed class PluginReleaseItemViewModel(PluginReleaseDescriptor release)
{
    public PluginReleaseDescriptor Release { get; } = release;
    public string Tag => Release.Tag;
    public string Name => Release.Name;
    public string Date => Release.PublishedAt == DateTimeOffset.MinValue
        ? "未知"
        : Release.PublishedAt.ToString("yyyy-MM-dd");
    public string Channel => Release.IsPrerelease
        ? "预发布"
        : Release.IsLatest
            ? "最新正式版"
            : "历史正式版";
    public string Asset => Release.AssetName;
    public string Size => FormatBytes(Release.AssetSizeBytes);
    public string Notes => Release.NotesSummary;

    private static string FormatBytes(long bytes)
    {
        var value = (double)Math.Max(0, bytes);
        var units = new[] { "B", "KB", "MB", "GB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }
}

public sealed class PluginUpdateFindingItemViewModel(PluginUpdateFinding finding)
{
    public PluginUpdateFinding Finding { get; } = finding;
    public string Severity => Finding.Severity switch
    {
        PluginUpdateFindingSeverity.Critical => "阻止替换",
        PluginUpdateFindingSeverity.Warning => "警告",
        _ => "信息"
    };
    public string Title => Finding.Title;
    public string Detail => Finding.Detail;
}

public sealed class PluginAiHistoryItemViewModel(
    PluginAiAnalysisResult result)
{
    public PluginAiAnalysisResult Result { get; } = result;
    public string SubjectName => Result.SubjectName ?? "未命名插件";
    public string Display =>
        $"{Result.CompletedAt:MM-dd HH:mm} · {SubjectName} · " +
        $"{Result.Document.RiskLevel} / {Result.Document.Confidence}%";
}

public sealed class PluginManagerViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 200;
    private readonly IPluginCatalogService _catalog;
    private readonly IPluginUpdateService _updates;
    private readonly IPluginAiAnalysisService _pluginAi;
    private readonly IAiAnalysisHistoryStore _aiHistoryStore;
    private readonly IOperationService _operations;
    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private readonly IDisposable _gameStartedSubscription;
    private readonly IDisposable _gameExitedSubscription;
    private GameInstanceId _instance;
    private PluginCatalogSnapshot? _snapshot;
    private IReadOnlyList<PluginCatalogEntry> _filtered = Array.Empty<PluginCatalogEntry>();
    private IReadOnlyList<PluginCatalogItemViewModel> _items =
        Array.Empty<PluginCatalogItemViewModel>();
    private PluginCatalogItemViewModel? _selectedItem;
    private IReadOnlyList<PluginReleaseItemViewModel> _releases =
        Array.Empty<PluginReleaseItemViewModel>();
    private PluginReleaseItemViewModel? _selectedRelease;
    private DownloadedPluginRelease? _downloadedPackage;
    private IReadOnlyList<PluginUpdateFindingItemViewModel> _updateFindings =
        Array.Empty<PluginUpdateFindingItemViewModel>();
    private PluginAiAnalysisResult? _lastAiAnalysis;
    private IReadOnlyList<PluginAiHistoryItemViewModel> _aiHistory =
        Array.Empty<PluginAiHistoryItemViewModel>();
    private PluginAiHistoryItemViewModel? _selectedAiHistory;
    private bool _aiHistoryLoaded;
    private bool _isHistoryLoading;
    private string _query = string.Empty;
    private string _selectedSafetyFilter = "全部";
    private string _statusText = "插件管理尚未加载。";
    private string _displayText = "尚无插件清单。";
    private int _scanPercent;
    private int _page;
    private bool _isBusy;
    private bool _isActive;
    private bool _hasLoaded;
    private bool _duplicatesOnly;
    private bool _managerReportedGameRunning;
    private readonly HashSet<string> _markedPluginPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _lastReplacementPluginId;
    private string? _lastReplacementSummary;
    private string? _lastReplacementDetail;

    public PluginManagerViewModel(
        IPluginCatalogService catalog,
        IPluginUpdateService updates,
        IPluginAiAnalysisService pluginAi,
        IAiAnalysisHistoryStore aiHistoryStore,
        IOperationService operations,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _catalog = catalog;
        _updates = updates;
        _pluginAi = pluginAi;
        _aiHistoryStore = aiHistoryStore;
        _operations = operations;
        _instances = instances;
        _events = events;
        _dialogs = dialogs;
        _instance = initialInstance;
        ScanCommand = new AsyncRelayCommand(
            () => ScanAsync(refreshOnline: false),
            () => !IsBusy,
            OnError);
        RefreshOnlineCommand = new AsyncRelayCommand(
            () => ScanAsync(refreshOnline: true),
            () => !IsBusy,
            OnError);
        LoadCacheCommand = new AsyncRelayCommand(
            LoadCacheAsync,
            () => !IsBusy,
            OnError);
        FilterCommand = new AsyncRelayCommand(
            () => ApplyFilterAsync(resetPage: true),
            () => !IsBusy,
            OnError);
        MarkGuidDuplicatesCommand = new AsyncRelayCommand(
            MarkGuidDuplicatesAsync,
            () => !IsBusy && _snapshot is not null,
            OnError);
        ClearGuidDuplicatesCommand = new AsyncRelayCommand(
            ClearGuidDuplicatesAsync,
            () => !IsBusy &&
                  (_markedPluginPaths.Count > 0 || _duplicatesOnly),
            OnError);
        PreviousPageCommand = new RelayCommand(
            () => ChangePage(-1),
            () => _page > 0);
        NextPageCommand = new RelayCommand(
            () => ChangePage(1),
            () => (_page + 1) * PageSize < _filtered.Count);
        QuarantineCommand = new AsyncRelayCommand(
            QuarantineAsync,
            () => !IsBusy &&
                  (SelectedItem?.Plugin.CanQuarantine == true ||
                   _markedPluginPaths.Count > 0),
            OnError);
        OpenOfficialCommand = new RelayCommand(
            OpenOfficial,
            () => !string.IsNullOrWhiteSpace(SelectedItem?.Plugin.Homepage));
        OpenFolderCommand = new RelayCommand(
            OpenFolder,
            () => SelectedItem is not null);
        SelectAnalysisFolderCommand = new AsyncRelayCommand(
            SelectAnalysisFolderAsync,
            () => !IsBusy,
            OnError);
        ResetAnalysisFolderCommand = new AsyncRelayCommand(
            ResetAnalysisFolderAsync,
            () => !IsBusy,
            OnError);
        OpenAnalysisFolderCommand = new RelayCommand(
            () => _dialogs.OpenFolder(AnalysisPath),
            () => Directory.Exists(AnalysisPath));
        LoadReleaseHistoryCommand = new AsyncRelayCommand(
            () => LoadReleasesAsync(refreshOnline: true),
            CanLoadReleases,
            OnError);
        LoadReleaseCacheCommand = new AsyncRelayCommand(
            () => LoadReleasesAsync(refreshOnline: false),
            CanLoadReleases,
            OnError);
        DownloadReleaseCommand = new AsyncRelayCommand(
            DownloadReleaseAsync,
            () => !IsBusy && SelectedItem is not null && SelectedRelease is not null,
            OnError);
        ReplacePluginCommand = new AsyncRelayCommand(
            ReplacePluginAsync,
            () => !IsBusy &&
                  SelectedItem is not null &&
                  DownloadedPackage?.CanReplace == true,
            OnError);
        OpenDownloadedFolderCommand = new RelayCommand(
            OpenDownloadedFolder,
            () => DownloadedPackage is not null);
        NavigateToRestoreCommand = new RelayCommand(
            () => RequestNavigation?.Invoke(this, "backup-restore"));
        AnalyzePluginCommand = new AsyncRelayCommand(
            AnalyzePluginAsync,
            CanAnalyzePlugin,
            OnError);
        OpenPluginAiReportCommand = new RelayCommand(
            OpenPluginAiReport,
            () => LastAiAnalysis is not null);
        RefreshAiHistoryCommand = new AsyncRelayCommand(
            () => LoadAiHistoryAsync(force: true),
            () => !_isHistoryLoading,
            OnError);
        _instanceSubscription = events.Subscribe<InstanceChangedEvent>(changed =>
        {
            var dispatcher = System.Windows.Application.Current.Dispatcher;
            return dispatcher.CheckAccess()
                ? HandleInstanceChangedAsync(changed)
                : dispatcher
                    .InvokeAsync(() => HandleInstanceChangedAsync(changed))
                    .Task
                    .Unwrap();
        });
        _gameStartedSubscription = events.Subscribe<GameStartedEvent>(started =>
            HandleGameRuntimeChangedAsync(started.Instance, isRunning: true));
        _gameExitedSubscription = events.Subscribe<GameExitedEvent>(exited =>
            HandleGameRuntimeChangedAsync(exited.Instance, isRunning: false));
    }

    public IReadOnlyList<string> SafetyFilters { get; } =
        new[] { "全部", "脚本插件", "可隔离", "基础组件", "被依赖", "共享 DLL", "GUID 冲突", "支持程序集", "待确认" };
    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand RefreshOnlineCommand { get; }
    public AsyncRelayCommand LoadCacheCommand { get; }
    public AsyncRelayCommand FilterCommand { get; }
    public AsyncRelayCommand MarkGuidDuplicatesCommand { get; }
    public AsyncRelayCommand ClearGuidDuplicatesCommand { get; }
    public RelayCommand PreviousPageCommand { get; }
    public RelayCommand NextPageCommand { get; }
    public AsyncRelayCommand QuarantineCommand { get; }
    public RelayCommand OpenOfficialCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public AsyncRelayCommand SelectAnalysisFolderCommand { get; }
    public AsyncRelayCommand ResetAnalysisFolderCommand { get; }
    public RelayCommand OpenAnalysisFolderCommand { get; }
    public AsyncRelayCommand LoadReleaseHistoryCommand { get; }
    public AsyncRelayCommand LoadReleaseCacheCommand { get; }
    public AsyncRelayCommand DownloadReleaseCommand { get; }
    public AsyncRelayCommand ReplacePluginCommand { get; }
    public RelayCommand OpenDownloadedFolderCommand { get; }
    public RelayCommand NavigateToRestoreCommand { get; }
    public AsyncRelayCommand AnalyzePluginCommand { get; }
    public RelayCommand OpenPluginAiReportCommand { get; }
    public AsyncRelayCommand RefreshAiHistoryCommand { get; }
    public event EventHandler<string>? RequestNavigation;
    public string AnalysisPath =>
        _instances.Get(_instance).ContentPaths?.Plugins ??
        Path.Combine(_instances.Get(_instance).BepInExPath, "plugins");
    public string ScanScopeText =>
        $"{AnalysisPath}；自动识别 Console/Lib 内的 VNGE、MMDD、VNAnime 等脚本入口";

    public IReadOnlyList<PluginCatalogItemViewModel> Items
    {
        get => _items;
        private set => SetProperty(ref _items, value);
    }

    public PluginCatalogItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            var previousId = _selectedItem?.Plugin.Id;
            if (SetProperty(ref _selectedItem, value))
            {
                QuarantineCommand.RaiseCanExecuteChanged();
                OpenOfficialCommand.RaiseCanExecuteChanged();
                OpenFolderCommand.RaiseCanExecuteChanged();
                if (!string.Equals(
                        previousId,
                        value?.Plugin.Id,
                        StringComparison.OrdinalIgnoreCase))
                {
                    ClearPluginSpecificState();
                    ClearReplacementOutcome();
                    RestoreAiForSelectedPlugin();
                }
                LoadReleaseHistoryCommand.RaiseCanExecuteChanged();
                LoadReleaseCacheCommand.RaiseCanExecuteChanged();
                AnalyzePluginCommand.RaiseCanExecuteChanged();
                RefreshReplacementAvailability();
            }
        }
    }

    public IReadOnlyList<PluginReleaseItemViewModel> Releases
    {
        get => _releases;
        private set => SetProperty(ref _releases, value);
    }

    public PluginReleaseItemViewModel? SelectedRelease
    {
        get => _selectedRelease;
        set
        {
            if (SetProperty(ref _selectedRelease, value))
            {
                DownloadedPackage = null;
                UpdateFindings = Array.Empty<PluginUpdateFindingItemViewModel>();
                DownloadReleaseCommand.RaiseCanExecuteChanged();
                AnalyzePluginCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public DownloadedPluginRelease? DownloadedPackage
    {
        get => _downloadedPackage;
        private set
        {
            if (SetProperty(ref _downloadedPackage, value))
            {
                OnPropertyChanged(nameof(UpdateSummary));
                OnPropertyChanged(nameof(DownloadedPackageDetail));
                ReplacePluginCommand.RaiseCanExecuteChanged();
                OpenDownloadedFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<PluginUpdateFindingItemViewModel> UpdateFindings
    {
        get => _updateFindings;
        private set => SetProperty(ref _updateFindings, value);
    }

    public PluginAiAnalysisResult? LastAiAnalysis
    {
        get => _lastAiAnalysis;
        private set
        {
            if (SetProperty(ref _lastAiAnalysis, value))
            {
                OnPropertyChanged(nameof(AiSummary));
                OnPropertyChanged(nameof(AiRiskText));
                OnPropertyChanged(nameof(AiRollbackAdvice));
                OnPropertyChanged(nameof(AiCompatibilityFindings));
                OnPropertyChanged(nameof(AiDependencyAdvice));
                OnPropertyChanged(nameof(AiUpdatePlan));
                OpenPluginAiReportCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<PluginAiHistoryItemViewModel> AiHistory
    {
        get => _aiHistory;
        private set => SetProperty(ref _aiHistory, value);
    }

    public PluginAiHistoryItemViewModel? SelectedAiHistory
    {
        get => _selectedAiHistory;
        set
        {
            if (SetProperty(ref _selectedAiHistory, value) &&
                value is not null)
            {
                LastAiAnalysis = value.Result;
            }
        }
    }

    public string Query
    {
        get => _query;
        set => SetProperty(ref _query, value);
    }

    public string SelectedSafetyFilter
    {
        get => _selectedSafetyFilter;
        set
        {
            if (SetProperty(ref _selectedSafetyFilter, value))
            {
                _ = ApplyFilterAsync(resetPage: true);
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string DisplayText
    {
        get => _displayText;
        private set => SetProperty(ref _displayText, value);
    }

    public string UpdateSummary
    {
        get
        {
            if (DownloadedPackage is null)
            {
                return HasReplacementOutcomeForSelection
                    ? _lastReplacementSummary!
                    : "尚未下载版本。历史列表中的标签是官方整包版本；下载后才会读取目标 DLL 的真实插件版本。";
            }

            var versionChange =
                $"{DownloadedPackage.VersionDirection}：本地 " +
                $"{SelectedItem?.Plugin.Version ?? "未知"} → " +
                $"{DownloadedPackage.MatchingPluginVersion ?? "未知"}；";
            if (!DownloadedPackage.CanReplace)
            {
                return versionChange + "包兼容预检未通过，请查看下方阻止项。";
            }

            return IsGameModificationBlocked
                ? versionChange +
                  "包兼容预检已通过，但所选实例仍在运行。请先关闭 Studio / Game / VR，再执行替换。"
                : versionChange + "包兼容预检已通过，当前运行条件也允许替换。";
        }
    }

    public string DownloadedPackageDetail
    {
        get
        {
            if (DownloadedPackage is null)
            {
                return HasReplacementOutcomeForSelection
                    ? _lastReplacementDetail!
                    : "没有暂存包。";
            }

            return $"发布：{DownloadedPackage.Release.Tag}{Environment.NewLine}" +
                   $"资产：{DownloadedPackage.Release.AssetName}{Environment.NewLine}" +
                   $"包 SHA-256：{DownloadedPackage.PackageSha256}{Environment.NewLine}" +
                   $"匹配 DLL：{DownloadedPackage.MatchingAssemblyPath ?? "未找到"}";
        }
    }
    public string CodexAvailabilityText => _pluginAi.GetAvailability().Status;

    public void RefreshAiAvailability()
    {
        OnPropertyChanged(nameof(CodexAvailabilityText));
        AnalyzePluginCommand.RaiseCanExecuteChanged();
    }
    public string AiSummary => LastAiAnalysis?.Document.Summary ??
                               "Codex 可结合插件元数据、声明依赖、官方历史版本和相关错误证据给出更新或回退建议。";
    public string AiRiskText => LastAiAnalysis is null
        ? "尚无 AI 风险判断"
        : $"风险：{LastAiAnalysis.Document.RiskLevel}　" +
          $"建议版本：{LastAiAnalysis.Document.RecommendedVersion}　" +
          $"置信度：{LastAiAnalysis.Document.Confidence}%";
    public string AiRollbackAdvice => LastAiAnalysis?.Document.RollbackAdvice ??
                                      "AI 不会下载或替换 DLL；实际替换仍由可回滚 OperationPlan 完成。";
    public IReadOnlyList<PluginAiFinding> AiCompatibilityFindings =>
        LastAiAnalysis?.Document.CompatibilityFindings ??
        Array.Empty<PluginAiFinding>();
    public IReadOnlyList<PluginAiDependencyAdvice> AiDependencyAdvice =>
        LastAiAnalysis?.Document.DependencyAdvice ??
        Array.Empty<PluginAiDependencyAdvice>();
    public IReadOnlyList<PluginAiUpdateStep> AiUpdatePlan =>
        LastAiAnalysis?.Document.UpdatePlan ??
        Array.Empty<PluginAiUpdateStep>();

    public int ScanPercent
    {
        get => _scanPercent;
        private set => SetProperty(ref _scanPercent, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                UpdateCommands();
            }
        }
    }

    public void Activate()
    {
        _isActive = true;
        RefreshReplacementAvailability();
        _ = LoadAiHistoryAsync();
        if (!_hasLoaded)
        {
            StatusText =
                "页面已就绪。先读取缓存，或扫描本地插件；联网更新只访问内置 GitHub 官方仓库白名单。";
        }
    }

    public async Task LoadCacheAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var snapshot = await _catalog.GetLatestAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _hasLoaded = true;
            await PopulateAsync(snapshot).ConfigureAwait(true);
            StatusText = snapshot is null
                ? "没有缓存清单；请点击“扫描本地插件”。"
                : $"已读取 {snapshot.CapturedAt:yyyy-MM-dd HH:mm} 的清单；{snapshot.OnlineStatus}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ScanAsync(bool refreshOnline)
    {
        IsBusy = true;
        ScanPercent = 0;
        try
        {
            var progress = new Progress<ScanProgressEvent>(item =>
            {
                StatusText = item.Message;
                if (item.Percent is not null)
                {
                    ScanPercent = item.Percent.Value;
                }
            });
            var snapshot = await _catalog.ScanAsync(
                    _instance,
                    refreshOnline,
                    progress,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _hasLoaded = true;
            await PopulateAsync(snapshot).ConfigureAwait(true);
            var realPlugins = snapshot.Entries.Count(item => item.HasPluginMetadata);
            var scripts = snapshot.Entries.Count(item =>
                item.ArtifactKind == PluginArtifactKind.ScriptPlugin);
            var support = snapshot.Entries.Count - realPlugins - scripts;
            var leaves = snapshot.Entries.Count(item => item.CanQuarantine);
            StatusText =
                $"扫描完成：{realPlugins:N0} 个 BepInEx 插件、{scripts:N0} 个脚本插件、" +
                $"{support:N0} 个支持程序集、" +
                $"{leaves:N0} 个可恢复隔离项。{snapshot.OnlineStatus}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task PopulateAsync(PluginCatalogSnapshot? snapshot)
    {
        _snapshot = snapshot;
        await ApplyFilterAsync(resetPage: true).ConfigureAwait(true);
    }

    private async Task ApplyFilterAsync(bool resetPage)
    {
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            _filtered = Array.Empty<PluginCatalogEntry>();
            _page = 0;
            Items = Array.Empty<PluginCatalogItemViewModel>();
            SelectedItem = null;
            DisplayText = "尚无插件清单。";
            UpdatePageCommands();
            return;
        }

        var query = Query.Trim();
        var safety = SelectedSafetyFilter;
        var duplicatesOnly = _duplicatesOnly;
        var filtered = await Task.Run(() =>
        {
            var duplicateGuids = duplicatesOnly
                ? snapshot.Entries
                    .Where(item => !string.IsNullOrWhiteSpace(item.Guid))
                    .GroupBy(item => item.Guid, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() > 1)
                    .Select(group => group.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return snapshot.Entries
                .Where(item =>
                    query.Length == 0 ||
                    item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Guid.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.SourceLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.FunctionSummary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    (item.Repository?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                .Where(item => MatchesSafety(item, safety))
                .Where(item => !duplicatesOnly ||
                               (!string.IsNullOrWhiteSpace(item.Guid) &&
                                duplicateGuids.Contains(item.Guid)))
                .OrderBy(item => item.SafetyClass)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }).ConfigureAwait(true);
        _filtered = filtered;
        if (resetPage)
        {
            _page = 0;
        }
        PopulatePage();
    }

    private static bool MatchesSafety(PluginCatalogEntry item, string label) => label switch
    {
        "脚本插件" => item.ArtifactKind == PluginArtifactKind.ScriptPlugin,
        "可隔离" => item.SafetyClass == PluginSafetyClass.Leaf,
        "基础组件" => item.SafetyClass == PluginSafetyClass.Foundation,
        "被依赖" => item.SafetyClass == PluginSafetyClass.RequiredByOthers,
        "共享 DLL" => item.SafetyClass == PluginSafetyClass.SharedAssembly,
        "GUID 冲突" => item.SafetyClass == PluginSafetyClass.DuplicateGuid,
        "支持程序集" => item.SafetyClass == PluginSafetyClass.SupportAssembly,
        "待确认" => item.SafetyClass == PluginSafetyClass.Unknown,
        _ => true
    };

    private void ChangePage(int delta)
    {
        var maximum = Math.Max(0, (_filtered.Count - 1) / PageSize);
        _page = Math.Clamp(_page + delta, 0, maximum);
        PopulatePage();
    }

    private void PopulatePage()
    {
        var previousId = SelectedItem?.Plugin.Id;
        Items = _filtered
            .Skip(_page * PageSize)
            .Take(PageSize)
            .Select(item => new PluginCatalogItemViewModel(
                item,
                marked => UpdatePluginMark(item.Path, marked))
            {
                IsMarked = _markedPluginPaths.Contains(item.Path)
            })
            .ToArray();
        SelectedItem = Items.FirstOrDefault(item =>
                           item.Plugin.Id.Equals(previousId, StringComparison.OrdinalIgnoreCase))
                       ?? Items.FirstOrDefault();
        var pageCount = Math.Max(1, (int)Math.Ceiling(_filtered.Count / (double)PageSize));
        DisplayText =
            $"共 {_filtered.Count:N0} 项；第 {_page + 1:N0}/{pageCount:N0} 页；本页 {Items.Count:N0} 项。";
        UpdatePageCommands();
    }

    private async Task QuarantineAsync()
    {
        var selected = SelectedItem?.Plugin;
        var marked = _filtered
            .Where(plugin => _markedPluginPaths.Contains(plugin.Path) &&
                             plugin.CanQuarantine)
            .ToArray();
        var targets = marked.Length > 0
            ? marked
            : selected is { CanQuarantine: true }
                ? new[] { selected }
                : Array.Empty<PluginCatalogEntry>();
        if (targets.Length == 0)
        {
            return;
        }

        var plans = new List<OperationPlan>(targets.Length);
        var details = new List<string>(targets.Length);
        foreach (var plugin in targets)
        {
            plans.Add(_catalog.BuildQuarantinePlan(_instance, plugin));
            var dependencies = plugin.Dependencies.Count == 0
                ? "未声明依赖"
                : string.Join(", ", plugin.Dependencies.Select(item => item.Guid));
            var isScript = plugin.ArtifactKind == PluginArtifactKind.ScriptPlugin;
            details.Add(
                $"• {plugin.Name}（{(isScript ? "脚本插件" : "BepInEx DLL")}）" +
                $"{Environment.NewLine}  标识：{plugin.Guid}；依赖：{dependencies}" +
                $"{Environment.NewLine}  文件：{plugin.Path}");
        }

        var detail = string.Join(
                Environment.NewLine,
                details.Take(12)) +
            (details.Count > 12
                ? $"{Environment.NewLine}…另有 {details.Count - 12} 项"
                : string.Empty);
        if (!_dialogs.Confirm(
                "可恢复隔离插件",
                $"{detail}{Environment.NewLine}{Environment.NewLine}" +
                "操作会把所选 DLL / 脚本入口移入隔离区，不删除配置或数据，并支持回滚。" +
                "虽然未发现声明的反向依赖，但不能保证不存在反射/文件名形式的隐式依赖。" +
                "是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var combined = CombineQuarantinePlans(
                plans,
                $"可恢复隔离 {targets.Length:N0} 个插件");
            var result = await _operations.ExecuteAsync(
                    combined,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText =
                $"已隔离 {targets.Length:N0} 个插件；RunId：{result.RunId}。" +
                "建议启动工作室验证，异常时到“备份与回滚”恢复。";
        }
        finally
        {
            IsBusy = false;
        }

        _markedPluginPaths.Clear();
        _duplicatesOnly = false;
        await ScanAsync(refreshOnline: false).ConfigureAwait(true);
    }

    private async Task MarkGuidDuplicatesAsync()
    {
        var snapshot = _snapshot;
        if (snapshot is null)
        {
            return;
        }

        var groups = await Task.Run(() => GuidVersionDedupe.FindDuplicateGroups(
                snapshot.Entries,
                item => item.Guid,
                item => item.Version,
                item => item.ModifiedAt,
                _ => false,
                item => item.Path))
            .ConfigureAwait(true);

        _markedPluginPaths.Clear();
        foreach (var group in groups)
        {
            foreach (var removed in group.Removed)
            {
                _markedPluginPaths.Add(removed.Path);
            }
        }

        _duplicatesOnly = groups.Count > 0;
        await ApplyFilterAsync(resetPage: true).ConfigureAwait(true);
        ClearGuidDuplicatesCommand.RaiseCanExecuteChanged();
        QuarantineCommand.RaiseCanExecuteChanged();
        StatusText = groups.Count == 0
            ? "没有发现 GUID 重复的插件，无需去重。"
            : $"按 GUID 去重：{groups.Count:N0} 组重复，已标记 " +
              $"{_markedPluginPaths.Count:N0} 个旧版本并保留最新版本。" +
              "可在列表勾选调整，然后点击“可恢复隔离所选 / 勾选项”批量隔离。";
    }

    private async Task ClearGuidDuplicatesAsync()
    {
        _markedPluginPaths.Clear();
        _duplicatesOnly = false;
        await ApplyFilterAsync(resetPage: true).ConfigureAwait(true);
        ClearGuidDuplicatesCommand.RaiseCanExecuteChanged();
        QuarantineCommand.RaiseCanExecuteChanged();
        StatusText = "已清除 GUID 去重标记，恢复完整插件列表。";
    }

    private void UpdatePluginMark(string path, bool marked)
    {
        if (marked)
        {
            _markedPluginPaths.Add(path);
        }
        else
        {
            _markedPluginPaths.Remove(path);
        }

        QuarantineCommand.RaiseCanExecuteChanged();
        ClearGuidDuplicatesCommand.RaiseCanExecuteChanged();
    }

    private static OperationPlan CombineQuarantinePlans(
        IReadOnlyList<OperationPlan> plans,
        string title)
    {
        if (plans.Count == 0)
        {
            throw new InvalidOperationException("没有可执行的操作。");
        }

        return new OperationPlan(
            $"batch-quarantine-{Guid.NewGuid():N}",
            plans[0].Instance,
            plans[0].ModuleId,
            title,
            plans.Max(plan => plan.Risk),
            plans.Any(plan => plan.RequiresConfirmation),
            plans.Any(plan => plan.RequiresGameStopped),
            plans.All(plan => plan.SupportsRollback),
            plans.SelectMany(plan => plan.Steps).ToArray());
    }

    private bool CanLoadReleases() =>
        !IsBusy &&
        SelectedItem?.Plugin is
        {
            HasPluginMetadata: true,
            Repository: not null
        };

    private async Task LoadReleasesAsync(bool refreshOnline)
    {
        var plugin = SelectedItem?.Plugin;
        if (plugin is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = refreshOnline
                ? $"正在从 {plugin.Repository} 读取官方历史发布…"
                : "正在读取历史版本缓存…";
            var catalog = await _updates.GetReleasesAsync(
                    _instance,
                    plugin,
                    refreshOnline,
                    CancellationToken.None)
                .ConfigureAwait(true);
            Releases = catalog.Releases
                .Select(item => new PluginReleaseItemViewModel(item))
                .ToArray();
            SelectedRelease = Releases.FirstOrDefault();
            StatusText = catalog.Status;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DownloadReleaseAsync()
    {
        var plugin = SelectedItem?.Plugin;
        var release = SelectedRelease?.Release;
        var snapshot = _snapshot;
        if (plugin is null || release is null || snapshot is null)
        {
            return;
        }

        if (!_dialogs.Confirm(
                "下载并预检官方插件版本",
                $"插件：{plugin.Name}{Environment.NewLine}" +
                $"官方仓库：{release.Repository}{Environment.NewLine}" +
                $"发布：{release.Tag}（{(release.IsPrerelease ? "预发布" : "正式版")}）{Environment.NewLine}" +
                $"资产：{release.AssetName}{Environment.NewLine}" +
                $"大小：{new PluginReleaseItemViewModel(release).Size}{Environment.NewLine}{Environment.NewLine}" +
                "文件只会下载到管理器暂存区，并读取其中 DLL 的 GUID、版本和依赖；" +
                "此步骤不会替换游戏文件。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        ScanPercent = 0;
        try
        {
            var progress = new Progress<ScanProgressEvent>(item =>
            {
                StatusText = item.Message;
                if (item.Percent is not null)
                {
                    ScanPercent = item.Percent.Value;
                }
            });
            DownloadedPackage = await _updates.DownloadAsync(
                    _instance,
                    snapshot,
                    plugin,
                    release,
                    progress,
                    CancellationToken.None)
                .ConfigureAwait(true);
            UpdateFindings = DownloadedPackage.Findings
                .Select(item => new PluginUpdateFindingItemViewModel(item))
                .ToArray();
            StatusText = !DownloadedPackage.CanReplace
                ? "下载完成，但包兼容预检未通过；请查看问题列表中的阻止项。"
                : IsGameModificationBlocked
                    ? $"包兼容预检通过：真实插件版本 " +
                      $"{DownloadedPackage.MatchingPluginVersion ?? "未知"}。" +
                      "当前所选实例仍在运行，关闭 Studio / Game / VR 后即可执行可回滚替换。"
                    : $"下载与预检完成：真实插件版本 " +
                      $"{DownloadedPackage.MatchingPluginVersion ?? "未知"}，当前可以执行可回滚替换。";
            RefreshReplacementAvailability();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReplacePluginAsync()
    {
        var plugin = SelectedItem?.Plugin;
        var package = DownloadedPackage;
        if (plugin is null || package?.CanReplace != true)
        {
            return;
        }
        if (IsGameModificationBlocked)
        {
            StatusText =
                "包兼容预检已经通过，但当前实例仍在运行；为避免 DLL 被占用或写入半成品，本次未执行替换。";
            RefreshReplacementAvailability();
            _dialogs.ShowInfo(
                "暂不能替换插件",
                "下载包与目标 DLL 的兼容预检已经通过。" +
                $"{Environment.NewLine}{Environment.NewLine}" +
                "当前实例的 Studio、Game 或 VR 进程仍在运行。请先正常关闭游戏，" +
                "回到本页后再次点击“可回滚替换当前 DLL”。暂存包不会丢失。");
            return;
        }

        var warnings = package.Findings
            .Where(item => item.Severity == PluginUpdateFindingSeverity.Warning)
            .Select(item => "• " + item.Title)
            .ToArray();
        var warningText = warnings.Length == 0
            ? "没有额外警告。"
            : string.Join(Environment.NewLine, warnings);
        var plan = _updates.BuildReplacePlan(_instance, plugin, package);
        if (!_dialogs.Confirm(
                plan.Title,
                $"本地版本：{plugin.Version ?? "未知"}{Environment.NewLine}" +
                $"目标版本：{package.MatchingPluginVersion ?? "未知"}{Environment.NewLine}" +
                $"方向：{package.VersionDirection}{Environment.NewLine}" +
                $"目标 DLL：{plugin.Path}{Environment.NewLine}" +
                $"发布资产：{package.Release.Repository} / {package.Release.Tag}{Environment.NewLine}{Environment.NewLine}" +
                $"{warningText}{Environment.NewLine}{Environment.NewLine}" +
                "游戏必须关闭。原 DLL 会先进入 SHA-256 备份，替换后可在“备份与回滚”恢复。" +
                "是否继续？"))
        {
            return;
        }

        OperationResult result;
        IsBusy = true;
        try
        {
            result = await _operations.ExecuteAsync(
                    plan,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }

        var completedSummary =
            $"替换已完成：{plugin.Version ?? "未知"} → " +
            $"{package.MatchingPluginVersion ?? "未知"}。";
        var completedDetail =
            $"RunId：{result.RunId}{Environment.NewLine}" +
            $"目标：{plugin.Path}{Environment.NewLine}" +
            "原 DLL 已保存 SHA-256 备份；如验证异常，请到“备份与回滚”恢复。";
        SetReplacementOutcome(plugin.Id, completedSummary, completedDetail);
        DownloadedPackage = null;
        UpdateFindings = Array.Empty<PluginUpdateFindingItemViewModel>();

        try
        {
            await ScanAsync(refreshOnline: false).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetReplacementOutcome(
                plugin.Id,
                completedSummary + " 插件清单刷新失败，但不会撤销已完成的替换。",
                completedDetail);
            StatusText =
                $"插件替换已完成；RunId：{result.RunId}。清单刷新失败：{exception.Message}";
            _dialogs.ShowError(
                "插件替换已完成，清单刷新失败",
                $"替换和备份已经完成，RunId：{result.RunId}。" +
                $"{Environment.NewLine}{Environment.NewLine}" +
                $"仅后续清单刷新失败：{exception.Message}");
            return;
        }

        SetReplacementOutcome(plugin.Id, completedSummary, completedDetail);
        StatusText =
            $"插件替换完成；RunId：{result.RunId}。已刷新本地版本，请启动 Studio 验证，异常时立即回滚。";
    }

    private bool CanAnalyzePlugin() =>
        !IsBusy &&
        SelectedItem?.Plugin is { } plugin &&
        (plugin.HasPluginMetadata ||
         plugin.ArtifactKind == PluginArtifactKind.ScriptPlugin) &&
        _pluginAi.GetAvailability().IsAvailable;

    private async Task AnalyzePluginAsync()
    {
        var plugin = SelectedItem?.Plugin;
        if (plugin is null)
        {
            return;
        }
        var releases = Releases.Select(item => item.Release).ToArray();
        var preview = _pluginAi.BuildPreview(plugin, releases);
        if (!_dialogs.Confirm(
                "Codex 插件兼容性分析",
                $"即将发送给当前 AI 后端（Codex / DeepSeek）：{Environment.NewLine}" +
                $"插件：{preview.PluginName}{Environment.NewLine}" +
                $"脱敏元数据：{preview.MetadataItemCount:N0} 条{Environment.NewLine}" +
                $"官方版本记录：{preview.ReleaseCount:N0} 条{Environment.NewLine}" +
                $"相关错误证据：{preview.ErrorEvidenceCount:N0} 条{Environment.NewLine}{Environment.NewLine}" +
                "不会发送 DLL、脚本源文件、角色卡、场景文件或完整游戏日志；绝对路径和邮箱会脱敏。" +
                "Codex 使用临时会话和只读沙箱，只返回建议，不会下载或替换插件。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        StatusText = "AI 正在分析插件依赖、官方历史版本和相关错误证据…";
        try
        {
            LastAiAnalysis = await _pluginAi.AnalyzeAsync(
                    plugin,
                    releases,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await LoadAiHistoryAsync(
                    LastAiAnalysis.AnalysisId,
                    force: true)
                .ConfigureAwait(true);
            StatusText =
                $"AI 分析完成：风险 {LastAiAnalysis.Document.RiskLevel}，" +
                $"置信度 {LastAiAnalysis.Document.Confidence}%。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenDownloadedFolder()
    {
        if (DownloadedPackage is not null)
        {
            _dialogs.OpenFolder(DownloadedPackage.PackagePath);
        }
    }

    private void OpenPluginAiReport()
    {
        if (LastAiAnalysis is not null)
        {
            _dialogs.OpenFolder(LastAiAnalysis.ReportPath);
        }
    }

    private void ClearPluginSpecificState()
    {
        Releases = Array.Empty<PluginReleaseItemViewModel>();
        _selectedRelease = null;
        OnPropertyChanged(nameof(SelectedRelease));
        DownloadedPackage = null;
        UpdateFindings = Array.Empty<PluginUpdateFindingItemViewModel>();
        LastAiAnalysis = null;
        DownloadReleaseCommand.RaiseCanExecuteChanged();
        ReplacePluginCommand.RaiseCanExecuteChanged();
        OpenDownloadedFolderCommand.RaiseCanExecuteChanged();
        OpenPluginAiReportCommand.RaiseCanExecuteChanged();
    }

    private async Task LoadAiHistoryAsync(
        string? selectAnalysisId = null,
        bool force = false)
    {
        if (_isHistoryLoading || (!force && _aiHistoryLoaded))
        {
            return;
        }

        _isHistoryLoading = true;
        RefreshAiHistoryCommand.RaiseCanExecuteChanged();
        try
        {
            var results = await _aiHistoryStore.LoadPluginHistoryAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            AiHistory = results
                .Select(item => new PluginAiHistoryItemViewModel(item))
                .ToArray();
            _aiHistoryLoaded = true;
            SelectedAiHistory = !string.IsNullOrWhiteSpace(selectAnalysisId)
                ? AiHistory.FirstOrDefault(item =>
                    item.Result.AnalysisId.Equals(
                        selectAnalysisId,
                        StringComparison.Ordinal))
                : null;
            RestoreAiForSelectedPlugin();
        }
        finally
        {
            _isHistoryLoading = false;
            RefreshAiHistoryCommand.RaiseCanExecuteChanged();
        }
    }

    private void RestoreAiForSelectedPlugin()
    {
        if (AiHistory.Count == 0)
        {
            LastAiAnalysis = null;
            SelectedAiHistory = null;
            return;
        }

        var plugin = SelectedItem?.Plugin;
        var match = plugin is null
            ? AiHistory.FirstOrDefault()
            : AiHistory.FirstOrDefault(item =>
                  !string.IsNullOrWhiteSpace(item.Result.SubjectId) &&
                  item.Result.SubjectId.Equals(
                      plugin.Id,
                      StringComparison.OrdinalIgnoreCase)) ??
              AiHistory.FirstOrDefault(item =>
                  item.SubjectName.Equals(
                      plugin.Name,
                      StringComparison.OrdinalIgnoreCase));
        SelectedAiHistory = match ?? AiHistory.FirstOrDefault();
    }

    private bool HasReplacementOutcomeForSelection =>
        !string.IsNullOrWhiteSpace(_lastReplacementSummary) &&
        string.Equals(
            _lastReplacementPluginId,
            SelectedItem?.Plugin.Id,
            StringComparison.OrdinalIgnoreCase);

    private bool IsGameModificationBlocked =>
        _managerReportedGameRunning || _instances.IsGameRunning(_instance);

    private void SetReplacementOutcome(
        string pluginId,
        string summary,
        string detail)
    {
        _lastReplacementPluginId = pluginId;
        _lastReplacementSummary = summary;
        _lastReplacementDetail = detail;
        OnPropertyChanged(nameof(UpdateSummary));
        OnPropertyChanged(nameof(DownloadedPackageDetail));
    }

    private void ClearReplacementOutcome()
    {
        _lastReplacementPluginId = null;
        _lastReplacementSummary = null;
        _lastReplacementDetail = null;
        OnPropertyChanged(nameof(UpdateSummary));
        OnPropertyChanged(nameof(DownloadedPackageDetail));
    }

    private void RefreshReplacementAvailability()
    {
        OnPropertyChanged(nameof(UpdateSummary));
        ReplacePluginCommand.RaiseCanExecuteChanged();
    }

    private void OpenOfficial()
    {
        var homepage = SelectedItem?.Plugin.Homepage;
        if (!string.IsNullOrWhiteSpace(homepage))
        {
            _dialogs.OpenUrl(homepage);
        }
    }

    private void OpenFolder()
    {
        if (SelectedItem is not null)
        {
            _dialogs.OpenFolder(SelectedItem.Plugin.Path);
        }
    }

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        _managerReportedGameRunning = false;
        OnPropertyChanged(nameof(AnalysisPath));
        OnPropertyChanged(nameof(ScanScopeText));
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        _snapshot = null;
        _filtered = Array.Empty<PluginCatalogEntry>();
        Items = Array.Empty<PluginCatalogItemViewModel>();
        SelectedItem = null;
        ClearPluginSpecificState();
        AiHistory = Array.Empty<PluginAiHistoryItemViewModel>();
        SelectedAiHistory = null;
        _aiHistoryLoaded = false;
        _page = 0;
        _hasLoaded = false;
        _markedPluginPaths.Clear();
        _duplicatesOnly = false;
        DisplayText = "尚无插件清单。";
        StatusText = _isActive
            ? "实例已切换；请读取该实例缓存或重新扫描。"
            : "插件管理尚未加载。";
        if (_isActive)
        {
            await LoadAiHistoryAsync(force: true).ConfigureAwait(true);
        }
    }

    private Task HandleGameRuntimeChangedAsync(
        GameInstanceId instance,
        bool isRunning)
    {
        if (instance != _instance)
        {
            return Task.CompletedTask;
        }

        void ApplyState()
        {
            _managerReportedGameRunning = isRunning;
            RefreshReplacementAvailability();
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyState();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(ApplyState).Task;
    }

    private async Task SelectAnalysisFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择主要插件目录（递归读取 DLL，并识别其中 Console/Lib 脚本入口）",
            AnalysisPath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                InstanceContentPathKind.Plugins,
                selected,
                CancellationToken.None)
            .ConfigureAwait(true);
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
        StatusText = "插件分析目录已更新；请重新扫描本地插件。";
    }

    private async Task ResetAnalysisFolderAsync()
    {
        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                InstanceContentPathKind.Plugins,
                null,
                CancellationToken.None)
            .ConfigureAwait(true);
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
        StatusText = "插件分析目录已恢复为 BepInEx/plugins。";
    }

    private void UpdateCommands()
    {
        ScanCommand.RaiseCanExecuteChanged();
        RefreshOnlineCommand.RaiseCanExecuteChanged();
        LoadCacheCommand.RaiseCanExecuteChanged();
        FilterCommand.RaiseCanExecuteChanged();
        MarkGuidDuplicatesCommand.RaiseCanExecuteChanged();
        ClearGuidDuplicatesCommand.RaiseCanExecuteChanged();
        QuarantineCommand.RaiseCanExecuteChanged();
        SelectAnalysisFolderCommand.RaiseCanExecuteChanged();
        ResetAnalysisFolderCommand.RaiseCanExecuteChanged();
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        LoadReleaseHistoryCommand.RaiseCanExecuteChanged();
        LoadReleaseCacheCommand.RaiseCanExecuteChanged();
        DownloadReleaseCommand.RaiseCanExecuteChanged();
        ReplacePluginCommand.RaiseCanExecuteChanged();
        OpenDownloadedFolderCommand.RaiseCanExecuteChanged();
        AnalyzePluginCommand.RaiseCanExecuteChanged();
        OpenPluginAiReportCommand.RaiseCanExecuteChanged();
        UpdatePageCommands();
    }

    private void UpdatePageCommands()
    {
        PreviousPageCommand.RaiseCanExecuteChanged();
        NextPageCommand.RaiseCanExecuteChanged();
    }

    private void OnError(Exception exception)
    {
        StatusText = "插件管理操作失败。";
        _dialogs.ShowError("插件管理", exception.Message);
    }

    public void Dispose()
    {
        _isActive = false;
        _instanceSubscription.Dispose();
        _gameStartedSubscription.Dispose();
        _gameExitedSubscription.Dispose();
    }
}
