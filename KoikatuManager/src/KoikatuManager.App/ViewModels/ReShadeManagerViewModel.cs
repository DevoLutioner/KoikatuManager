using KoikatuManager.App.Services;
using KoikatuManager.Core;
using System.IO;
using System.Windows.Media.Imaging;

namespace KoikatuManager.App.ViewModels;

public sealed class ReShadePresetItemViewModel(ReShadePresetDescriptor preset)
{
    public ReShadePresetDescriptor Preset { get; } = preset;
    public string Name => Preset.Name;
    public string State => Preset.IsActive ? "当前使用" : "可用";
    public string Techniques => Preset.Techniques.Count.ToString("N0");
    public string Missing => Preset.MissingEffectFiles.Count == 0
        ? "完整"
        : $"缺 {Preset.MissingEffectFiles.Count}";
    public string Modified => Preset.ModifiedAt.ToString("yyyy-MM-dd HH:mm");
    public string Path => Preset.Path;
    public string TechniqueText => Preset.Techniques.Count == 0
        ? "没有启用效果"
        : string.Join(" · ", Preset.Techniques);
    public string MissingText => Preset.MissingEffectFiles.Count == 0
        ? "没有发现缺失的 .fx 文件"
        : string.Join(" · ", Preset.MissingEffectFiles);
}

public sealed class ReShadeScreenshotItemViewModel(
    ReShadeScreenshotDescriptor screenshot)
{
    public ReShadeScreenshotDescriptor Screenshot { get; } = screenshot;
    public string FileName => Screenshot.FileName;
    public string Kind => Screenshot.Kind;
    public string Modified => Screenshot.ModifiedAt.ToString("yyyy-MM-dd HH:mm:ss");
    public string Size => FormatBytes(Screenshot.SizeBytes);
    public string PairState => Screenshot.PairedPath is null ? "无配对" : "Before/After 已配对";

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

public sealed class ReShadeFindingItemViewModel(ReShadeFinding finding)
{
    public ReShadeFinding Finding { get; } = finding;
    public string Severity => Finding.Severity switch
    {
        ReShadeFindingSeverity.Critical => "致命",
        ReShadeFindingSeverity.Warning => "警告",
        _ => "建议"
    };
    public string Title => Finding.Title;
    public string Detail => Finding.Detail;
    public string Action => Finding.SuggestedAction;
}

public sealed class ReShadeAddonItemViewModel(ReShadeAddonDescriptor addon)
{
    public ReShadeAddonDescriptor Addon { get; } = addon;
    public string Name => Addon.Name;
    public string State => Addon.Status;
    public string Version => Addon.Version ?? "未知";
    public string ApiVersion => Addon.ApiVersion?.ToString() ?? "未知";
    public string FileName => Addon.FileName;
    public string Size => FormatBytes(Addon.SizeBytes);
    public string Modified => Addon.ModifiedAt.ToString("yyyy-MM-dd HH:mm");
    public string Sha256Short => Addon.Sha256.Length > 16
        ? Addon.Sha256[..16] + "…"
        : Addon.Sha256;
    public string Detail =>
        $"文件：{Addon.Path}{Environment.NewLine}" +
        $"来源：{Addon.Source}{Environment.NewLine}" +
        $"SHA-256：{Addon.Sha256}";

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

public sealed class ReShadeAiHistoryItemViewModel(
    ReShadeAiAnalysisResult result)
{
    public ReShadeAiAnalysisResult Result { get; } = result;
    public string Display =>
        $"{Result.CompletedAt:MM-dd HH:mm} · " +
        $"{Result.SubjectName ?? "ReShade 分析"} · " +
        $"{(Result.AnalysisMode == "SingleScreenshot" ? "单图" : "对比")}";
}

public sealed class ReShadeManagerViewModel : ObservableObject, IDisposable
{
    private readonly IReShadeService _reshade;
    private readonly IReShadeAiAnalysisService _reshadeAi;
    private readonly IAiAnalysisHistoryStore _aiHistoryStore;
    private readonly IOperationService _operations;
    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private GameInstanceId _instance;
    private ReShadeCatalogSnapshot? _snapshot;
    private IReadOnlyList<ReShadePresetItemViewModel> _presets =
        Array.Empty<ReShadePresetItemViewModel>();
    private IReadOnlyList<ReShadeScreenshotItemViewModel> _screenshots =
        Array.Empty<ReShadeScreenshotItemViewModel>();
    private IReadOnlyList<ReShadeFindingItemViewModel> _findings =
        Array.Empty<ReShadeFindingItemViewModel>();
    private IReadOnlyList<ReShadeAddonItemViewModel> _addons =
        Array.Empty<ReShadeAddonItemViewModel>();
    private ReShadePresetItemViewModel? _selectedPreset;
    private ReShadeScreenshotItemViewModel? _selectedScreenshot;
    private ReShadeAddonItemViewModel? _selectedAddon;
    private ReShadeAiAnalysisResult? _lastAiAnalysis;
    private IReadOnlyList<ReShadeAiHistoryItemViewModel> _aiHistory =
        Array.Empty<ReShadeAiHistoryItemViewModel>();
    private ReShadeAiHistoryItemViewModel? _selectedAiHistory;
    private bool _aiHistoryLoaded;
    private bool _isHistoryLoading;
    private bool _isBusy;
    private bool _isActive;
    private string _statusText = "ReShade 页面尚未加载。";
    private BitmapSource? _presetAfterPreview;
    private BitmapSource? _presetBeforePreview;
    private BitmapSource? _screenshotPreview;
    private BitmapSource? _screenshotPairPreview;

    public ReShadeManagerViewModel(
        IReShadeService reshade,
        IReShadeAiAnalysisService reshadeAi,
        IAiAnalysisHistoryStore aiHistoryStore,
        IOperationService operations,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _reshade = reshade;
        _reshadeAi = reshadeAi;
        _aiHistoryStore = aiHistoryStore;
        _operations = operations;
        _instances = instances;
        _events = events;
        _dialogs = dialogs;
        _instance = initialInstance;
        RefreshCommand = new AsyncRelayCommand(
            RefreshAsync,
            () => !IsBusy,
            OnError);
        ActivatePresetCommand = new AsyncRelayCommand(
            ActivatePresetAsync,
            () => !IsBusy &&
                  SelectedPreset is not null &&
                  !SelectedPreset.Preset.IsActive,
            OnError);
        MakePortableCommand = new AsyncRelayCommand(
            MakePortableAsync,
            () => !IsBusy && Snapshot?.ConfigurationPath is not null,
            OnError);
        EnableSafeEffectLoadingCommand = new AsyncRelayCommand(
            () => SetEffectLoadingModeAsync(loadOnlyEnabledEffects: true),
            () => !IsBusy &&
                  Snapshot?.ConfigurationPath is not null &&
                  Snapshot.Configuration?.SkipLoadingDisabledEffects == false,
            OnError);
        EnableFullEffectLoadingCommand = new AsyncRelayCommand(
            () => SetEffectLoadingModeAsync(loadOnlyEnabledEffects: false),
            () => !IsBusy &&
                  Snapshot?.ConfigurationPath is not null &&
                  Snapshot.Configuration?.SkipLoadingDisabledEffects == true,
            OnError);
        CopyToOtherInstanceCommand = new AsyncRelayCommand(
            CopyToOtherInstanceAsync,
            () => !IsBusy &&
                  SelectedPreset is not null &&
                  GetOtherInstance() is { IsAvailable: true },
            OnError);
        OpenPresetFolderCommand = new RelayCommand(
            OpenPresetFolder,
            () => SelectedPreset is not null);
        OpenScreenshotFolderCommand = new RelayCommand(
            OpenScreenshotFolder,
            () => Snapshot?.ScreenshotRoot is not null);
        SelectAnalysisFolderCommand = new AsyncRelayCommand(
            SelectAnalysisFolderAsync,
            () => !IsBusy,
            OnError);
        ResetAnalysisFolderCommand = new AsyncRelayCommand(
            ResetAnalysisFolderAsync,
            () => !IsBusy,
            OnError);
        SelectScreenshotFolderCommand = new AsyncRelayCommand(
            SelectScreenshotFolderAsync,
            () => !IsBusy,
            OnError);
        ResetScreenshotFolderCommand = new AsyncRelayCommand(
            ResetScreenshotFolderAsync,
            () => !IsBusy,
            OnError);
        OpenAnalysisFolderCommand = new RelayCommand(
            () => _dialogs.OpenFolder(AnalysisPath),
            () => Directory.Exists(AnalysisPath));
        AnalyzeWithCodexCommand = new AsyncRelayCommand(
            AnalyzeWithCodexAsync,
            CanAnalyzeWithCodex,
            OnError);
        AnalyzeSelectedScreenshotCommand = new AsyncRelayCommand(
            AnalyzeSelectedScreenshotAsync,
            CanAnalyzeSelectedScreenshot,
            OnError);
        OpenAiReportCommand = new RelayCommand(
            OpenAiReport,
            () => LastAiAnalysis is not null);
        RefreshAiHistoryCommand = new AsyncRelayCommand(
            () => LoadAiHistoryAsync(force: true),
            () => !_isHistoryLoading,
            OnError);
        QuarantineAddonCommand = new AsyncRelayCommand(
            QuarantineAddonAsync,
            () => !IsBusy && SelectedAddon is not null,
            OnError);
        OpenAddonFolderCommand = new RelayCommand(
            OpenAddonFolder,
            () => SelectedAddon is not null);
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

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ActivatePresetCommand { get; }
    public AsyncRelayCommand MakePortableCommand { get; }
    public AsyncRelayCommand EnableSafeEffectLoadingCommand { get; }
    public AsyncRelayCommand EnableFullEffectLoadingCommand { get; }
    public AsyncRelayCommand CopyToOtherInstanceCommand { get; }
    public RelayCommand OpenPresetFolderCommand { get; }
    public RelayCommand OpenScreenshotFolderCommand { get; }
    public AsyncRelayCommand SelectAnalysisFolderCommand { get; }
    public AsyncRelayCommand ResetAnalysisFolderCommand { get; }
    public AsyncRelayCommand SelectScreenshotFolderCommand { get; }
    public AsyncRelayCommand ResetScreenshotFolderCommand { get; }
    public RelayCommand OpenAnalysisFolderCommand { get; }
    public AsyncRelayCommand AnalyzeWithCodexCommand { get; }
    public AsyncRelayCommand AnalyzeSelectedScreenshotCommand { get; }
    public RelayCommand OpenAiReportCommand { get; }
    public AsyncRelayCommand RefreshAiHistoryCommand { get; }
    public AsyncRelayCommand QuarantineAddonCommand { get; }
    public RelayCommand OpenAddonFolderCommand { get; }
    public string AnalysisPath =>
        _instances.Get(_instance).ContentPaths?.ReShade ??
        _instances.Get(_instance).RootPath;
    public string ScreenshotAnalysisPath =>
        _instances.Get(_instance).ContentPaths?.ReShadeScreenshots ??
        Path.Combine(_instances.Get(_instance).RootPath, "ReShade", "Screenshots");

    public ReShadeCatalogSnapshot? Snapshot
    {
        get => _snapshot;
        private set
        {
            if (SetProperty(ref _snapshot, value))
            {
                OnPropertyChanged(nameof(InstallationTitle));
                OnPropertyChanged(nameof(InstallationDetail));
                OnPropertyChanged(nameof(ActivePresetTitle));
                OnPropertyChanged(nameof(PortableState));
                OnPropertyChanged(nameof(ConfigurationText));
                OnPropertyChanged(nameof(EffectLoadingModeTitle));
                OnPropertyChanged(nameof(EffectLoadingModeDetail));
            }
        }
    }

    public IReadOnlyList<ReShadePresetItemViewModel> Presets
    {
        get => _presets;
        private set => SetProperty(ref _presets, value);
    }

    public IReadOnlyList<ReShadeScreenshotItemViewModel> Screenshots
    {
        get => _screenshots;
        private set => SetProperty(ref _screenshots, value);
    }

    public IReadOnlyList<ReShadeFindingItemViewModel> Findings
    {
        get => _findings;
        private set => SetProperty(ref _findings, value);
    }

    public IReadOnlyList<ReShadeAddonItemViewModel> Addons
    {
        get => _addons;
        private set => SetProperty(ref _addons, value);
    }

    public ReShadePresetItemViewModel? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetProperty(ref _selectedPreset, value))
            {
                PresetAfterPreview = LoadPreview(value?.Preset.AfterPreviewPath);
                PresetBeforePreview = LoadPreview(value?.Preset.BeforePreviewPath);
                ActivatePresetCommand.RaiseCanExecuteChanged();
                CopyToOtherInstanceCommand.RaiseCanExecuteChanged();
                OpenPresetFolderCommand.RaiseCanExecuteChanged();
                AnalyzeWithCodexCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ReShadeScreenshotItemViewModel? SelectedScreenshot
    {
        get => _selectedScreenshot;
        set
        {
            if (SetProperty(ref _selectedScreenshot, value))
            {
                ScreenshotPreview = LoadPreview(value?.Screenshot.Path);
                ScreenshotPairPreview = LoadPreview(value?.Screenshot.PairedPath);
                AnalyzeSelectedScreenshotCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ReShadeAddonItemViewModel? SelectedAddon
    {
        get => _selectedAddon;
        set
        {
            if (SetProperty(ref _selectedAddon, value))
            {
                QuarantineAddonCommand.RaiseCanExecuteChanged();
                OpenAddonFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ReShadeAiAnalysisResult? LastAiAnalysis
    {
        get => _lastAiAnalysis;
        private set
        {
            if (SetProperty(ref _lastAiAnalysis, value))
            {
                OnPropertyChanged(nameof(AiSummary));
                OnPropertyChanged(nameof(AiScoresText));
                OnPropertyChanged(nameof(AiDisclaimer));
                OnPropertyChanged(nameof(AiDifferences));
                OnPropertyChanged(nameof(AiIssues));
                OnPropertyChanged(nameof(AiRecommendations));
                OnPropertyChanged(nameof(AiPluginAdvice));
                OpenAiReportCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<ReShadeAiHistoryItemViewModel> AiHistory
    {
        get => _aiHistory;
        private set => SetProperty(ref _aiHistory, value);
    }

    public ReShadeAiHistoryItemViewModel? SelectedAiHistory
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

    public string InstallationTitle => Snapshot?.IsInstalled == true
        ? "ReShade 已识别"
        : "未检测到 ReShade";
    public string InstallationDetail => Snapshot is null
        ? "等待检查。"
        : $"加载器：{Snapshot.LoaderPath ?? "未找到"}" +
          Environment.NewLine +
          $"配置：{Snapshot.ConfigurationPath ?? "未找到"}";
    public string ActivePresetTitle => Snapshot?.ActivePresetPath is null
        ? "没有有效的当前预设"
        : Path.GetFileNameWithoutExtension(Snapshot.ActivePresetPath);
    public string PortableState => Snapshot is null
        ? "路径状态未知"
        : Snapshot.Findings.Any(item =>
            item.Id.Contains("absolute", StringComparison.OrdinalIgnoreCase))
            ? "发现绝对路径，建议便携化"
            : "当前路径可随整合包迁移";
    public string CodexAvailabilityText => _reshadeAi.GetAvailability().Status;

    public void RefreshAiAvailability()
    {
        OnPropertyChanged(nameof(CodexAvailabilityText));
        AnalyzeWithCodexCommand.RaiseCanExecuteChanged();
        AnalyzeSelectedScreenshotCommand.RaiseCanExecuteChanged();
    }
    public string EffectLoadingModeTitle =>
        Snapshot?.Configuration?.SkipLoadingDisabledEffects == true
            ? "安全启动：只预加载当前预设效果"
            : "完整加载：启动时编译全部效果";
    public string EffectLoadingModeDetail
    {
        get
        {
            var config = Snapshot?.Configuration;
            if (config is null)
            {
                return "尚未读取 ReShade 配置。";
            }
            return config.SkipLoadingDisabledEffects
                ? $"当前预设的 {config.ActiveTechniqueCount:N0} 个活动效果会正常加载；未启用效果不会在启动阶段编译，之后仍可在 ReShade 内按“Force load all effects”临时加载。"
                : "效果目录中的已启用和未启用效果都会在启动阶段编译。效果库很大时，这会增加线程、显存和启动卡顿压力。";
        }
    }
    public string ConfigurationText
    {
        get
        {
            var config = Snapshot?.Configuration;
            if (config is null)
            {
                return "尚未读取 ReShade 配置。";
            }
            return
                $"加载器版本：{config.LoaderVersion ?? "未知"}{Environment.NewLine}" +
                $"性能模式：{ToState(config.PerformanceMode)}　活动效果：{config.ActiveTechniqueCount:N0}{Environment.NewLine}" +
                $"启动效果策略：{(config.SkipLoadingDisabledEffects ? "只预加载当前预设" : "加载全部效果")}{Environment.NewLine}" +
                $"Before 截图：{ToState(config.SaveBeforeShot)}　保存预设：{ToState(config.SavePresetFile)}　叠加层截图：{ToState(config.SaveOverlayShot)}{Environment.NewLine}" +
                $"深度反转：{ToState(config.DepthReversed)}　深度上下翻转：{ToState(config.DepthUpsideDown)}{Environment.NewLine}" +
                $"预处理定义：{(config.PreprocessorDefinitions.Count == 0 ? "无" : string.Join(" · ", config.PreprocessorDefinitions))}";
        }
    }
    public string AiSummary => LastAiAnalysis?.Document.Summary ??
                               "选择带 Before/After 配对图的预设后，可让 Codex 分析画面差异与配置方向。";
    public string AiScoresText
    {
        get
        {
            var scores = LastAiAnalysis?.Document.Scores;
            return scores is null
                ? "尚无评分"
                : $"曝光 {scores.Exposure}　对比 {scores.Contrast}　色彩平衡 {scores.ColorBalance}　" +
                  $"肤色 {scores.SkinTone}　锐度 {scores.Sharpness}　氛围 {scores.Mood}";
        }
    }
    public string AiDisclaimer => LastAiAnalysis?.Document.Disclaimer ??
                                  "AI 结果仅作为调参建议，不会直接改写 ReShade 或游戏文件。";
    public IReadOnlyList<ReShadeAiVisualDifference> AiDifferences =>
        LastAiAnalysis?.Document.VisualDifferences ??
        Array.Empty<ReShadeAiVisualDifference>();
    public IReadOnlyList<ReShadeAiIssue> AiIssues =>
        LastAiAnalysis?.Document.Issues ??
        Array.Empty<ReShadeAiIssue>();
    public IReadOnlyList<ReShadeAiRecommendation> AiRecommendations =>
        LastAiAnalysis?.Document.Recommendations ??
        Array.Empty<ReShadeAiRecommendation>();
    public IReadOnlyList<ReShadeAiPluginAdvice> AiPluginAdvice =>
        LastAiAnalysis?.Document.PluginAdvice ??
        Array.Empty<ReShadeAiPluginAdvice>();
    public BitmapSource? PresetAfterPreview
    {
        get => _presetAfterPreview;
        private set => SetProperty(ref _presetAfterPreview, value);
    }

    public BitmapSource? PresetBeforePreview
    {
        get => _presetBeforePreview;
        private set => SetProperty(ref _presetBeforePreview, value);
    }

    public BitmapSource? ScreenshotPreview
    {
        get => _screenshotPreview;
        private set => SetProperty(ref _screenshotPreview, value);
    }

    public BitmapSource? ScreenshotPairPreview
    {
        get => _screenshotPairPreview;
        private set => SetProperty(ref _screenshotPairPreview, value);
    }

    public void Activate()
    {
        _isActive = true;
        _ = LoadAiHistoryAsync();
        if (Snapshot is null)
        {
            _ = RefreshAsync();
        }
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
            var snapshot = await _reshade.InspectAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            Snapshot = snapshot;
            Presets = snapshot.Presets
                .Select(item => new ReShadePresetItemViewModel(item))
                .ToArray();
            Screenshots = snapshot.Screenshots
                .Select(item => new ReShadeScreenshotItemViewModel(item))
                .ToArray();
            Findings = snapshot.Findings
                .Select(item => new ReShadeFindingItemViewModel(item))
                .ToArray();
            Addons = (snapshot.Addons ?? Array.Empty<ReShadeAddonDescriptor>())
                .Select(item => new ReShadeAddonItemViewModel(item))
                .ToArray();
            SelectedPreset = Presets.FirstOrDefault(item => item.Preset.IsActive)
                             ?? Presets.FirstOrDefault();
            SelectedScreenshot = Screenshots.FirstOrDefault();
            SelectedAddon = Addons.FirstOrDefault();
            StatusText = snapshot.IsInstalled
                ? $"读取完成：{snapshot.Presets.Count:N0} 个预设、" +
                  $"{snapshot.Screenshots.Count:N0} 张截图、" +
                  $"{Addons.Count:N0} 个 Add-on、" +
                  $"{snapshot.Findings.Count:N0} 条建议。"
                : "当前实例没有检测到 ReShade。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ActivatePresetAsync()
    {
        var preset = SelectedPreset?.Preset;
        if (preset is null)
        {
            return;
        }
        var missing = preset.MissingEffectFiles.Count == 0
            ? "没有发现缺失效果。"
            : $"缺失效果：{string.Join(", ", preset.MissingEffectFiles.Take(10))}";
        if (!_dialogs.Confirm(
                "启用 ReShade 预设",
                $"预设：{preset.Name}{Environment.NewLine}" +
                $"效果数：{preset.Techniques.Count:N0}{Environment.NewLine}" +
                $"{missing}{Environment.NewLine}{Environment.NewLine}" +
                "将只修改 ReShade.ini 的 PresetPath，操作可回滚。游戏运行时不允许修改。是否继续？"))
        {
            return;
        }
        await ExecutePlanAsync(
                _reshade.BuildActivatePresetPlan(_instance, preset))
            .ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task MakePortableAsync()
    {
        if (Snapshot is null)
        {
            return;
        }
        var plan = _reshade.BuildPortablePathPlan(_instance, Snapshot);
        if (!_dialogs.Confirm(
                plan.Title,
                "将把当前预设与截图目录改写为相对游戏根目录的路径。" +
                "不会移动已有截图；如果原截图目录在游戏之外，会为以后截图建立新的游戏内目录。" +
                Environment.NewLine + Environment.NewLine +
                "操作前备份 ReShade.ini，是否继续？"))
        {
            return;
        }
        await ExecutePlanAsync(plan).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task SetEffectLoadingModeAsync(bool loadOnlyEnabledEffects)
    {
        if (Snapshot is null)
        {
            return;
        }

        var plan = _reshade.BuildEffectLoadingModePlan(
            _instance,
            Snapshot,
            loadOnlyEnabledEffects);
        var detail = loadOnlyEnabledEffects
            ? "下次启动时只预加载当前预设已启用的效果。未加载的效果不会丢失，之后仍可在 ReShade 内按“Force load all effects”临时加载。"
            : "下次启动时会编译效果目录中的全部效果。大型效果库可能再次造成明显卡顿、线程和显存峰值。";
        if (!_dialogs.Confirm(
                plan.Title,
                detail + Environment.NewLine + Environment.NewLine +
                "将备份并修改 ReShade.ini；需要在游戏关闭时执行。是否继续？"))
        {
            return;
        }

        await ExecutePlanAsync(plan).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task CopyToOtherInstanceAsync()
    {
        var preset = SelectedPreset?.Preset;
        if (preset is null)
        {
            return;
        }
        var destination = GetOtherInstance()?.Id ??
                          throw new InvalidOperationException(
                              "没有配置其他可用游戏实例。");
        var plan = _reshade.BuildCopyPresetPlan(preset, destination);
        if (!_dialogs.Confirm(
                plan.Title,
                $"将复制到：{plan.Steps[0].DestinationPath}" +
                Environment.NewLine +
                "不会覆盖同名文件；复制后需要切换实例并手动启用。是否继续？"))
        {
            return;
        }
        await ExecutePlanAsync(plan).ConfigureAwait(true);
    }

    private async Task ExecutePlanAsync(OperationPlan plan)
    {
        IsBusy = true;
        try
        {
            var result = await _operations.ExecuteAsync(
                    plan,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = $"操作完成；RunId：{result.RunId}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanAnalyzeWithCodex()
    {
        var preset = SelectedPreset?.Preset;
        return !IsBusy &&
               Snapshot is not null &&
               preset is not null &&
               !string.IsNullOrWhiteSpace(preset.BeforePreviewPath) &&
               File.Exists(preset.BeforePreviewPath) &&
               !string.IsNullOrWhiteSpace(preset.AfterPreviewPath) &&
               File.Exists(preset.AfterPreviewPath) &&
               _reshadeAi.GetAvailability().IsAvailable;
    }

    private async Task AnalyzeWithCodexAsync()
    {
        var snapshot = Snapshot;
        var preset = SelectedPreset?.Preset;
        if (snapshot is null || preset is null)
        {
            return;
        }

        var preview = _reshadeAi.BuildPreview(snapshot, preset);
        var message =
            "即将把以下内容发送给当前 AI 后端（Codex / DeepSeek）进行一次图片分析：" +
            Environment.NewLine + Environment.NewLine +
            $"Before：{preview.BeforeImagePath}{Environment.NewLine}" +
            $"After：{preview.AfterImagePath}{Environment.NewLine}" +
            $"脱敏配置项：{preview.ConfigurationItemCount:N0} 条{Environment.NewLine}" +
            $"Add-on 状态：{preview.AddonCount:N0} 个{Environment.NewLine}{Environment.NewLine}" +
            "不会发送角色卡、场景文件、游戏日志或游戏绝对路径；Codex 以临时会话和只读沙箱运行，" +
            "只返回建议，不会修改任何游戏文件。是否继续？";
        if (!_dialogs.Confirm("AI ReShade 图片分析", message))
        {
            return;
        }

        IsBusy = true;
        StatusText = "AI 正在比较 Before/After 图片并分析脱敏配置，通常需要 1–3 分钟…";
        try
        {
            LastAiAnalysis = await _reshadeAi.AnalyzeAsync(
                    snapshot,
                    preset,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await LoadAiHistoryAsync(
                    LastAiAnalysis.AnalysisId,
                    force: true)
                .ConfigureAwait(true);
            StatusText =
                $"AI 分析完成：{LastAiAnalysis.Document.Issues.Count:N0} 个问题、" +
                $"{LastAiAnalysis.Document.Recommendations.Count:N0} 条建议；报告已保存。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanAnalyzeSelectedScreenshot()
    {
        var screenshot = SelectedScreenshot?.Screenshot;
        return !IsBusy &&
               Snapshot is not null &&
               screenshot is not null &&
               File.Exists(screenshot.Path) &&
               _reshadeAi.GetAvailability().IsAvailable;
    }

    private async Task AnalyzeSelectedScreenshotAsync()
    {
        var snapshot = Snapshot;
        var screenshot = SelectedScreenshot?.Screenshot;
        if (snapshot is null || screenshot is null)
        {
            return;
        }

        var preview = _reshadeAi.BuildScreenshotPreview(
            snapshot,
            screenshot);
        var sourceDescription = preview.TransmittedFilePaths.Count == 1
            ? $"单张截图：{preview.TransmittedFilePaths[0]}"
            : $"Before：{preview.BeforeImagePath}{Environment.NewLine}" +
              $"After：{preview.AfterImagePath}";
        var message =
            "即将把当前所选截图发送给当前 AI 后端（Codex / DeepSeek）进行主动画面分析：" +
            Environment.NewLine + Environment.NewLine +
            sourceDescription + Environment.NewLine +
            $"脱敏配置项：{preview.ConfigurationItemCount:N0} 条{Environment.NewLine}" +
            $"Add-on 状态：{preview.AddonCount:N0} 个{Environment.NewLine}{Environment.NewLine}" +
            "单图模式只分析当前可见的曝光、色彩、肤色、锐度、噪点、光晕、景深和构图，" +
            "不会伪造 Before/After 差异。不会发送角色卡、场景文件、游戏日志或游戏绝对路径；" +
            "Codex 只返回建议，不修改任何游戏文件。是否继续？";
        if (!_dialogs.Confirm("Codex 主动截图分析", message))
        {
            return;
        }

        IsBusy = true;
        StatusText = preview.TransmittedFilePaths.Count == 1
            ? "AI 正在分析所选单张截图，通常需要 1–3 分钟…"
            : "AI 正在分析所选截图对照，通常需要 1–3 分钟…";
        try
        {
            LastAiAnalysis = await _reshadeAi.AnalyzeScreenshotAsync(
                    snapshot,
                    screenshot,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await LoadAiHistoryAsync(
                    LastAiAnalysis.AnalysisId,
                    force: true)
                .ConfigureAwait(true);
            StatusText =
                $"截图分析完成：{LastAiAnalysis.Document.Issues.Count:N0} 个问题、" +
                $"{LastAiAnalysis.Document.Recommendations.Count:N0} 条建议；报告已保存。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task QuarantineAddonAsync()
    {
        var addon = SelectedAddon?.Addon;
        if (addon is null)
        {
            return;
        }
        var plan = _reshade.BuildQuarantineAddonPlan(_instance, addon);
        if (!_dialogs.Confirm(
                plan.Title,
                $"Add-on：{addon.Name}{Environment.NewLine}" +
                $"状态：{addon.Status}{Environment.NewLine}" +
                $"文件：{addon.Path}{Environment.NewLine}{Environment.NewLine}" +
                "将关闭条件设为“游戏必须退出”，文件会移动到统一隔离区并生成备份哈希。" +
                "不会删除配置，可在“备份与回滚”恢复。是否继续？"))
        {
            return;
        }

        await ExecutePlanAsync(plan).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private void OpenAiReport()
    {
        if (LastAiAnalysis is not null)
        {
            _dialogs.OpenFolder(LastAiAnalysis.ReportPath);
        }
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
            var results = await _aiHistoryStore.LoadReShadeHistoryAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            AiHistory = results
                .Select(item => new ReShadeAiHistoryItemViewModel(item))
                .ToArray();
            _aiHistoryLoaded = true;
            SelectedAiHistory = !string.IsNullOrWhiteSpace(selectAnalysisId)
                ? AiHistory.FirstOrDefault(item =>
                    item.Result.AnalysisId.Equals(
                        selectAnalysisId,
                        StringComparison.Ordinal))
                : AiHistory.FirstOrDefault();
            if (SelectedAiHistory is null)
            {
                LastAiAnalysis = null;
            }
        }
        finally
        {
            _isHistoryLoading = false;
            RefreshAiHistoryCommand.RaiseCanExecuteChanged();
        }
    }

    private void OpenAddonFolder()
    {
        if (SelectedAddon is not null)
        {
            _dialogs.OpenFolder(SelectedAddon.Addon.Path);
        }
    }

    private void OpenPresetFolder()
    {
        if (SelectedPreset is not null)
        {
            _dialogs.OpenFolder(SelectedPreset.Preset.Path);
        }
    }

    private void OpenScreenshotFolder()
    {
        if (!string.IsNullOrWhiteSpace(Snapshot?.ScreenshotRoot))
        {
            _dialogs.OpenFolder(Snapshot.ScreenshotRoot);
        }
    }

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        OnPropertyChanged(nameof(AnalysisPath));
        OnPropertyChanged(nameof(ScreenshotAnalysisPath));
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        Snapshot = null;
        Presets = Array.Empty<ReShadePresetItemViewModel>();
        Screenshots = Array.Empty<ReShadeScreenshotItemViewModel>();
        Findings = Array.Empty<ReShadeFindingItemViewModel>();
        Addons = Array.Empty<ReShadeAddonItemViewModel>();
        SelectedPreset = null;
        SelectedScreenshot = null;
        SelectedAddon = null;
        LastAiAnalysis = null;
        AiHistory = Array.Empty<ReShadeAiHistoryItemViewModel>();
        SelectedAiHistory = null;
        _aiHistoryLoaded = false;
        StatusText = "实例已切换。";
        if (_isActive)
        {
            await RefreshAsync().ConfigureAwait(true);
            await LoadAiHistoryAsync(force: true).ConfigureAwait(true);
        }
    }

    private async Task SelectAnalysisFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择 ReShade 分析目录（包含 ReShade.ini 或预设）",
            AnalysisPath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        await SavePathAsync(
                InstanceContentPathKind.ReShade,
                selected,
                "ReShade 分析目录已更新。")
            .ConfigureAwait(true);
    }

    private Task ResetAnalysisFolderAsync() =>
        SavePathAsync(
            InstanceContentPathKind.ReShade,
            null,
            "ReShade 分析目录已恢复为游戏根目录。");

    private async Task SelectScreenshotFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择 ReShade 截图分析目录",
            ScreenshotAnalysisPath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        await SavePathAsync(
                InstanceContentPathKind.ReShadeScreenshots,
                selected,
                "ReShade 截图目录已更新。")
            .ConfigureAwait(true);
    }

    private Task ResetScreenshotFolderAsync() =>
        SavePathAsync(
            InstanceContentPathKind.ReShadeScreenshots,
            null,
            "ReShade 截图目录已恢复为自动路径。");

    private async Task SavePathAsync(
        InstanceContentPathKind kind,
        string? path,
        string status)
    {
        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                kind,
                path,
                CancellationToken.None)
            .ConfigureAwait(true);
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
        StatusText = status;
    }

    private void UpdateCommands()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        ActivatePresetCommand.RaiseCanExecuteChanged();
        MakePortableCommand.RaiseCanExecuteChanged();
        EnableSafeEffectLoadingCommand.RaiseCanExecuteChanged();
        EnableFullEffectLoadingCommand.RaiseCanExecuteChanged();
        CopyToOtherInstanceCommand.RaiseCanExecuteChanged();
        SelectAnalysisFolderCommand.RaiseCanExecuteChanged();
        ResetAnalysisFolderCommand.RaiseCanExecuteChanged();
        SelectScreenshotFolderCommand.RaiseCanExecuteChanged();
        ResetScreenshotFolderCommand.RaiseCanExecuteChanged();
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        AnalyzeWithCodexCommand.RaiseCanExecuteChanged();
        AnalyzeSelectedScreenshotCommand.RaiseCanExecuteChanged();
        OpenAiReportCommand.RaiseCanExecuteChanged();
        RefreshAiHistoryCommand.RaiseCanExecuteChanged();
        QuarantineAddonCommand.RaiseCanExecuteChanged();
        OpenAddonFolderCommand.RaiseCanExecuteChanged();
    }

    private GameInstanceDescriptor? GetOtherInstance() =>
        _instances.GetAlternative(_instance);

    private void OnError(Exception exception)
    {
        StatusText = "ReShade 操作失败。";
        _dialogs.ShowError("ReShade 管理", exception.Message);
    }

    private static string ToState(bool value) => value ? "已开启" : "未开启";

    public void Dispose()
    {
        _isActive = false;
        _instanceSubscription.Dispose();
    }

    private static BitmapSource? LoadPreview(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 760;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception exception) when (
            exception is IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
