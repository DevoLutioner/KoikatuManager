using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class FindingItemViewModel : ObservableObject
{
    private bool _isSelected;

    public FindingItemViewModel(HealthFinding finding)
    {
        Finding = finding;
    }

    public HealthFinding Finding { get; }
    public event EventHandler? SelectionChanged;
    public string SeverityText => Finding.Severity switch
    {
        FindingSeverity.Critical => "致命",
        FindingSeverity.Warning => "警告",
        _ => "信息"
    };
    public string Title => Finding.Title;
    public string Category => Finding.Category;
    public string Description => Finding.Description;
    public string Evidence => Finding.Evidence;
    public int Count => Finding.Count;
    public string RiskText => Finding.Risk switch
    {
        RiskLevel.High => "高",
        RiskLevel.Medium => "中",
        RiskLevel.Low => "低",
        _ => "无"
    };
    public bool CanApply => Finding.CanApply && !string.IsNullOrWhiteSpace(Finding.ActionId);
    public string SuggestedAction => CanApply
        ? "勾选后应用受控修复"
        : Finding.RuleId switch
        {
            "plugin.missing-dependency" => "到 MOD 与依赖页补齐依赖",
            "sideloader.duplicate-guid" => "到 MOD 与依赖页选择并隔离冲突包",
            "sideloader.corrupt-archive" => "到 MOD 与依赖页核对并隔离损坏包",
            "content.material-color" => "到 MOD 与依赖页定位内容包",
            "content.dynamic-bone" => "到 MOD 与依赖页定位内容包",
            "known.reflection-scan" => "日志噪声，不阻止启动",
            "bepinex.environment" => "到 BepInEx 环境页安装/修复",
            "crash.vnge-background-unity-api" => "应用可回滚的 VNGE 启动竞态修复",
            _ when Finding.Category.Equals("Updates", StringComparison.OrdinalIgnoreCase) =>
                "到 MOD 与依赖页检查官方发布",
            _ => "查看证据和完整报告"
        };
    public string NavigationTarget => Finding.RuleId switch
    {
        "plugin.missing-dependency" => "mod-dependency",
        "sideloader.duplicate-guid" => "mod-dependency",
        "sideloader.corrupt-archive" => "mod-dependency",
        "content.material-color" => "mod-dependency",
        "content.dynamic-bone" => "mod-dependency",
        "bepinex.environment" => "bepinex-management",
        _ when Finding.Category.Equals("Updates", StringComparison.OrdinalIgnoreCase) =>
            "mod-dependency",
        _ => "run-history"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (CanApply)
            {
                if (SetProperty(ref _isSelected, value))
                {
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }
}

public sealed class DashboardViewModel : ObservableObject
{
    private readonly IGameInstanceService _instances;
    private readonly IToolRegistry _tools;
    private readonly IEventBus _events;
    private readonly IResourceProvider _resourceProvider;
    private readonly IUserDialogService _dialogs;
    private readonly IBepInExService _bepinEx;
    private NamedOption<GameInstanceId> _selectedInstance;
    private NamedOption<GameApplication> _selectedApplication;
    private string _selectedResolution = "Profile";
    private string _selectedWindowMode = "Profile";
    private int _quality = 2;
    private int _monitor;
    private bool _isBusy;
    private bool _isGameRunning;
    private bool _canCancel;
    private string _statusText = "准备就绪";
    private string _logText = string.Empty;
    private string? _currentRunId;
    private string? _lastReportPath;
    private int _resourceRootCount;
    private FindingItemViewModel? _selectedFinding;
    private CancellationTokenSource? _scanCancellation;
    private readonly HashSet<LaunchSessionKey> _activeLaunchSessions = [];

    private sealed record LaunchSessionKey(
        GameInstanceId Instance,
        GameApplication Application);

    private sealed record LaunchSession(
        LaunchSessionKey Key,
        string InstanceLabel,
        string ApplicationLabel,
        string Resolution,
        string WindowMode,
        int Quality,
        int Monitor,
        string RunId);

    public DashboardViewModel(
        IGameInstanceService instances,
        IToolRegistry tools,
        IEventBus events,
        IResourceProvider resourceProvider,
        IUserDialogService dialogs,
        IBepInExService bepinEx)
    {
        _instances = instances;
        _tools = tools;
        _events = events;
        _resourceProvider = resourceProvider;
        _dialogs = dialogs;
        _bepinEx = bepinEx;

        InstanceOptions = new ObservableCollection<NamedOption<GameInstanceId>>(
            _instances.GetAll().Select(instance =>
                new NamedOption<GameInstanceId>(instance.Id, instance.DisplayName)));
        ApplicationOptions = new[]
        {
            new NamedOption<GameApplication>(GameApplication.Studio, "Studio 工作室"),
            new NamedOption<GameApplication>(GameApplication.Game, "Koikatu 游戏"),
            new NamedOption<GameApplication>(GameApplication.VR, "Koikatu VR")
        };
        _selectedInstance = InstanceOptions[0];
        _selectedApplication = ApplicationOptions[0];

        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsBusy, OnCommandError);
        ApplyCommand = new AsyncRelayCommand(ApplySelectedAsync, CanApplySelected, OnCommandError);
        LaunchCommand = new AsyncRelayCommand(LaunchAsync, CanLaunch, OnCommandError);
        OpenReportCommand = new RelayCommand(OpenLastReport, () => !string.IsNullOrWhiteSpace(LastReportPath));
        OpenSuggestedToolCommand = new RelayCommand(
            OpenSuggestedTool,
            () => SelectedFinding is not null);
        CancelCommand = new RelayCommand(CancelScan, () => IsBusy && _canCancel);
        DiscoverInstancesCommand = new AsyncRelayCommand(
            DiscoverInstancesAsync,
            () => !IsBusy && !IsGameRunning,
            OnCommandError);
        BindInstanceFolderCommand = new AsyncRelayCommand(
            BindInstanceFolderAsync,
            () => !IsBusy && !IsGameRunning,
            OnCommandError);
        AddInstanceFolderCommand = new AsyncRelayCommand(
            AddInstanceFolderAsync,
            () => !IsBusy && !IsGameRunning,
            OnCommandError);
    }

    public event EventHandler? RequestRestoreFromTray;
    public event EventHandler<string>? RequestNotification;
    public event EventHandler? RunRecordsChanged;
    public event EventHandler<string>? RequestNavigation;

    public ObservableCollection<NamedOption<GameInstanceId>> InstanceOptions { get; }
    public IReadOnlyList<NamedOption<GameApplication>> ApplicationOptions { get; }
    public IReadOnlyList<string> Resolutions { get; } =
        new[] { "Profile", "3840x2160", "3440x1440", "3200x1800", "2560x1600", "2560x1440", "1920x1080" };
    public IReadOnlyList<string> WindowModes { get; } =
        new[] { "Profile", "Fullscreen", "Windowed", "Borderless" };
    public IReadOnlyList<int> QualityOptions { get; } = Enumerable.Range(0, 9).ToArray();
    public IReadOnlyList<int> MonitorOptions { get; } = Enumerable.Range(0, 9).ToArray();
    public ObservableCollection<FindingItemViewModel> Findings { get; } = new();

    public AsyncRelayCommand ScanCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public AsyncRelayCommand LaunchCommand { get; }
    public RelayCommand OpenReportCommand { get; }
    public RelayCommand OpenSuggestedToolCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand DiscoverInstancesCommand { get; }
    public AsyncRelayCommand BindInstanceFolderCommand { get; }
    public AsyncRelayCommand AddInstanceFolderCommand { get; }

    public NamedOption<GameInstanceId> SelectedInstance
    {
        get => _selectedInstance;
        set
        {
            if (SetProperty(ref _selectedInstance, value))
            {
                OnPropertyChanged(nameof(InstancePath));
                OnPropertyChanged(nameof(InstanceAvailable));
                _ = RefreshInstanceContextAsync();
                UpdateCommands();
            }
        }
    }

    public NamedOption<GameApplication> SelectedApplication
    {
        get => _selectedApplication;
        set
        {
            if (SetProperty(ref _selectedApplication, value))
            {
                UpdateCommands();
            }
        }
    }

    public string SelectedResolution
    {
        get => _selectedResolution;
        set => SetProperty(ref _selectedResolution, value);
    }

    public string SelectedWindowMode
    {
        get => _selectedWindowMode;
        set => SetProperty(ref _selectedWindowMode, value);
    }

    public int Quality
    {
        get => _quality;
        set => SetProperty(ref _quality, value);
    }

    public int Monitor
    {
        get => _monitor;
        set => SetProperty(ref _monitor, value);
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

    public bool IsGameRunning
    {
        get => _isGameRunning;
        private set
        {
            if (SetProperty(ref _isGameRunning, value))
            {
                UpdateCommands();
            }
        }
    }

    public int ActiveSessionCount => _activeLaunchSessions.Count;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string LogText
    {
        get => _logText;
        private set => SetProperty(ref _logText, value);
    }

    public string? CurrentRunId
    {
        get => _currentRunId;
        private set => SetProperty(ref _currentRunId, value);
    }

    public string? LastReportPath
    {
        get => _lastReportPath;
        private set
        {
            if (SetProperty(ref _lastReportPath, value))
            {
                OpenReportCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int ResourceRootCount
    {
        get => _resourceRootCount;
        private set => SetProperty(ref _resourceRootCount, value);
    }

    public FindingItemViewModel? SelectedFinding
    {
        get => _selectedFinding;
        set
        {
            if (SetProperty(ref _selectedFinding, value))
            {
                OpenSuggestedToolCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string InstancePath => _instances.Get(SelectedInstance.Value).RootPath;
    public bool InstanceAvailable => _instances.Get(SelectedInstance.Value).IsAvailable;
    public int CriticalCount => Findings.Count(item => item.Finding.Severity == FindingSeverity.Critical);
    public int WarningCount => Findings.Count(item => item.Finding.Severity == FindingSeverity.Warning);
    public int SafeRepairCount => Findings.Count(item => item.CanApply && item.Finding.Risk == RiskLevel.Low);
    public int UpdateCount => Findings.Count(item => item.Finding.Category.Equals("Updates", StringComparison.OrdinalIgnoreCase));

    public void ApplySettings(ManagerSettings settings)
    {
        SelectedInstance = InstanceOptions.FirstOrDefault(
                               option => option.Value == settings.LastInstance) ??
                           InstanceOptions[0];
        SelectedApplication = ApplicationOptions.First(option => option.Value == settings.LastApplication);
        SelectedResolution = Resolutions.Contains(settings.Resolution) ? settings.Resolution : "Profile";
        SelectedWindowMode = WindowModes.Contains(settings.WindowMode) ? settings.WindowMode : "Profile";
        Quality = Math.Clamp(settings.Quality, 0, 8);
        Monitor = Math.Clamp(settings.Monitor, 0, 8);
    }

    public ManagerSettings MergeSettings(ManagerSettings current) => current with
    {
        SchemaVersion = ManagerApi.SettingsSchemaVersion,
        LastInstance = SelectedInstance.Value,
        LastApplication = SelectedApplication.Value,
        Resolution = SelectedResolution,
        WindowMode = SelectedWindowMode,
        Quality = Quality,
        Monitor = Monitor
    };

    public async Task InitializeAsync()
    {
        await RefreshInstanceContextAsync().ConfigureAwait(true);
    }

    private async Task RefreshInstanceContextAsync()
    {
        var instance = await _instances.RefreshAsync(SelectedInstance.Value, CancellationToken.None)
            .ConfigureAwait(true);
        var roots = await _resourceProvider.DiscoverRootsAsync(instance, CancellationToken.None)
            .ConfigureAwait(true);
        ResourceRootCount = roots.Count;
        await _events.PublishAsync(new InstanceChangedEvent(instance)).ConfigureAwait(true);
        OnPropertyChanged(nameof(InstancePath));
        OnPropertyChanged(nameof(InstanceAvailable));
    }

    private async Task DiscoverInstancesAsync()
    {
        IsBusy = true;
        try
        {
            var progress = new Progress<ScanProgressEvent>(item =>
            {
                StatusText = item.Message;
                AppendLog(item.Message);
            });
            var candidates = await _instances.DiscoverAsync(
                    null,
                    progress,
                    CancellationToken.None)
                .ConfigureAwait(true);
            if (candidates.Count == 0)
            {
                _dialogs.ShowInfo(
                    "整合包发现",
                    "没有自动发现 Koikatu 整合包。请使用“绑定当前实例目录”手动选择游戏根目录。");
                StatusText = "未自动发现整合包";
                return;
            }

            var existingRoots = _instances.GetAll()
                .Select(item => item.RootPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var additions = candidates
                .Where(item => !existingRoots.Contains(item.RootPath))
                .ToArray();
            if (additions.Length == 0)
            {
                StatusText = "发现的整合包都已经在实例清单中。";
                _dialogs.ShowInfo(
                    "整合包发现",
                    "自动发现的 Koikatu 整合包都已经添加，无需重复配置。");
                return;
            }

            var assignment = string.Join(
                Environment.NewLine,
                additions.Take(12).Select(item => $"• {item.DisplayName}"));
            if (additions.Length > 12)
            {
                assignment += $"{Environment.NewLine}• 以及其他 {additions.Length - 12:N0} 个候选";
            }
            if (!_dialogs.Confirm(
                    "应用发现结果",
                    $"发现 {candidates.Count:N0} 个候选，其中 {additions.Length:N0} 个尚未添加。" +
                    $"{Environment.NewLine}{Environment.NewLine}{assignment}" +
                    $"{Environment.NewLine}{Environment.NewLine}" +
                    "将把这些整合包加入实例清单，不覆盖现有实例，也不移动任何游戏文件。是否添加？"))
            {
                StatusText = $"已发现 {candidates.Count:N0} 个候选，未修改配置。";
                return;
            }

            GameInstanceDescriptor? lastAdded = null;
            foreach (var candidate in additions)
            {
                lastAdded = await _instances.AddAsync(
                        candidate.RootPath,
                        null,
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }
            RefreshInstanceOptions(lastAdded?.Id ?? SelectedInstance.Value);
            await RefreshInstanceContextAsync().ConfigureAwait(true);
            StatusText = $"已新增 {additions.Length:N0} 个游戏实例。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AddInstanceFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            "选择 Koikatu 游戏整合包根目录（包含 CharaStudio.exe 或 Koikatu.exe）",
            InstancePath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var descriptor = await _instances.AddAsync(
                    selected,
                    null,
                    CancellationToken.None)
                .ConfigureAwait(true);
            RefreshInstanceOptions(descriptor.Id);
            await RefreshInstanceContextAsync().ConfigureAwait(true);
            StatusText = $"整合包已加入实例清单：{descriptor.RootPath}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task BindInstanceFolderAsync()
    {
        var currentId = SelectedInstance.Value;
        var selected = _dialogs.SelectFolder(
            $"选择 {SelectedInstance.Label} 的 Koikatu 游戏根目录",
            _instances.Get(currentId).RootPath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var descriptor = await _instances.ConfigureAsync(
                    currentId,
                    selected,
                    CancellationToken.None)
                .ConfigureAwait(true);
            RefreshInstanceOptions(currentId);
            await _events.PublishAsync(new InstanceChangedEvent(descriptor))
                .ConfigureAwait(true);
            OnPropertyChanged(nameof(InstancePath));
            OnPropertyChanged(nameof(InstanceAvailable));
            StatusText = $"实例已绑定：{descriptor.RootPath}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshInstanceOptions(GameInstanceId selectedId)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(() => RefreshInstanceOptions(selectedId));
            return;
        }

        InstanceOptions.Clear();
        foreach (var instance in _instances.GetAll())
        {
            InstanceOptions.Add(new NamedOption<GameInstanceId>(
                instance.Id,
                instance.DisplayName));
        }
        SelectedInstance = InstanceOptions.First(item => item.Value == selectedId);
    }

    private async Task ScanAsync()
    {
        IsBusy = true;
        _canCancel = true;
        UpdateCommands();
        _scanCancellation = new CancellationTokenSource();
        StatusText = "正在扫描插件、MOD 与日志…";
        LogText = string.Empty;
        AppendLog($"扫描实例：{SelectedInstance.Label}");
        try
        {
            var result = await ExecuteRepairToolAsync(
                "Scan",
                new Dictionary<string, string>
                {
                    ["RepairMode"] = "DetectOnly",
                    ["SkipOnlineCheck"] = bool.TrueString
                },
                _scanCancellation.Token).ConfigureAwait(true);
            await ApplyToolResultAsync(result).ConfigureAwait(true);
            StatusText = result.Blocked ? "发现致命启动问题" : "扫描完成";
            RunRecordsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _scanCancellation.Dispose();
            _scanCancellation = null;
            _canCancel = false;
            IsBusy = false;
        }
    }

    private async Task ApplySelectedAsync()
    {
        var selected = Findings
            .Where(item => item.IsSelected && item.CanApply)
            .Select(item => item.Finding.ActionId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selected.Length == 0 || string.IsNullOrWhiteSpace(CurrentRunId))
        {
            return;
        }

        var titles = string.Join(Environment.NewLine, Findings
            .Where(item => item.IsSelected && item.CanApply)
            .Select(item => $"• {item.Title}（风险：{item.RiskText}）"));
        if (!_dialogs.Confirm(
                "确认应用修复",
                $"将应用以下受控动作：{Environment.NewLine}{Environment.NewLine}{titles}" +
                $"{Environment.NewLine}{Environment.NewLine}所有文件都会先备份或移入隔离区，是否继续？"))
        {
            return;
        }

        IsBusy = true;
        _canCancel = false;
        StatusText = "正在备份并应用所选修复…";
        try
        {
            var result = await ExecuteRepairToolAsync(
                "Apply",
                new Dictionary<string, string>
                {
                    ["RunId"] = CurrentRunId,
                    ["ActionIds"] = string.Join(',', selected),
                    ["RepairMode"] = "Balanced"
                },
                CancellationToken.None).ConfigureAwait(true);
            LastReportPath = result.ReportPath ?? LastReportPath;
            foreach (var item in Findings)
            {
                item.IsSelected = false;
            }
            StatusText = result.ExitCode == 0 ? "修复已应用，可随时回滚" : "修复未完成";
            RunRecordsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LaunchAsync()
    {
        var key = new LaunchSessionKey(SelectedInstance.Value, SelectedApplication.Value);
        if (_activeLaunchSessions.Contains(key))
        {
            throw new InvalidOperationException($"{SelectedApplication.Label} 已在运行，不能重复启动同一个程序。");
        }

        var instance = SelectedInstance.Value;
        var application = SelectedApplication.Value;
        var instanceLabel = SelectedInstance.Label;
        var applicationLabel = SelectedApplication.Label;
        var resolution = SelectedResolution;
        var windowMode = SelectedWindowMode;
        var quality = Quality;
        var monitor = Monitor;

        IsBusy = true;
        _canCancel = false;
        StatusText = $"正在为 {applicationLabel} 执行启动前体检…";
        LogText = string.Empty;
        try
        {
            var preflight = await ExecuteRepairToolAsync(
                "Preflight",
                instance,
                application,
                new Dictionary<string, string>
                {
                    ["RepairMode"] = "Balanced",
                    ["SkipOnlineCheck"] = bool.TrueString
                },
                CancellationToken.None).ConfigureAwait(true);
            await ApplyToolResultAsync(preflight).ConfigureAwait(true);
            if (preflight.Blocked || preflight.ExitCode != 0)
            {
                StatusText = "启动已被致命问题阻止";
                return;
            }

            if (string.IsNullOrWhiteSpace(preflight.RunId))
            {
                throw new InvalidOperationException("启动前体检没有返回 RunId。");
            }

            var session = new LaunchSession(
                key,
                instanceLabel,
                applicationLabel,
                resolution,
                windowMode,
                quality,
                monitor,
                preflight.RunId);
            _activeLaunchSessions.Add(key);
            RefreshActiveSessions();
            StatusText = $"{applicationLabel} 启动中 · 可继续选择另一个程序";
            RequestNotification?.Invoke(
                this,
                $"{applicationLabel} 已交给独立会话监控；现在可继续启动本体或工作室。");
            _ = MonitorLaunchSessionAsync(session);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task MonitorLaunchSessionAsync(LaunchSession session)
    {
        var gameStartedEventPublished = false;
        var gameExitedEventPublished = false;
        var sessionStopwatch = Stopwatch.StartNew();
        try
        {
            await _events.PublishAsync(new GameStartedEvent(
                session.Key.Instance,
                session.Key.Application,
                0)).ConfigureAwait(true);
            gameStartedEventPublished = true;

            var launcher = _tools.GetRequired("profile-launcher");
            var launchResult = await launcher.ExecuteAsync(
                new ToolRequest(
                    "Launch",
                    session.Key.Instance,
                    session.Key.Application,
                    new Dictionary<string, string>
                    {
                        ["Resolution"] = session.Resolution,
                        ["WindowMode"] = session.WindowMode,
                        ["Quality"] = session.Quality.ToString(),
                        ["Monitor"] = session.Monitor.ToString()
                    }),
                CreateProgress(),
                CancellationToken.None).ConfigureAwait(true);
            sessionStopwatch.Stop();

            await _events.PublishAsync(new GameExitedEvent(
                session.Key.Instance,
                session.Key.Application,
                launchResult.ExitCode,
                sessionStopwatch.Elapsed)).ConfigureAwait(true);
            gameExitedEventPublished = true;
            StatusText = $"{session.ApplicationLabel} 已退出，正在分析本次会话…";
            var postflight = await ExecuteRepairToolAsync(
                "Postflight",
                session.Key.Instance,
                session.Key.Application,
                new Dictionary<string, string>
                {
                    ["RunId"] = session.RunId,
                    ["ExitCode"] = launchResult.ExitCode.ToString(),
                    ["DurationSeconds"] = sessionStopwatch.Elapsed.TotalSeconds.ToString(
                        "0.###",
                        System.Globalization.CultureInfo.InvariantCulture)
                },
                CancellationToken.None).ConfigureAwait(true);
            await ApplyToolResultAsync(postflight).ConfigureAwait(true);
            StatusText = postflight.ExitCode == 0
                ? $"{session.ApplicationLabel} 会话分析完成"
                : $"{session.ApplicationLabel} 会话分析完成，但检测到启动异常";
            RequestRestoreFromTray?.Invoke(this, EventArgs.Empty);
            RequestNotification?.Invoke(
                this,
                $"{session.ApplicationLabel} 分析完成：{CriticalCount} 个致命问题，{WarningCount} 个警告。");
            RunRecordsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            StatusText = $"{session.ApplicationLabel} 启动或监控失败";
            AppendLog($"{session.InstanceLabel} / {session.ApplicationLabel}: {exception.Message}");
            _dialogs.ShowError("Koikatu 管理器", exception.Message);
        }
        finally
        {
            sessionStopwatch.Stop();
            if (gameStartedEventPublished && !gameExitedEventPublished)
            {
                try
                {
                    await _events.PublishAsync(new GameExitedEvent(
                        session.Key.Instance,
                        session.Key.Application,
                        -1,
                        sessionStopwatch.Elapsed)).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    AppendLog($"未能发布 {session.ApplicationLabel} 退出事件：{exception.Message}");
                }
            }

            _activeLaunchSessions.Remove(session.Key);
            RefreshActiveSessions();
            RequestRestoreFromTray?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<ToolResult> ExecuteRepairToolAsync(
        string operation,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken)
    {
        return await ExecuteRepairToolAsync(
            operation,
            SelectedInstance.Value,
            SelectedApplication.Value,
            arguments,
            cancellationToken).ConfigureAwait(true);
    }

    private async Task<ToolResult> ExecuteRepairToolAsync(
        string operation,
        GameInstanceId instance,
        GameApplication application,
        IReadOnlyDictionary<string, string> arguments,
        CancellationToken cancellationToken)
    {
        var adapter = _tools.GetRequired("auto-repair");
        return await adapter.ExecuteAsync(
            new ToolRequest(
                operation,
                instance,
                application,
                arguments),
            CreateProgress(),
            cancellationToken).ConfigureAwait(true);
    }

    private IProgress<ToolEvent> CreateProgress() => new Progress<ToolEvent>(toolEvent =>
    {
        if (toolEvent.Type.Equals("status", StringComparison.OrdinalIgnoreCase) ||
            toolEvent.Type.Equals("log", StringComparison.OrdinalIgnoreCase) ||
            toolEvent.Type.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var document = JsonDocument.Parse(toolEvent.JsonData);
                if (document.RootElement.TryGetProperty("message", out var message))
                {
                    AppendLog(message.GetString() ?? string.Empty);
                }
            }
            catch (JsonException)
            {
                AppendLog(toolEvent.JsonData);
            }
        }
    });

    private async Task ApplyToolResultAsync(ToolResult result)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => ApplyToolResultAsync(result))
                .Task
                .Unwrap()
                .ConfigureAwait(true);
            return;
        }

        Findings.Clear();
        foreach (var finding in result.Findings)
        {
            var item = new FindingItemViewModel(finding);
            item.SelectionChanged += (_, _) => ApplyCommand.RaiseCanExecuteChanged();
            Findings.Add(item);
        }
        SelectedFinding = Findings.FirstOrDefault();
        CurrentRunId = result.RunId ?? CurrentRunId;
        LastReportPath = result.ReportPath ?? LastReportPath;
        var bepinExStatus = await _bepinEx
            .InspectAsync(SelectedInstance.Value, CancellationToken.None)
            .ConfigureAwait(true);
        if (!bepinExStatus.Healthy)
        {
            var finding = new HealthFinding(
                $"bepinex-{SelectedInstance.Value}",
                "bepinex.environment",
                FindingSeverity.Warning,
                "Compatibility",
                "BepInEx 环境异常",
                "当前实例的 BepInEx 缺少核心、IPA 兼容层或 KK 专用 patcher；可到“BepInEx 环境”页使用内置套件一键修复。",
                Math.Max(1, bepinExStatus.Issues.Count),
                string.Join(" | ", bepinExStatus.Issues.Take(3)),
                null,
                RiskLevel.High,
                false);
            var item = new FindingItemViewModel(finding);
            item.SelectionChanged += (_, _) => ApplyCommand.RaiseCanExecuteChanged();
            Findings.Add(item);
            SelectedFinding ??= item;
        }
        foreach (var message in result.Messages.Where(message => !string.IsNullOrWhiteSpace(message)))
        {
            AppendLog(message);
        }
        OnPropertyChanged(nameof(CriticalCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(SafeRepairCount));
        OnPropertyChanged(nameof(UpdateCount));
        UpdateCommands();
    }

    private bool CanApplySelected() =>
        !IsBusy &&
        !IsGameRunning &&
        !string.IsNullOrWhiteSpace(CurrentRunId) &&
        Findings.Any(item => item.IsSelected && item.CanApply);

    private bool CanLaunch() =>
        !IsBusy &&
        InstanceAvailable &&
        CriticalCount == 0 &&
        !_activeLaunchSessions.Contains(new LaunchSessionKey(
            SelectedInstance.Value,
            SelectedApplication.Value));

    private void RefreshActiveSessions()
    {
        IsGameRunning = _activeLaunchSessions.Count > 0;
        OnPropertyChanged(nameof(ActiveSessionCount));
        UpdateCommands();
    }

    private void OpenLastReport()
    {
        if (!string.IsNullOrWhiteSpace(LastReportPath))
        {
            _dialogs.OpenFolder(LastReportPath);
        }
    }

    private void OpenSuggestedTool()
    {
        if (SelectedFinding is not null)
        {
            RequestNavigation?.Invoke(this, SelectedFinding.NavigationTarget);
        }
    }

    private void CancelScan() => _scanCancellation?.Cancel();

    private void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var updated = string.IsNullOrEmpty(LogText)
            ? $"[{DateTime.Now:HH:mm:ss}] {message}"
            : $"{LogText}{Environment.NewLine}[{DateTime.Now:HH:mm:ss}] {message}";
        if (updated.Length > 64_000)
        {
            updated = updated[^64_000..];
        }

        LogText = updated;
    }

    private void OnCommandError(Exception exception)
    {
        StatusText = "操作失败";
        AppendLog(exception.Message);
        _dialogs.ShowError("Koikatu 管理器", exception.Message);
        IsBusy = false;
        RefreshActiveSessions();
    }

    private void UpdateCommands()
    {
        ScanCommand.RaiseCanExecuteChanged();
        ApplyCommand.RaiseCanExecuteChanged();
        LaunchCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        DiscoverInstancesCommand.RaiseCanExecuteChanged();
        BindInstanceFolderCommand.RaiseCanExecuteChanged();
        AddInstanceFolderCommand.RaiseCanExecuteChanged();
    }
}
