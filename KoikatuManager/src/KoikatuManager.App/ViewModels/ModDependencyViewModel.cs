using System.Collections.ObjectModel;
using System.IO;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class ModPackageItemViewModel(
    ModPackageDescriptor package,
    IReadOnlySet<string> conflictGuids,
    Action<bool>? markChanged = null) : ObservableObject
{
    private readonly Action<bool>? _markChanged = markChanged;
    private bool _isMarked;
    public ModPackageDescriptor Package { get; } = package;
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
    public string FileName => Package.FileName;
    public string Guid => Package.Guid ?? "—";
    public string Name => Package.Name ?? System.IO.Path.GetFileNameWithoutExtension(Package.FileName);
    public string Version => Package.Version ?? "—";
    public string Kind => Package.Kind == ModPackageKind.Zipmod ? "zipmod" : "插件";
    public string Status => Package.IsCorrupt
        ? "损坏"
        : Package.Guid is not null && conflictGuids.Contains(Package.Guid)
            ? "GUID 冲突"
            : "正常";
    public string Path => Package.Path;
}

public sealed class SceneResourceItemViewModel(ManagedResourceEntry entry)
{
    public ManagedResourceEntry Entry { get; } = entry;
    public string DisplayName => string.IsNullOrWhiteSpace(Entry.RelativeFolder)
        ? Entry.Name
        : $"{Entry.RelativeFolder} \\ {Entry.Name}";
}

public sealed class SceneDependencyItemViewModel(SceneDependencyDescriptor dependency)
{
    public SceneDependencyDescriptor Dependency { get; } = dependency;
    public string Guid => Dependency.Guid;
    public string State => Dependency.State switch
    {
        DependencyState.Installed => "已安装",
        DependencyState.Missing => "缺失",
        DependencyState.Conflict => "版本冲突",
        DependencyState.AvailableInOtherInstance => "另一实例可用",
        _ => "待确认"
    };
    public string Evidence => Dependency.Evidence;
    public string SuggestedAction => Dependency.SuggestedAction;
}

public sealed class CardDependencyItemViewModel(
    CharacterCardDependencyDescriptor dependency)
{
    public CharacterCardDependencyDescriptor Dependency { get; } = dependency;
    public string Guid => Dependency.Guid;
    public string State => Dependency.State switch
    {
        DependencyState.Installed => "已安装",
        DependencyState.Missing => "缺失",
        DependencyState.Conflict => "版本冲突",
        DependencyState.AvailableInOtherInstance => "另一实例可用",
        _ => "待确认"
    };
    public string Evidence => Dependency.Evidence;
    public string SuggestedAction => Dependency.SuggestedAction;
    public string BaseTag => Dependency.IsLikelyBaseGame
        ? "可能为基础部件"
        : "第三方";
}

public sealed class OnlineModItemViewModel(OnlineModCandidate candidate)
{
    public OnlineModCandidate Candidate { get; } = candidate;
    public string Name => Candidate.DisplayName;
    public string Asset => Candidate.AssetName;
    public string Version => Candidate.Version;
    public string Repository => Candidate.Repository;
    public string Size => FormatBytes(Candidate.SizeBytes);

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

public sealed class ModDependencyViewModel : ObservableObject, IDisposable
{
    private const int PackagePageSize = 250;
    private const int OnlineSearchTabIndex = 2;
    private readonly IModIndexService _modIndex;
    private readonly IResourceLibraryService _library;
    private readonly IOfficialModSourceService _officialSource;
    private readonly IOperationService _operations;
    private readonly IToolRegistry _tools;
    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private GameInstanceId _instance;
    private ModPackageItemViewModel? _selectedPackage;
    private SceneResourceItemViewModel? _selectedScene;
    private SceneResourceItemViewModel? _selectedCard;
    private SceneDependencyItemViewModel? _selectedDependency;
    private CardDependencyItemViewModel? _selectedCardDependency;
    private OnlineModItemViewModel? _selectedOnlineMod;
    private bool _isBusy;
    private bool _hideBaseCandidates = true;
    private bool _cardsLoaded;
    private string? _sceneSourceRoot;
    private string? _cardSourceRoot;
    private string _statusText = "尚未加载 MOD 索引。";
    private string _searchText = string.Empty;
    private string _onlineQuery = string.Empty;
    private int _scanPercent;
    private string _sceneSummary = "选择场景后可分析 GUID 依赖。";
    private string _cardSummary = "选择人物卡后可分析其引用的部件与插件标识。";
    private string _sceneSourceText = string.Empty;
    private string _cardSourceText = string.Empty;
    private string _packageQuery = string.Empty;
    private string _packageDisplayText = "尚未加载索引。";
    private bool _packagesDuplicatesOnly;
    private ModIndexSnapshot? _latestSnapshot;
    private readonly HashSet<string> _markedPackagePaths =
        new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ModPackageDescriptor> _filteredPackages =
        Array.Empty<ModPackageDescriptor>();
    private IReadOnlySet<string> _conflictGuids =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ModPackageItemViewModel> _packages =
        Array.Empty<ModPackageItemViewModel>();
    private IReadOnlyList<SceneResourceItemViewModel> _scenes =
        Array.Empty<SceneResourceItemViewModel>();
    private IReadOnlyList<SceneResourceItemViewModel> _cards =
        Array.Empty<SceneResourceItemViewModel>();
    private CharacterCardDependencyAnalysis? _cardAnalysis;
    private int _packagePage;
    private bool _isActive;
    private bool _hasLoaded;
    private int _selectedTabIndex;
    private NamedOption<ManagedResourceKind> _selectedCardKindOption =
        new(ManagedResourceKind.FemaleCharacter, "女性角色");

    public ModDependencyViewModel(
        IModIndexService modIndex,
        IResourceLibraryService library,
        IOfficialModSourceService officialSource,
        IOperationService operations,
        IToolRegistry tools,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _modIndex = modIndex;
        _library = library;
        _officialSource = officialSource;
        _operations = operations;
        _tools = tools;
        _instances = instances;
        _events = events;
        _dialogs = dialogs;
        _instance = initialInstance;
        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsBusy, OnError);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy, OnError);
        AnalyzeSceneCommand = new AsyncRelayCommand(
            AnalyzeSceneAsync,
            () => !IsBusy && SelectedScene is not null,
            OnError);
        CopyDependencyCommand = new AsyncRelayCommand(
            CopyDependencyAsync,
            () => !IsBusy &&
                  SelectedDependency?.Dependency.State ==
                  DependencyState.AvailableInOtherInstance,
            OnError);
        SearchMissingDependencyCommand = new AsyncRelayCommand(
            SearchMissingDependencyAsync,
            () => !IsBusy &&
                  SelectedDependency?.Dependency.State !=
                  DependencyState.Installed,
            OnError);
        OpenDependencySearchCommand = new RelayCommand(
            OpenDependencySearch,
            () => SelectedDependency?.Dependency.State !=
                  DependencyState.Installed);
        CopyCardDependencyCommand = new AsyncRelayCommand(
            CopyCardDependencyAsync,
            () => !IsBusy &&
                  SelectedCardDependency?.Dependency.State ==
                  DependencyState.AvailableInOtherInstance,
            OnError);
        SearchCardDependencyCommand = new AsyncRelayCommand(
            SearchCardDependencyAsync,
            () => !IsBusy &&
                  SelectedCardDependency?.Dependency.State !=
                  DependencyState.Installed,
            OnError);
        OpenCardDependencySearchCommand = new RelayCommand(
            OpenCardDependencySearch,
            () => SelectedCardDependency?.Dependency.State !=
                  DependencyState.Installed);
        QuarantinePackageCommand = new AsyncRelayCommand(
            QuarantinePackageAsync,
            () => !IsBusy &&
                  ((SelectedPackage is not null &&
                    (SelectedPackage.Package.IsCorrupt ||
                     SelectedPackage.Status == "GUID 冲突")) ||
                   _markedPackagePaths.Count > 0),
            OnError);
        OnlineSearchCommand = new AsyncRelayCommand(
            SearchOnlineAsync,
            () => !IsBusy && OnlineQuery.Trim().Length >= 2,
            OnError);
        DownloadInstallCommand = new AsyncRelayCommand(
            DownloadInstallAsync,
            () => !IsBusy && SelectedOnlineMod is not null,
            OnError);
        OpenReleaseCommand = new RelayCommand(
            OpenRelease,
            () => SelectedOnlineMod is not null);
        LaunchKkManagerCommand = new AsyncRelayCommand(
            LaunchKkManagerAsync,
            () => !IsBusy,
            OnError);
        FilterPackagesCommand = new AsyncRelayCommand(
            () => ApplyPackageFilterAsync(resetPage: true),
            () => !IsBusy,
            OnError);
        MarkPackageGuidDuplicatesCommand = new AsyncRelayCommand(
            MarkPackageGuidDuplicatesAsync,
            () => !IsBusy && _latestSnapshot is not null,
            OnError);
        ClearPackageGuidDuplicatesCommand = new AsyncRelayCommand(
            ClearPackageGuidDuplicatesAsync,
            () => !IsBusy &&
                  (_markedPackagePaths.Count > 0 || _packagesDuplicatesOnly),
            OnError);
        PreviousPackagePageCommand = new RelayCommand(
            () => ChangePackagePage(-1),
            () => _packagePage > 0);
        NextPackagePageCommand = new RelayCommand(
            () => ChangePackagePage(1),
            () => (_packagePage + 1) * PackagePageSize < _filteredPackages.Count);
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
        SelectSceneFolderCommand = new AsyncRelayCommand(
            SelectSceneFolderAsync,
            () => !IsBusy,
            OnError);
        SelectSceneFileCommand = new AsyncRelayCommand(
            SelectSceneFileAsync,
            () => !IsBusy,
            OnError);
        ResetSceneSourceCommand = new AsyncRelayCommand(
            ResetSceneSourceAsync,
            () => !IsBusy,
            OnError);
        OpenSceneSourceCommand = new RelayCommand(
            OpenSceneSource,
            () => SceneSourcePath is not null);
        SelectCardFolderCommand = new AsyncRelayCommand(
            SelectCardFolderAsync,
            () => !IsBusy,
            OnError);
        SelectCardFileCommand = new AsyncRelayCommand(
            SelectCardFileAsync,
            () => !IsBusy,
            OnError);
        ResetCardSourceCommand = new AsyncRelayCommand(
            ResetCardSourceAsync,
            () => !IsBusy,
            OnError);
        OpenCardSourceCommand = new RelayCommand(
            OpenCardSource,
            () => CardSourcePath is not null);
        AnalyzeCardCommand = new AsyncRelayCommand(
            AnalyzeCardAsync,
            () => !IsBusy && SelectedCard is not null,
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
    }

    public IReadOnlyList<ModPackageItemViewModel> Packages
    {
        get => _packages;
        private set => SetProperty(ref _packages, value);
    }

    public IReadOnlyList<SceneResourceItemViewModel> Scenes
    {
        get => _scenes;
        private set => SetProperty(ref _scenes, value);
    }

    public ObservableCollection<SceneDependencyItemViewModel> Dependencies { get; } = new();
    public ObservableCollection<OnlineModItemViewModel> OnlineMods { get; } = new();
    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand AnalyzeSceneCommand { get; }
    public AsyncRelayCommand CopyDependencyCommand { get; }
    public AsyncRelayCommand SearchMissingDependencyCommand { get; }
    public RelayCommand OpenDependencySearchCommand { get; }
    public AsyncRelayCommand CopyCardDependencyCommand { get; }
    public AsyncRelayCommand SearchCardDependencyCommand { get; }
    public RelayCommand OpenCardDependencySearchCommand { get; }
    public AsyncRelayCommand QuarantinePackageCommand { get; }
    public AsyncRelayCommand OnlineSearchCommand { get; }
    public AsyncRelayCommand DownloadInstallCommand { get; }
    public RelayCommand OpenReleaseCommand { get; }
    public AsyncRelayCommand LaunchKkManagerCommand { get; }
    public AsyncRelayCommand FilterPackagesCommand { get; }
    public AsyncRelayCommand MarkPackageGuidDuplicatesCommand { get; }
    public AsyncRelayCommand ClearPackageGuidDuplicatesCommand { get; }
    public RelayCommand PreviousPackagePageCommand { get; }
    public RelayCommand NextPackagePageCommand { get; }
    public AsyncRelayCommand SelectAnalysisFolderCommand { get; }
    public AsyncRelayCommand ResetAnalysisFolderCommand { get; }
    public RelayCommand OpenAnalysisFolderCommand { get; }
    public AsyncRelayCommand SelectSceneFolderCommand { get; }
    public AsyncRelayCommand SelectSceneFileCommand { get; }
    public AsyncRelayCommand ResetSceneSourceCommand { get; }
    public RelayCommand OpenSceneSourceCommand { get; }
    public AsyncRelayCommand SelectCardFolderCommand { get; }
    public AsyncRelayCommand SelectCardFileCommand { get; }
    public AsyncRelayCommand ResetCardSourceCommand { get; }
    public RelayCommand OpenCardSourceCommand { get; }
    public AsyncRelayCommand AnalyzeCardCommand { get; }
    public string AnalysisPath =>
        _instances.Get(_instance).ContentPaths?.Mods.FirstOrDefault() ??
        Path.Combine(_instances.Get(_instance).RootPath, "mods");

    public ModPackageItemViewModel? SelectedPackage
    {
        get => _selectedPackage;
        set
        {
            if (SetProperty(ref _selectedPackage, value))
            {
                QuarantinePackageCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public SceneResourceItemViewModel? SelectedScene
    {
        get => _selectedScene;
        set
        {
            if (SetProperty(ref _selectedScene, value))
            {
                AnalyzeSceneCommand.RaiseCanExecuteChanged();
                OpenSceneSourceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<SceneResourceItemViewModel> Cards
    {
        get => _cards;
        private set => SetProperty(ref _cards, value);
    }

    public SceneResourceItemViewModel? SelectedCard
    {
        get => _selectedCard;
        set
        {
            if (SetProperty(ref _selectedCard, value))
            {
                AnalyzeCardCommand.RaiseCanExecuteChanged();
                OpenCardSourceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public SceneDependencyItemViewModel? SelectedDependency
    {
        get => _selectedDependency;
        set
        {
            if (SetProperty(ref _selectedDependency, value))
            {
                CopyDependencyCommand.RaiseCanExecuteChanged();
                SearchMissingDependencyCommand.RaiseCanExecuteChanged();
                OpenDependencySearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ObservableCollection<CardDependencyItemViewModel> CardDependencies { get; } = new();

    public CardDependencyItemViewModel? SelectedCardDependency
    {
        get => _selectedCardDependency;
        set
        {
            if (SetProperty(ref _selectedCardDependency, value))
            {
                CopyCardDependencyCommand.RaiseCanExecuteChanged();
                SearchCardDependencyCommand.RaiseCanExecuteChanged();
                OpenCardDependencySearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CardSummary
    {
        get => _cardSummary;
        private set => SetProperty(ref _cardSummary, value);
    }

    public string SceneSourceText
    {
        get => _sceneSourceText;
        private set => SetProperty(ref _sceneSourceText, value);
    }

    public string CardSourceText
    {
        get => _cardSourceText;
        private set => SetProperty(ref _cardSourceText, value);
    }

    public string? SceneSourcePath =>
        _sceneSourceRoot ??
        SelectedScene?.Entry.FullPath ??
        DefaultSceneRoot();

    public string? CardSourcePath =>
        _cardSourceRoot ??
        SelectedCard?.Entry.FullPath ??
        DefaultCardRoot();

    public bool HideBaseCandidates
    {
        get => _hideBaseCandidates;
        set
        {
            if (SetProperty(ref _hideBaseCandidates, value))
            {
                ApplyCardDependencyFilter();
            }
        }
    }

    public IReadOnlyList<NamedOption<ManagedResourceKind>> CardKindOptions { get; } =
        new[]
        {
            new NamedOption<ManagedResourceKind>(
                ManagedResourceKind.FemaleCharacter,
                "女性角色"),
            new NamedOption<ManagedResourceKind>(
                ManagedResourceKind.MaleCharacter,
                "男性角色")
        };

    public NamedOption<ManagedResourceKind> SelectedCardKindOption
    {
        get => _selectedCardKindOption;
        set
        {
            if (!SetProperty(ref _selectedCardKindOption, value))
            {
                return;
            }

            _cardSourceRoot = null;
            _cardsLoaded = false;
            _cardAnalysis = null;
            CardDependencies.Clear();
            SelectedCardDependency = null;
            CardSummary = "选择人物卡后可分析其引用的部件与插件标识。";
            CardSourceText = string.Empty;
            Cards = Array.Empty<SceneResourceItemViewModel>();
            _ = LoadCardsAsync();
        }
    }

    public OnlineModItemViewModel? SelectedOnlineMod
    {
        get => _selectedOnlineMod;
        set
        {
            if (SetProperty(ref _selectedOnlineMod, value))
            {
                DownloadInstallCommand.RaiseCanExecuteChanged();
                OpenReleaseCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public string OnlineQuery
    {
        get => _onlineQuery;
        set
        {
            if (SetProperty(ref _onlineQuery, value))
            {
                OnlineSearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public string PackageQuery
    {
        get => _packageQuery;
        set => SetProperty(ref _packageQuery, value);
    }

    public string PackageDisplayText
    {
        get => _packageDisplayText;
        private set => SetProperty(ref _packageDisplayText, value);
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

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public int ScanPercent
    {
        get => _scanPercent;
        private set => SetProperty(ref _scanPercent, value);
    }

    public string SceneSummary
    {
        get => _sceneSummary;
        private set => SetProperty(ref _sceneSummary, value);
    }

    public void Activate()
    {
        _isActive = true;
        if (!_hasLoaded)
        {
            StatusText = "MOD 页面已就绪。点击“刷新索引”读取缓存，或点击“扫描 MOD”重新建立索引。";
        }
        if (!_cardsLoaded)
        {
            _ = LoadCardsAsync();
        }
    }

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        OnPropertyChanged(nameof(AnalysisPath));
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        _hasLoaded = false;
        _latestSnapshot = null;
        _filteredPackages = Array.Empty<ModPackageDescriptor>();
        Packages = Array.Empty<ModPackageItemViewModel>();
        Scenes = Array.Empty<SceneResourceItemViewModel>();
        Cards = Array.Empty<SceneResourceItemViewModel>();
        _cardsLoaded = false;
        _sceneSourceRoot = null;
        _cardSourceRoot = null;
        _cardAnalysis = null;
        _markedPackagePaths.Clear();
        _packagesDuplicatesOnly = false;
        CardDependencies.Clear();
        SelectedCardDependency = null;
        SceneSourceText = string.Empty;
        CardSourceText = string.Empty;
        CardSummary = "选择人物卡后可分析其引用的部件与插件标识。";
        PackageDisplayText = "尚未加载索引。";
        StatusText = _isActive
            ? "实例已切换。点击“刷新索引”读取该实例缓存，或点击“扫描 MOD”重新建立索引。"
            : "尚未加载 MOD 索引。";
        await Task.CompletedTask;
    }

    private async Task SelectAnalysisFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择 MOD 分析目录（将递归读取 zipmod）",
            AnalysisPath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                InstanceContentPathKind.Mods,
                selected,
                CancellationToken.None)
            .ConfigureAwait(true);
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
        StatusText = "MOD 分析目录已更新；请重新扫描 MOD。";
    }

    private async Task ResetAnalysisFolderAsync()
    {
        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                InstanceContentPathKind.Mods,
                null,
                CancellationToken.None)
            .ConfigureAwait(true);
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
        StatusText = "MOD 分析目录已恢复为自动发现路径。";
    }

    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var snapshot = await _modIndex.GetLatestAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await PopulatePackagesAsync(snapshot).ConfigureAwait(true);
            await LoadScenesAsync().ConfigureAwait(true);
            _hasLoaded = true;
            StatusText = snapshot is null
                ? "尚无 MOD 索引；点击“扫描 MOD”建立索引。"
                : $"索引时间 {snapshot.CapturedAt:yyyy-MM-dd HH:mm}；" +
                  $"{snapshot.Packages.Count:N0} 个包，{snapshot.Conflicts.Count:N0} 组冲突，" +
                  $"{snapshot.CorruptCount:N0} 个损坏包。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ScanAsync()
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
            var snapshot = await _modIndex.ScanAsync(
                    _instance,
                    progress,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await PopulatePackagesAsync(snapshot).ConfigureAwait(true);
            ScanPercent = 100;
            StatusText =
                $"扫描完成：{snapshot.Packages.Count:N0} 个包，" +
                $"{snapshot.Conflicts.Count:N0} 组 GUID 冲突，" +
                $"{snapshot.CorruptCount:N0} 个损坏包。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadScenesAsync()
    {
        var page = await _library.QueryAsync(
                new ManagedResourceQuery(
                    _instance,
                    ManagedResourceKind.StudioScene,
                    null,
                    true,
                    SearchText,
                    0,
                    300),
                CancellationToken.None)
            .ConfigureAwait(true);
        var previousPath = SelectedScene?.Entry.FullPath;
        Scenes = page.Items
            .Select(scene => new SceneResourceItemViewModel(scene))
            .ToArray();

        SelectedScene = Scenes.FirstOrDefault(item =>
                            item.Entry.FullPath.Equals(
                                previousPath,
                                StringComparison.OrdinalIgnoreCase))
                        ?? Scenes.FirstOrDefault();
    }

    private async Task SelectSceneFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择场景目录（将递归列出其中的 .png 场景）",
            _sceneSourceRoot ?? DefaultSceneRoot());
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        IsBusy = true;
        try
        {
            _sceneSourceRoot = Path.GetFullPath(selected);
            await LoadScenesFromFolderAsync(_sceneSourceRoot).ConfigureAwait(true);
            SceneSourceText = $"自定义场景目录：{_sceneSourceRoot}";
            StatusText = Scenes.Count == 0
                ? "所选目录没有找到 .png 场景文件。"
                : $"已从自定义目录载入 {Scenes.Count:N0} 个场景。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Task SelectSceneFileAsync()
    {
        var selected = _dialogs.OpenFile(
            "选择场景 PNG 文件",
            "Studio 场景 (*.png)|*.png|所有文件 (*.*)|*.*",
            _sceneSourceRoot ?? DefaultSceneRoot());
        if (string.IsNullOrWhiteSpace(selected))
        {
            return Task.CompletedTask;
        }

        IsBusy = true;
        try
        {
            _sceneSourceRoot = null;
            var entry = CreateExternalEntry(
                ManagedResourceKind.StudioScene,
                selected);
            Scenes = new[] { new SceneResourceItemViewModel(entry) };
            SelectedScene = Scenes[0];
            SceneSourceText = $"场景文件：{entry.FullPath}";
            StatusText = "已选择外部场景文件；可直接分析依赖。";
        }
        finally
        {
            IsBusy = false;
        }

        return Task.CompletedTask;
    }

    private async Task ResetSceneSourceAsync()
    {
        IsBusy = true;
        try
        {
            _sceneSourceRoot = null;
            SceneSourceText = "内置场景目录（自动发现）";
            await LoadScenesAsync().ConfigureAwait(true);
            StatusText = "场景来源已恢复为内置目录。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenSceneSource()
    {
        var path = SceneSourcePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _dialogs.OpenFolder(path);
    }

    private async Task LoadScenesFromFolderAsync(string folder)
    {
        var previousPath = SelectedScene?.Entry.FullPath;
        var items = await Task.Run(() =>
        {
            if (!Directory.Exists(folder))
            {
                return Array.Empty<ManagedResourceEntry>();
            }

            return Directory.EnumerateFiles(
                    folder,
                    "*.png",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    })
                .Take(3000)
                .Select(path => CreateExternalEntry(
                    ManagedResourceKind.StudioScene,
                    path))
                .ToArray();
        }).ConfigureAwait(true);
        Scenes = items
            .Select(item => new SceneResourceItemViewModel(item))
            .ToArray();
        SelectedScene = Scenes.FirstOrDefault(item =>
                            item.Entry.FullPath.Equals(
                                previousPath,
                                StringComparison.OrdinalIgnoreCase))
                        ?? Scenes.FirstOrDefault();
    }

    private async Task LoadCardsAsync()
    {
        if (_cardsLoaded || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var kind = SelectedCardKindOption.Value;
            var page = await _library.QueryAsync(
                    new ManagedResourceQuery(
                        _instance,
                        kind,
                        null,
                        true,
                        SearchText,
                        0,
                        300),
                    CancellationToken.None)
                .ConfigureAwait(true);
            var previousPath = SelectedCard?.Entry.FullPath;
            Cards = page.Items
                .Select(card => new SceneResourceItemViewModel(card))
                .ToArray();
            SelectedCard = Cards.FirstOrDefault(item =>
                               item.Entry.FullPath.Equals(
                                   previousPath,
                                   StringComparison.OrdinalIgnoreCase))
                           ?? Cards.FirstOrDefault();
            _cardsLoaded = true;
            CardSourceText = CardSourcePath is null
                ? string.Empty
                : $"内置人物卡目录：{DefaultCardRoot()}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SelectCardFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择人物卡目录（将递归列出其中的 .png 人物卡）",
            _cardSourceRoot ?? DefaultCardRoot());
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        IsBusy = true;
        try
        {
            _cardSourceRoot = Path.GetFullPath(selected);
            var kind = SelectedCardKindOption.Value;
            var previousPath = SelectedCard?.Entry.FullPath;
            var items = await Task.Run(() =>
            {
                if (!Directory.Exists(_cardSourceRoot))
                {
                    return Array.Empty<ManagedResourceEntry>();
                }

                return Directory.EnumerateFiles(
                        _cardSourceRoot,
                        "*.png",
                        new EnumerationOptions
                        {
                            RecurseSubdirectories = true,
                            IgnoreInaccessible = true,
                            AttributesToSkip = FileAttributes.ReparsePoint
                        })
                    .Take(3000)
                    .Select(path => CreateExternalEntry(kind, path))
                    .ToArray();
            }).ConfigureAwait(true);
            Cards = items
                .Select(item => new SceneResourceItemViewModel(item))
                .ToArray();
            SelectedCard = Cards.FirstOrDefault(item =>
                                item.Entry.FullPath.Equals(
                                    previousPath,
                                    StringComparison.OrdinalIgnoreCase))
                            ?? Cards.FirstOrDefault();
            _cardsLoaded = true;
            CardSourceText = $"自定义人物卡目录：{_cardSourceRoot}";
            StatusText = Cards.Count == 0
                ? "所选目录没有找到 .png 人物卡。"
                : $"已从自定义目录载入 {Cards.Count:N0} 张人物卡。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Task SelectCardFileAsync()
    {
        var selected = _dialogs.OpenFile(
            "选择人物卡 PNG 文件",
            "人物卡 (*.png)|*.png|所有文件 (*.*)|*.*",
            _cardSourceRoot ?? DefaultCardRoot());
        if (string.IsNullOrWhiteSpace(selected))
        {
            return Task.CompletedTask;
        }

        IsBusy = true;
        try
        {
            _cardSourceRoot = null;
            var entry = CreateExternalEntry(
                SelectedCardKindOption.Value,
                selected);
            Cards = new[] { new SceneResourceItemViewModel(entry) };
            SelectedCard = Cards[0];
            _cardsLoaded = true;
            CardSourceText = $"人物卡文件：{entry.FullPath}";
            StatusText = "已选择外部人物卡文件；可直接分析依赖。";
        }
        finally
        {
            IsBusy = false;
        }

        return Task.CompletedTask;
    }

    private async Task ResetCardSourceAsync()
    {
        IsBusy = true;
        try
        {
            _cardSourceRoot = null;
            _cardsLoaded = false;
            await LoadCardsAsync().ConfigureAwait(true);
            CardSourceText = "内置人物卡目录（自动发现）";
            StatusText = "人物卡来源已恢复为内置目录。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenCardSource()
    {
        var path = CardSourcePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _dialogs.OpenFolder(path);
    }

    private ManagedResourceEntry CreateExternalEntry(
        ManagedResourceKind kind,
        string path)
    {
        var root = kind switch
        {
            ManagedResourceKind.StudioScene =>
                _sceneSourceRoot ?? Path.GetDirectoryName(path)!,
            _ => _cardSourceRoot ?? Path.GetDirectoryName(path)!
        };
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, fullPath);
        var file = new FileInfo(fullPath);
        return new ManagedResourceEntry(
            $"custom:{_instance}:{kind}:{relative}",
            _instance,
            kind,
            Path.GetFileNameWithoutExtension(file.Name),
            fullPath,
            relative,
            Path.GetDirectoryName(relative) ?? string.Empty,
            file.Length,
            new DateTimeOffset(file.LastWriteTime));
    }

    private string DefaultSceneRoot()
    {
        var descriptor = _instances.Get(_instance);
        return descriptor.ContentPaths?.StudioScenes ??
               Path.Combine(
                   descriptor.RootPath,
                   "UserData",
                   "studio",
                   "scene");
    }

    private string DefaultCardRoot()
    {
        var descriptor = _instances.Get(_instance);
        return SelectedCardKindOption.Value switch
        {
            ManagedResourceKind.MaleCharacter =>
                descriptor.ContentPaths?.MaleCharacters ??
                Path.Combine(
                    descriptor.RootPath,
                    "UserData",
                    "chara",
                    "male"),
            _ => descriptor.ContentPaths?.FemaleCharacters ??
                 Path.Combine(
                     descriptor.RootPath,
                     "UserData",
                     "chara",
                     "female")
        };
    }

    private async Task AnalyzeSceneAsync()
    {
        var scene = SelectedScene?.Entry;
        if (scene is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"正在分析场景依赖：{scene.Name}";
            var analysis = await _modIndex.AnalyzeSceneAsync(
                    _instance,
                    scene.FullPath,
                    CancellationToken.None)
                .ConfigureAwait(true);
            Dependencies.Clear();
            foreach (var dependency in analysis.Dependencies)
            {
                Dependencies.Add(new SceneDependencyItemViewModel(dependency));
            }

            SelectedDependency = Dependencies.FirstOrDefault(item =>
                                     item.Dependency.State != DependencyState.Installed)
                                 ?? Dependencies.FirstOrDefault();
            var installed = analysis.Dependencies.Count(item =>
                item.State == DependencyState.Installed);
            var missing = analysis.Dependencies.Count(item =>
                item.State == DependencyState.Missing);
            var other = analysis.Dependencies.Count(item =>
                item.State == DependencyState.AvailableInOtherInstance);
            var conflicts = analysis.Dependencies.Count(item =>
                item.State == DependencyState.Conflict);
            SceneSummary =
                $"识别 {analysis.Dependencies.Count:N0} 个 GUID：已安装 {installed:N0}，" +
                $"缺失 {missing:N0}，另一实例可复制 {other:N0}，冲突 {conflicts:N0}。" +
                (analysis.UsedRuntimeLog ? " 已合并本次运行日志。" : string.Empty);
            StatusText = "场景依赖分析完成。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AnalyzeCardAsync()
    {
        var card = SelectedCard?.Entry;
        if (card is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"正在分析人物卡依赖：{card.Name}";
            var analysis = await _modIndex.AnalyzeCharacterCardAsync(
                    _instance,
                    card.Kind,
                    card.FullPath,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _cardAnalysis = analysis;
            ApplyCardDependencyFilter();
            SelectedCardDependency = CardDependencies.FirstOrDefault(item =>
                                         item.Dependency.State !=
                                         DependencyState.Installed)
                                     ?? CardDependencies.FirstOrDefault();
            var installed = analysis.Dependencies.Count(item =>
                item.State == DependencyState.Installed);
            var missing = analysis.Dependencies.Count(item =>
                item.State == DependencyState.Missing);
            var other = analysis.Dependencies.Count(item =>
                item.State == DependencyState.AvailableInOtherInstance);
            var conflicts = analysis.Dependencies.Count(item =>
                item.State == DependencyState.Conflict);
            var baseCount = analysis.Dependencies.Count(item =>
                item.IsLikelyBaseGame);
            CardSummary =
                $"识别 {analysis.Dependencies.Count:N0} 个部件/插件标识：已安装 {installed:N0}，" +
                $"缺失 {missing:N0}，另一实例可复制 {other:N0}，冲突 {conflicts:N0}。" +
                (baseCount > 0
                    ? $" 其中 {baseCount:N0} 个可能为基础游戏部件，已按筛选隐藏。"
                    : string.Empty) +
                (analysis.UsedRuntimeLog
                    ? " 已合并本次运行日志。"
                    : string.Empty);
            StatusText = "人物卡依赖分析完成。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyCardDependencyFilter()
    {
        CardDependencies.Clear();
        if (_cardAnalysis is null)
        {
            return;
        }

        foreach (var dependency in _cardAnalysis.Dependencies)
        {
            if (HideBaseCandidates && dependency.IsLikelyBaseGame)
            {
                continue;
            }

            CardDependencies.Add(new CardDependencyItemViewModel(dependency));
        }
    }

    private async Task CopyDependencyAsync()
    {
        var dependency = SelectedDependency?.Dependency;
        if (dependency is null)
        {
            return;
        }

        await ExecutePlanAsync(_modIndex.BuildCopyDependencyPlan(_instance, dependency))
            .ConfigureAwait(true);
        await ScanAsync().ConfigureAwait(true);
        await AnalyzeSceneAsync().ConfigureAwait(true);
    }

    private async Task CopyCardDependencyAsync()
    {
        var dependency = SelectedCardDependency?.Dependency;
        if (dependency is null)
        {
            return;
        }

        await ExecutePlanAsync(
                _modIndex.BuildCopyDependencyPlan(
                    _instance,
                    new SceneDependencyDescriptor(
                        dependency.Guid,
                        dependency.State,
                        dependency.InstalledPath,
                        dependency.OtherInstancePath,
                        dependency.Evidence,
                        dependency.SuggestedAction)))
            .ConfigureAwait(true);
        await ScanAsync().ConfigureAwait(true);
        await AnalyzeCardAsync().ConfigureAwait(true);
    }

    private async Task QuarantinePackageAsync()
    {
        var marked = _filteredPackages
            .Where(package => _markedPackagePaths.Contains(package.Path))
            .ToArray();
        var targets = marked.Length > 0
            ? marked
            : SelectedPackage?.Package is { } selected
                ? new[] { selected }
                : Array.Empty<ModPackageDescriptor>();
        if (targets.Length == 0)
        {
            return;
        }

        var plans = new List<OperationPlan>(targets.Length);
        var details = new List<string>(targets.Length);
        foreach (var package in targets)
        {
            plans.Add(_modIndex.BuildQuarantineConflictPlan(_instance, package));
            details.Add(
                $"• {package.FileName}（{package.Name ?? "未命名"}）" +
                $"{Environment.NewLine}  GUID：{package.Guid ?? "—"}；版本：{package.Version ?? "—"}" +
                $"{Environment.NewLine}  文件：{package.Path}");
        }

        var detail = string.Join(
                Environment.NewLine,
                details.Take(12)) +
            (details.Count > 12
                ? $"{Environment.NewLine}…另有 {details.Count - 12} 项"
                : string.Empty);
        if (!_dialogs.Confirm(
                "可恢复隔离 MOD",
                $"{detail}{Environment.NewLine}{Environment.NewLine}" +
                "操作会把所选包移入隔离区，不删除配置或数据，并支持回滚；不会覆盖现有目标。" +
                "是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var combined = CombineQuarantinePlans(
                plans,
                $"可恢复隔离 {targets.Length:N0} 个 MOD");
            var result = await _operations.ExecuteAsync(
                    combined,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = $"已隔离 {targets.Length:N0} 个 MOD；回滚 RunId：{result.RunId}";
        }
        finally
        {
            IsBusy = false;
        }

        _markedPackagePaths.Clear();
        _packagesDuplicatesOnly = false;
        await ScanAsync().ConfigureAwait(true);
    }

    private async Task MarkPackageGuidDuplicatesAsync()
    {
        var snapshot = _latestSnapshot;
        if (snapshot is null)
        {
            return;
        }

        var groups = await Task.Run(() => GuidVersionDedupe.FindDuplicateGroups(
                snapshot.Packages,
                item => item.Guid,
                item => item.Version,
                item => item.ModifiedAt,
                item => item.IsCorrupt,
                item => item.Path))
            .ConfigureAwait(true);

        _markedPackagePaths.Clear();
        foreach (var group in groups)
        {
            foreach (var removed in group.Removed)
            {
                _markedPackagePaths.Add(removed.Path);
            }
        }

        _packagesDuplicatesOnly = groups.Count > 0;
        await ApplyPackageFilterAsync(resetPage: true).ConfigureAwait(true);
        ClearPackageGuidDuplicatesCommand.RaiseCanExecuteChanged();
        QuarantinePackageCommand.RaiseCanExecuteChanged();
        StatusText = groups.Count == 0
            ? "没有发现 GUID 重复的 MOD，无需去重。"
            : $"按 GUID 去重：{groups.Count:N0} 组重复，已标记 " +
              $"{_markedPackagePaths.Count:N0} 个旧版本并保留最新版本。" +
              "可在列表勾选调整，然后点击“隔离所选 / 勾选项”批量隔离。";
    }

    private async Task ClearPackageGuidDuplicatesAsync()
    {
        _markedPackagePaths.Clear();
        _packagesDuplicatesOnly = false;
        await ApplyPackageFilterAsync(resetPage: true).ConfigureAwait(true);
        ClearPackageGuidDuplicatesCommand.RaiseCanExecuteChanged();
        QuarantinePackageCommand.RaiseCanExecuteChanged();
        StatusText = "已清除 GUID 去重标记，恢复完整 MOD 列表。";
    }

    private void UpdatePackageMark(string path, bool marked)
    {
        if (marked)
        {
            _markedPackagePaths.Add(path);
        }
        else
        {
            _markedPackagePaths.Remove(path);
        }

        QuarantinePackageCommand.RaiseCanExecuteChanged();
        ClearPackageGuidDuplicatesCommand.RaiseCanExecuteChanged();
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

    private async Task SearchMissingDependencyAsync()
    {
        var dependency = SelectedDependency?.Dependency;
        if (dependency is null ||
            dependency.State == DependencyState.Installed)
        {
            return;
        }

        await SearchGuidOnlineAsync(dependency.Guid).ConfigureAwait(true);
    }

    private void OpenDependencySearch()
    {
        var dependency = SelectedDependency?.Dependency;
        if (dependency is null ||
            dependency.State == DependencyState.Installed)
        {
            return;
        }

        OpenGuidSearch(dependency.Guid);
    }

    private async Task SearchCardDependencyAsync()
    {
        var dependency = SelectedCardDependency?.Dependency;
        if (dependency is null ||
            dependency.State == DependencyState.Installed)
        {
            return;
        }

        await SearchGuidOnlineAsync(dependency.Guid).ConfigureAwait(true);
    }

    private void OpenCardDependencySearch()
    {
        var dependency = SelectedCardDependency?.Dependency;
        if (dependency is null ||
            dependency.State == DependencyState.Installed)
        {
            return;
        }

        OpenGuidSearch(dependency.Guid);
    }

    private async Task SearchGuidOnlineAsync(string guid)
    {
        OnlineQuery = guid;
        SelectedTabIndex = OnlineSearchTabIndex;
        await SearchOnlineAsync().ConfigureAwait(true);
    }

    private void OpenGuidSearch(string guid)
    {
        var query = Uri.EscapeDataString(guid);
        _dialogs.OpenUrl(
            $"https://www.bing.com/search?q={query}");
    }

    private async Task SearchOnlineAsync()
    {
        IsBusy = true;
        try
        {
            StatusText = "正在查询内置官方 GitHub 白名单…";
            var results = await _officialSource.SearchAsync(
                    OnlineQuery,
                    CancellationToken.None)
                .ConfigureAwait(true);
            OnlineMods.Clear();
            foreach (var result in results)
            {
                OnlineMods.Add(new OnlineModItemViewModel(result));
            }

            SelectedOnlineMod = OnlineMods.FirstOrDefault();
            StatusText = results.Count == 0
                ? "官方白名单没有匹配项；缺失 Sideloader Modpack 请使用 KKManager 更新。"
                : $"找到 {results.Count:N0} 个白名单发布资产。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DownloadInstallAsync()
    {
        var candidate = SelectedOnlineMod?.Candidate;
        if (candidate is null)
        {
            return;
        }

        if (!_dialogs.Confirm(
                "下载并安装官方资产",
                $"来源：{candidate.Repository}{Environment.NewLine}" +
                $"版本：{candidate.Version}{Environment.NewLine}" +
                $"文件：{candidate.AssetName}{Environment.NewLine}{Environment.NewLine}" +
                "文件会先下载到隔离暂存区并校验 SHA-256；只提取 .zipmod 和 .dll，" +
                "安装不会覆盖现有文件。继续吗？"))
        {
            return;
        }

        IsBusy = true;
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
            var package = await _officialSource.DownloadAsync(
                    _instance,
                    candidate,
                    progress,
                    CancellationToken.None)
                .ConfigureAwait(true);
            var plan = _officialSource.BuildInstallPlan(_instance, package);
            await ExecutePlanCoreAsync(plan).ConfigureAwait(true);
            StatusText = $"官方资产已安装；SHA-256：{package.Sha256}";
        }
        finally
        {
            IsBusy = false;
        }

        await ScanAsync().ConfigureAwait(true);
    }

    private void OpenRelease()
    {
        if (SelectedOnlineMod is not null)
        {
            _dialogs.OpenUrl(SelectedOnlineMod.Candidate.WebUrl);
        }
    }

    private async Task LaunchKkManagerAsync()
    {
        IsBusy = true;
        try
        {
            await _tools.GetRequired("kkmanager").ExecuteAsync(
                    new ToolRequest(
                        "Launch",
                        _instance,
                        GameApplication.Studio,
                        new Dictionary<string, string>()),
                    null,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText =
                "KKManager 已启动；可用其官方更新流程补齐 Sideloader Modpack。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExecutePlanAsync(OperationPlan plan)
    {
        var detail = string.Join(
            Environment.NewLine,
            plan.Steps.Take(10).Select(step =>
                $"• {step.Description}{Environment.NewLine}  {step.SourcePath}" +
                (step.DestinationPath is null
                    ? string.Empty
                    : $"{Environment.NewLine}  → {step.DestinationPath}")));
        if (!_dialogs.Confirm(
                plan.Title,
                $"{detail}{Environment.NewLine}{Environment.NewLine}" +
                "此操作支持回滚且不会覆盖现有目标。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await ExecutePlanCoreAsync(plan).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExecutePlanCoreAsync(OperationPlan plan)
    {
        var result = await _operations.ExecuteAsync(
                plan,
                confirmed: true,
                CancellationToken.None)
            .ConfigureAwait(true);
        StatusText = $"操作完成；回滚 RunId：{result.RunId}";
    }

    private async Task PopulatePackagesAsync(ModIndexSnapshot? snapshot)
    {
        _latestSnapshot = snapshot;
        await ApplyPackageFilterAsync(resetPage: true).ConfigureAwait(true);
    }

    private async Task ApplyPackageFilterAsync(bool resetPage)
    {
        var snapshot = _latestSnapshot;
        if (snapshot is null)
        {
            _filteredPackages = Array.Empty<ModPackageDescriptor>();
            _conflictGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _packagePage = 0;
            Packages = Array.Empty<ModPackageItemViewModel>();
            SelectedPackage = null;
            PackageDisplayText = "尚未加载索引。";
            UpdatePackagePageCommands();
            return;
        }

        var query = PackageQuery.Trim();
        var duplicatesOnly = _packagesDuplicatesOnly;
        var result = await Task.Run(() =>
        {
            var conflicts = snapshot.Conflicts
                .Select(item => item.Guid)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var duplicateGuids = duplicatesOnly
                ? snapshot.Packages
                    .Where(item => !string.IsNullOrWhiteSpace(item.Guid))
                    .GroupBy(item => item.Guid!, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() > 1)
                    .Select(group => group.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filtered = snapshot.Packages
                .Where(item =>
                    query.Length == 0 ||
                    item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    (item.Guid?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (item.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    item.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Where(item => !duplicatesOnly ||
                               (!string.IsNullOrWhiteSpace(item.Guid) &&
                                duplicateGuids.Contains(item.Guid)))
                .OrderByDescending(item => item.IsCorrupt)
                .ThenByDescending(item =>
                    item.Guid is not null && conflicts.Contains(item.Guid))
                .ThenBy(item => item.FileName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            return (Packages: (IReadOnlyList<ModPackageDescriptor>)filtered,
                Conflicts: (IReadOnlySet<string>)conflicts);
        }).ConfigureAwait(true);

        _filteredPackages = result.Packages;
        _conflictGuids = result.Conflicts;
        if (resetPage)
        {
            _packagePage = 0;
        }

        SetPackagePage();
    }

    private void ChangePackagePage(int offset)
    {
        var pageCount = Math.Max(
            1,
            (int)Math.Ceiling(_filteredPackages.Count / (double)PackagePageSize));
        var nextPage = Math.Clamp(_packagePage + offset, 0, pageCount - 1);
        if (nextPage == _packagePage)
        {
            return;
        }

        _packagePage = nextPage;
        SetPackagePage();
    }

    private void SetPackagePage()
    {
        var previousPath = SelectedPackage?.Package.Path;
        Packages = _filteredPackages
            .Skip(_packagePage * PackagePageSize)
            .Take(PackagePageSize)
            .Select(package => new ModPackageItemViewModel(
                package,
                _conflictGuids,
                marked => UpdatePackageMark(package.Path, marked))
            {
                IsMarked = _markedPackagePaths.Contains(package.Path)
            })
            .ToArray();
        SelectedPackage = Packages.FirstOrDefault(item =>
                              item.Package.Path.Equals(
                                  previousPath,
                                  StringComparison.OrdinalIgnoreCase))
                          ?? Packages.FirstOrDefault(item => item.Status != "正常")
                          ?? Packages.FirstOrDefault();

        var pageCount = Math.Max(
            1,
            (int)Math.Ceiling(_filteredPackages.Count / (double)PackagePageSize));
        PackageDisplayText = _filteredPackages.Count == 0
            ? "没有匹配项。"
            : $"匹配 {_filteredPackages.Count:N0} 项；第 {_packagePage + 1:N0}/{pageCount:N0} 页，" +
              $"本页 {Packages.Count:N0} 项。";
        UpdatePackagePageCommands();
    }

    private void UpdatePackagePageCommands()
    {
        PreviousPackagePageCommand.RaiseCanExecuteChanged();
        NextPackagePageCommand.RaiseCanExecuteChanged();
    }

    private void UpdateCommands()
    {
        ScanCommand.RaiseCanExecuteChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        AnalyzeSceneCommand.RaiseCanExecuteChanged();
        AnalyzeCardCommand.RaiseCanExecuteChanged();
        CopyDependencyCommand.RaiseCanExecuteChanged();
        CopyCardDependencyCommand.RaiseCanExecuteChanged();
        SearchCardDependencyCommand.RaiseCanExecuteChanged();
        OpenCardDependencySearchCommand.RaiseCanExecuteChanged();
        QuarantinePackageCommand.RaiseCanExecuteChanged();
        OnlineSearchCommand.RaiseCanExecuteChanged();
        DownloadInstallCommand.RaiseCanExecuteChanged();
        LaunchKkManagerCommand.RaiseCanExecuteChanged();
        FilterPackagesCommand.RaiseCanExecuteChanged();
        MarkPackageGuidDuplicatesCommand.RaiseCanExecuteChanged();
        ClearPackageGuidDuplicatesCommand.RaiseCanExecuteChanged();
        SelectAnalysisFolderCommand.RaiseCanExecuteChanged();
        ResetAnalysisFolderCommand.RaiseCanExecuteChanged();
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        SelectSceneFolderCommand.RaiseCanExecuteChanged();
        SelectSceneFileCommand.RaiseCanExecuteChanged();
        ResetSceneSourceCommand.RaiseCanExecuteChanged();
        OpenSceneSourceCommand.RaiseCanExecuteChanged();
        SelectCardFolderCommand.RaiseCanExecuteChanged();
        SelectCardFileCommand.RaiseCanExecuteChanged();
        ResetCardSourceCommand.RaiseCanExecuteChanged();
        OpenCardSourceCommand.RaiseCanExecuteChanged();
        UpdatePackagePageCommands();
    }

    private void OnError(Exception exception)
    {
        StatusText = "MOD 与依赖操作失败。";
        _dialogs.ShowError("MOD 与依赖", exception.Message);
    }

    public void Dispose()
    {
        _isActive = false;
        _instanceSubscription.Dispose();
    }
}
