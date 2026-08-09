using System.IO;
using System.Windows.Threading;
using System.Globalization;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class RuntimeMonitorViewModel : ObservableObject, IDisposable
{
    private readonly IRuntimeMonitorService _runtime;
    private readonly IGameBridgeService _bridge;
    private readonly IStudioRescueService _studioRescue;
    private readonly IOperationService _operations;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private readonly DispatcherTimer _timer;
    private GameInstanceId _instance;
    private RuntimeSnapshot? _snapshot;
    private BridgeRuntimeSnapshot? _bridgeSnapshot;
    private BridgeInstallationStatus? _bridgeInstallation;
    private string? _latestIncidentPath;
    private bool _isBusy;
    private bool _autoCleanupEnabled = true;
    private bool _autoCleanupPending;
    private string _autoCleanupThresholdText = "32";
    private string _autoCleanupStatusText =
        "自动清理：开启 · 阈值 32 GB · 冷却 10 分钟";
    private DateTimeOffset? _lastAutoCleanupAt;
    private long _autoCleanupThresholdBytes =
        MemoryAutoCleanupPolicy.DefaultThresholdBytes;
    private string _statusText = "等待首次采样";

    public RuntimeMonitorViewModel(
        IRuntimeMonitorService runtime,
        IGameBridgeService bridge,
        IStudioRescueService studioRescue,
        IOperationService operations,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _runtime = runtime;
        _bridge = bridge;
        _studioRescue = studioRescue;
        _operations = operations;
        _dialogs = dialogs;
        _instance = initialInstance;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy, OnError);
        TrimWorkingSetCommand = new AsyncRelayCommand(
            TrimWorkingSetAsync,
            () => !IsBusy && Snapshot?.Process?.InstancePathVerified == true,
            OnError);
        ForceCloseCommand = new AsyncRelayCommand(
            ForceCloseAsync,
            () => !IsBusy && Snapshot?.Process is not null,
            OnError);
        InstallBridgeCommand = new AsyncRelayCommand(
            InstallBridgeAsync,
            () => !IsBusy && BridgeInstallation?.IsBuilt == true,
            OnError);
        CollectGarbageCommand = new AsyncRelayCommand(
            () => SendBridgeCommandAsync(BridgeCommandKind.CollectGarbage),
            () => !IsBusy && IsBridgeLive,
            OnError);
        UnloadUnusedAssetsCommand = new AsyncRelayCommand(
            () => SendBridgeCommandAsync(BridgeCommandKind.UnloadUnusedAssets),
            () => !IsBusy && IsBridgeLive,
            OnError);
        OpenIncidentFolderCommand = new RelayCommand(
            OpenIncidentFolder,
            () => !string.IsNullOrWhiteSpace(LatestIncidentPath));
        OpenPhysicsLogCommand = new RelayCommand(
            OpenPhysicsLog,
            () => File.Exists(Snapshot?.Physics?.LogPath));
        OpenSomaReleaseCommand = new RelayCommand(
            () => _dialogs.OpenUrl("https://github.com/DevoLutioner/SomaDynamics/releases"));
        OpenMmdStabilizerReleaseCommand = new RelayCommand(
            () => _dialogs.OpenUrl(
                "https://github.com/DevoLutioner/MmdDynamicBoneStabilizer/releases"));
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
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _timer.Tick += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        _timer.Start();
    }

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        await RefreshAsync().ConfigureAwait(true);
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand TrimWorkingSetCommand { get; }
    public AsyncRelayCommand ForceCloseCommand { get; }
    public AsyncRelayCommand InstallBridgeCommand { get; }
    public AsyncRelayCommand CollectGarbageCommand { get; }
    public AsyncRelayCommand UnloadUnusedAssetsCommand { get; }
    public RelayCommand OpenIncidentFolderCommand { get; }
    public RelayCommand OpenPhysicsLogCommand { get; }
    public RelayCommand OpenSomaReleaseCommand { get; }
    public RelayCommand OpenMmdStabilizerReleaseCommand { get; }

    public RuntimeSnapshot? Snapshot
    {
        get => _snapshot;
        private set
        {
            if (SetProperty(ref _snapshot, value))
            {
                NotifySnapshotProperties();
            }
        }
    }

    public BridgeRuntimeSnapshot? BridgeSnapshot
    {
        get => _bridgeSnapshot;
        private set
        {
            if (SetProperty(ref _bridgeSnapshot, value))
            {
                NotifySnapshotProperties();
            }
        }
    }

    public BridgeInstallationStatus? BridgeInstallation
    {
        get => _bridgeInstallation;
        private set
        {
            if (!SetProperty(ref _bridgeInstallation, value))
            {
                return;
            }

            OnPropertyChanged(nameof(BridgeStatusText));
            OnPropertyChanged(nameof(BridgeActionText));
            InstallBridgeCommand.RaiseCanExecuteChanged();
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

    public bool AutoCleanupEnabled
    {
        get => _autoCleanupEnabled;
        set
        {
            if (SetProperty(ref _autoCleanupEnabled, value))
            {
                UpdateAutoCleanupStatusText();
            }
        }
    }

    public string AutoCleanupThresholdText
    {
        get => _autoCleanupThresholdText;
        set
        {
            if (SetProperty(ref _autoCleanupThresholdText, value))
            {
                UpdateAutoCleanupStatusText();
            }
        }
    }

    public string AutoCleanupStatusText
    {
        get => _autoCleanupStatusText;
        private set => SetProperty(ref _autoCleanupStatusText, value);
    }

    public long AutoCleanupThresholdBytes
    {
        get => _autoCleanupThresholdBytes;
        private set => SetProperty(ref _autoCleanupThresholdBytes, value);
    }

    public string? LatestIncidentPath
    {
        get => _latestIncidentPath;
        private set
        {
            if (SetProperty(ref _latestIncidentPath, value))
            {
                OnPropertyChanged(nameof(IncidentAlertText));
                OpenIncidentFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string IncidentAlertText =>
        string.IsNullOrWhiteSpace(LatestIncidentPath)
            ? "事故监测：当前没有新记录"
            : $"事故监测：已保存 {Path.GetFileName(LatestIncidentPath)}";

    public bool IsBridgeLive =>
        BridgeSnapshot is not null &&
        DateTimeOffset.Now - BridgeSnapshot.CapturedAt < TimeSpan.FromSeconds(10);

    public string ProcessStateText => Snapshot?.Process is null
        ? "未检测到游戏进程"
        : $"{Snapshot.Process.ApplicationLabel} · PID {Snapshot.Process.ProcessId}";

    public string ProcessDetailText => Snapshot?.Process is null
        ? "启动 Studio、游戏或 VR 后自动开始采样"
        : $"运行 {FormatDuration(Snapshot.Process.Uptime)} · " +
          (Snapshot.Process.Responding ? "响应正常" : "暂未响应") +
          (Snapshot.Process.InstancePathVerified
              ? string.Empty
              : " · 权限受限，按唯一游戏进程推断");

    public string WorkingSetText => Snapshot?.Process is null
        ? "—"
        : FormatBytes(Snapshot.Process.WorkingSetBytes);

    public string PrivateMemoryText => Snapshot?.Process is null
        ? "私有内存 —"
        : $"私有内存 {FormatBytes(Snapshot.Process.PrivateBytes)}";

    public string CpuText => Snapshot?.Process is null
        ? "—"
        : $"{Snapshot.Process.CpuPercent:0.0}%";

    public string ProcessObjectsText => Snapshot?.Process is null
        ? "线程 — · 句柄 —"
        : $"线程 {Snapshot.Process.ThreadCount:N0} · 句柄 {Snapshot.Process.HandleCount:N0}";

    public string SystemMemoryText => Snapshot is null
        ? "—"
        : $"{Snapshot.SystemMemory.LoadPercent}%";

    public string SystemMemoryDetailText => Snapshot is null
        ? "等待采样"
        : $"可用 {FormatBytes(Snapshot.SystemMemory.AvailableBytes)} / " +
          $"{FormatBytes(Snapshot.SystemMemory.TotalBytes)}";

    public string SceneName
    {
        get
        {
            if (IsBridgeLive && !string.IsNullOrWhiteSpace(BridgeSnapshot?.StudioScenePath))
            {
                return Path.GetFileNameWithoutExtension(BridgeSnapshot.StudioScenePath);
            }

            return string.IsNullOrWhiteSpace(Snapshot?.Scene.CandidatePath)
                ? "未发现场景卡"
                : Path.GetFileNameWithoutExtension(Snapshot.Scene.CandidatePath);
        }
    }

    public string ScenePath =>
        IsBridgeLive && !string.IsNullOrWhiteSpace(BridgeSnapshot?.StudioScenePath)
            ? BridgeSnapshot.StudioScenePath!
            : Snapshot?.Scene.CandidatePath ?? "—";

    public string SceneDetailText
    {
        get
        {
            if (IsBridgeLive)
            {
                return $"游戏内桥接 · Unity 场景 {BridgeSnapshot!.ActiveUnityScene} · " +
                       $"选中对象 {BridgeSnapshot.SelectedObjectCount:N0}";
            }

            return Snapshot is null
                ? "等待采样"
                : $"{Snapshot.Scene.Activity} · 可信度 {Snapshot.Scene.Confidence}" +
                  (Snapshot.Scene.ModifiedAt is null
                      ? string.Empty
                      : $" · 修改 {Snapshot.Scene.ModifiedAt:MM-dd HH:mm:ss}");
        }
    }

    public string ReShadePresetText => Snapshot?.ReShade.PresetName ?? "等待检测";

    public string ReShadeDetailText => Snapshot is null
        ? "等待采样"
        : Snapshot.ReShade.IsInstalled
            ? $"启用效果 {Snapshot.ReShade.EnabledTechniqueCount} · 性能模式 " +
              (Snapshot.ReShade.PerformanceMode ? "开" : "关")
            : "未检测到 ReShade";

    public string TechniqueText =>
        Snapshot?.ReShade.EnabledTechniques.Count > 0
            ? string.Join(" · ", Snapshot.ReShade.EnabledTechniques)
            : "没有读取到已启用效果";

    public string RenderSummary => Snapshot?.RenderHealth.Summary ?? "等待日志采样";

    public string RenderCountersText => Snapshot is null
        ? "材质 — · Shader — · 异常 —"
        : $"材质 {Snapshot.RenderHealth.MaterialWarnings} · " +
          $"Shader {Snapshot.RenderHealth.ShaderWarnings} · " +
          $"异常 {Snapshot.RenderHealth.Exceptions} · " +
          $"内存不足 {Snapshot.RenderHealth.OutOfMemoryEvents}";

    public string BridgeStatusText => BridgeInstallation?.Status ?? "正在检查桥接状态…";

    public string BridgeActionText => BridgeInstallation?.IsInstalled == true
        ? "更新桥接"
        : "安装桥接";

    public string BridgeObjectText => IsBridgeLive
        ? $"对象 {BridgeSnapshot!.ObjectCount:N0} · 角色 {BridgeSnapshot.CharacterCount:N0} · " +
          $"Renderer {BridgeSnapshot.RendererCount:N0}"
        : "安装桥接并重启游戏后显示对象统计";

    public string BridgeOperationText
    {
        get
        {
            if (!IsBridgeLive)
            {
                return "当前没有游戏内加载进度。";
            }
            if (string.IsNullOrWhiteSpace(BridgeSnapshot!.ActiveOperation))
            {
                return "当前没有受监控的场景或角色加载操作。";
            }

            var subject = string.IsNullOrWhiteSpace(BridgeSnapshot.ActiveSubject)
                ? "目标路径待游戏提供"
                : Path.GetFileName(BridgeSnapshot.ActiveSubject);
            var progressAge = BridgeSnapshot.OperationLastProgressAt is null
                ? "等待首个对象进度"
                : $"最近对象进展 {(int)Math.Max(0, (DateTimeOffset.Now - BridgeSnapshot.OperationLastProgressAt.Value).TotalSeconds)} 秒前";
            return $"正在加载：{subject} · Studio 对象 {BridgeSnapshot.OperationObjectCount:N0} · {progressAge}";
        }
    }

    public string BridgeRenderText => IsBridgeLive
        ? $"材质 {BridgeSnapshot!.MaterialCount:N0} · Shader {BridgeSnapshot.ShaderCount:N0} · " +
          $"纹理 {BridgeSnapshot.TextureCount:N0}"
        : "材质 / Shader / 纹理 —";

    public string BridgeMemoryText => IsBridgeLive
        ? $"纹理估算 {FormatBytes(BridgeSnapshot!.TextureMemoryBytes)} · " +
          $"托管堆 {FormatBytes(BridgeSnapshot.ManagedMemoryBytes)} · " +
          $"Unity 已分配 {FormatBytes(BridgeSnapshot.UnityAllocatedBytes)}"
        : "游戏内内存采样尚不可用";

    public string PhysicsOverallText => Snapshot?.Physics?.OverallStatus ?? "等待插件状态采样";

    public string SomaStatusText => FormatPhysicsPluginStatus(
        Snapshot?.Physics?.SomaDynamics);

    public string SomaDetailText => Snapshot?.Physics?.SomaDynamics.Detail ??
                                    "扫描安装文件与 BepInEx 日志后显示最近预设和胸臀应用状态。";

    public string MmdStabilizerStatusText => FormatPhysicsPluginStatus(
        Snapshot?.Physics?.MmdDynamicBoneStabilizer);

    public string MmdStabilizerDetailText =>
        Snapshot?.Physics?.MmdDynamicBoneStabilizer.Detail ??
        "播放 MMD 后显示头发、衣物、裙骨链与球形碰撞体的最近活动。";

    public string PhysicsConflictText
    {
        get
        {
            var conflicts = Snapshot?.Physics?.ActiveLegacyConflicts;
            return conflicts is null || conflicts.Count == 0
                ? "兼容检查：未发现启用中的旧 BPC 控制器"
                : "冲突警告：请停用 " + string.Join("、", conflicts);
        }
    }

    public string PhysicsRecentEventsText => Snapshot?.Physics?.RecentEvents.Count > 0
        ? string.Join(Environment.NewLine, Snapshot.Physics.RecentEvents)
        : "当前日志中还没有 Soma Dynamics 或 MMD 稳定器事件。";

    public string PhysicsLogPathText => Snapshot?.Physics?.LogPath ?? "尚未找到 BepInEx 日志";

    public string LastUpdatedText => Snapshot is null
        ? "尚未更新"
        : $"最后更新 {Snapshot.CapturedAt:HH:mm:ss}";

    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var previousRuntimeSnapshot = Snapshot;
            var previousProcess = previousRuntimeSnapshot?.Process;
            var previousBridgeSnapshot = BridgeSnapshot;
            var runtimeTask = _runtime.CaptureAsync(_instance, CancellationToken.None);
            var installationTask = _bridge.GetInstallationStatusAsync(
                _instance,
                CancellationToken.None);
            var currentSnapshot = await runtimeTask.ConfigureAwait(true);
            var bridgeTask = _bridge.ReadSnapshotAsync(
                _instance,
                CancellationToken.None,
                currentSnapshot.Process?.ProcessName);
            await Task.WhenAll(bridgeTask, installationTask).ConfigureAwait(true);
            string? incidentPath = null;
            if (previousProcess is not null &&
                (currentSnapshot.Process is null ||
                 currentSnapshot.Process.ProcessId != previousProcess.ProcessId))
            {
                incidentPath = await _studioRescue.CaptureUnexpectedProcessExitAsync(
                        _instance,
                        previousRuntimeSnapshot!,
                        previousBridgeSnapshot,
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }
            if (incidentPath is null && currentSnapshot.Process is null)
            {
                incidentPath = await _studioRescue.CapturePendingSessionEvidenceAsync(
                        _instance,
                        bridgeTask.Result,
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }
            if (!string.IsNullOrWhiteSpace(incidentPath))
            {
                LatestIncidentPath = incidentPath;
            }

            Snapshot = currentSnapshot;
            BridgeSnapshot = bridgeTask.Result;
            BridgeInstallation = installationTask.Result;
            await TryAutoCleanupAsync(currentSnapshot.Process).ConfigureAwait(true);
            StatusText = !string.IsNullOrWhiteSpace(LatestIncidentPath)
                ? $"已保存异常退出证据：{Path.GetFileName(LatestIncidentPath)}"
                : Snapshot.Process is null
                ? "等待游戏进程"
                : IsBridgeLive
                    ? "外部进程与游戏内桥接正在实时采样"
                    : "外部进程正在采样；游戏内桥接尚未连接";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task InstallBridgeAsync()
    {
        var plan = _bridge.BuildInstallPlan(_instance);
        if (!_dialogs.Confirm(
                plan.Title,
                "将安装由本管理器随程序构建的固定 BepInEx 插件。" +
                "它只写入实时快照并接受 GC / 卸载未使用资源 / 自动整理三种固定命令。" +
                "本体与工作室并行时，快照与命令按进程隔离。" +
                Environment.NewLine + Environment.NewLine +
                "需要先关闭当前实例，操作支持回滚。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _operations.ExecuteAsync(
                    plan,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await _bridge.EnsureInstanceMarkerAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = $"桥接安装完成；回滚 RunId：{result.RunId}。请重新启动游戏。";
            BridgeInstallation = await _bridge.GetInstallationStatusAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SendBridgeCommandAsync(BridgeCommandKind command)
    {
        var label = command == BridgeCommandKind.CollectGarbage
            ? "执行托管垃圾回收"
            : "卸载 Unity 未使用资源";
        if (!_dialogs.Confirm(
                label,
                "此操作在游戏主线程执行，可能造成短暂停顿；不会删除文件。" +
                Environment.NewLine + "是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var id = await _bridge.SendCommandAsync(
                    _instance,
                    command,
                    CancellationToken.None,
                    BridgeSnapshot?.ProcessName ??
                    Snapshot?.Process?.ProcessName)
                .ConfigureAwait(true);
            StatusText = $"命令已发送（{id[..8]}），等待下一次桥接快照。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task TrimWorkingSetAsync()
    {
        var process = Snapshot?.Process;
        if (process is null)
        {
            return;
        }

        if (!_dialogs.Confirm(
                "整理游戏工作集",
                $"即将请求 Windows 整理 {process.ApplicationLabel} 的物理内存工作集。" +
                Environment.NewLine + Environment.NewLine +
                $"当前工作集：{FormatBytes(process.WorkingSetBytes)}" +
                Environment.NewLine + Environment.NewLine +
                "这不会删除游戏数据，但短时间内可能造成卡顿；重新访问资源时内存可能再次增长。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _runtime.TrimWorkingSetAsync(
                    _instance,
                    process.ProcessId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _dialogs.ShowInfo(
                "工作集整理完成",
                $"整理前：{FormatBytes(result.BeforeBytes)}{Environment.NewLine}" +
                $"整理后：{FormatBytes(result.AfterBytes)}{Environment.NewLine}" +
                $"暂时释放：{FormatBytes(result.ReleasedBytes)}");
            Snapshot = await _runtime.CaptureAsync(_instance, CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ForceCloseAsync()
    {
        var process = Snapshot?.Process;
        if (process is null)
        {
            return;
        }

        if (!_dialogs.Confirm(
                "强制关闭游戏进程",
                $"即将强制结束 {process.ApplicationLabel}（PID {process.ProcessId}）。" +
                Environment.NewLine + Environment.NewLine +
                "本次退出会先标记为主动关闭，不会再记录为非正常关闭事故；" +
                "未保存的场景或存档可能丢失。" +
                Environment.NewLine + Environment.NewLine +
                "是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _studioRescue.MarkIntentionalShutdownAsync(
                    _instance,
                    process.ProcessId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await _runtime.ForceCloseProcessAsync(
                    _instance,
                    process.ProcessId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText =
                $"已强制关闭 {process.ApplicationLabel}；本次退出已标记为主动关闭，" +
                "不会生成非正常退出事故。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task TryAutoCleanupAsync(RuntimeProcessSnapshot? process)
    {
        if (!AutoCleanupEnabled || process is null || _autoCleanupPending)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (!MemoryAutoCleanupPolicy.ShouldTrigger(
                process.PrivateBytes,
                AutoCleanupThresholdBytes,
                _lastAutoCleanupAt,
                now))
        {
            return;
        }

        if (!IsBridgeLive)
        {
            AutoCleanupStatusText =
                $"自动清理：游戏进程私有内存已超过 {FormatBytes(AutoCleanupThresholdBytes)}，" +
                "但游戏内桥接未连接，暂时无法执行托管 GC / 卸载资源。";
            return;
        }

        _autoCleanupPending = true;
        try
        {
            var id = await _bridge.SendCommandAsync(
                    _instance,
                    BridgeCommandKind.AutoCleanup,
                    CancellationToken.None,
                    BridgeSnapshot!.ProcessName)
                .ConfigureAwait(true);
            _lastAutoCleanupAt = now;
            AutoCleanupStatusText =
                $"自动清理已触发：私有内存 {FormatBytes(process.PrivateBytes)} 超过 " +
                $"{FormatBytes(AutoCleanupThresholdBytes)}，已请求托管 GC + 卸载未使用资源" +
                $"（命令 {id[..8]}）；下次自动触发不早于 " +
                $"{(_lastAutoCleanupAt.Value + MemoryAutoCleanupPolicy.Cooldown):HH:mm:ss}。";
        }
        catch (Exception exception) when (
            exception is IOException or
                UnauthorizedAccessException or
                InvalidOperationException)
        {
            AutoCleanupStatusText = $"自动清理触发失败：{exception.Message}";
        }
        finally
        {
            _autoCleanupPending = false;
        }
    }

    private void UpdateAutoCleanupStatusText()
    {
        var gigabytes = ParseAutoCleanupThresholdGb();
        AutoCleanupThresholdBytes =
            (long)(gigabytes * 1024 * 1024 * 1024);
        AutoCleanupStatusText = !AutoCleanupEnabled
            ? "自动清理：关闭"
            : $"自动清理：开启 · 阈值 {gigabytes:0.##} GB · " +
              $"冷却 {MemoryAutoCleanupPolicy.Cooldown.TotalMinutes:0} 分钟";
    }

    private double ParseAutoCleanupThresholdGb()
    {
        if (double.TryParse(
                AutoCleanupThresholdText.Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var gigabytes))
        {
            return Math.Clamp(gigabytes, 1, 512);
        }

        return 32;
    }

    private void OpenIncidentFolder()
    {
        var directory = string.IsNullOrWhiteSpace(LatestIncidentPath)
            ? null
            : Path.GetDirectoryName(LatestIncidentPath);
        if (!string.IsNullOrWhiteSpace(directory) &&
            Directory.Exists(directory))
        {
            _dialogs.OpenFolder(directory);
        }
    }

    private void OpenPhysicsLog()
    {
        var path = Snapshot?.Physics?.LogPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            _dialogs.OpenFolder(path);
        }
    }

    private static string FormatPhysicsPluginStatus(PhysicsPluginObservation? plugin)
    {
        if (plugin is null)
        {
            return "等待检测";
        }

        var version = string.IsNullOrWhiteSpace(plugin.Version)
            ? string.Empty
            : " " + plugin.Version;
        return plugin.DisplayName + version + " · " + plugin.State;
    }

    private void NotifySnapshotProperties()
    {
        foreach (var property in new[]
                 {
                     nameof(ProcessStateText), nameof(ProcessDetailText), nameof(WorkingSetText),
                     nameof(PrivateMemoryText), nameof(CpuText), nameof(ProcessObjectsText),
                     nameof(SystemMemoryText), nameof(SystemMemoryDetailText), nameof(SceneName),
                     nameof(ScenePath), nameof(SceneDetailText), nameof(ReShadePresetText),
                     nameof(ReShadeDetailText), nameof(TechniqueText), nameof(RenderSummary),
                     nameof(RenderCountersText), nameof(BridgeObjectText), nameof(BridgeRenderText),
                     nameof(BridgeMemoryText), nameof(BridgeOperationText), nameof(IsBridgeLive),
                     nameof(PhysicsOverallText), nameof(SomaStatusText), nameof(SomaDetailText),
                     nameof(MmdStabilizerStatusText), nameof(MmdStabilizerDetailText),
                     nameof(PhysicsConflictText), nameof(PhysicsRecentEventsText),
                     nameof(PhysicsLogPathText), nameof(LastUpdatedText)
                 })
        {
            OnPropertyChanged(property);
        }

        UpdateCommands();
    }

    private void UpdateCommands()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        TrimWorkingSetCommand.RaiseCanExecuteChanged();
        ForceCloseCommand.RaiseCanExecuteChanged();
        InstallBridgeCommand.RaiseCanExecuteChanged();
        CollectGarbageCommand.RaiseCanExecuteChanged();
        UnloadUnusedAssetsCommand.RaiseCanExecuteChanged();
        OpenPhysicsLogCommand.RaiseCanExecuteChanged();
    }

    private void OnError(Exception exception)
    {
        StatusText = "实时操作失败";
        _dialogs.ShowError("实时监控", exception.Message);
    }

    public void Dispose()
    {
        _timer.Stop();
        _instanceSubscription.Dispose();
    }

    private static string FormatBytes(long bytes)
    {
        var value = (double)Math.Max(0, bytes);
        var units = new[] { "B", "KB", "MB", "GB", "TB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    private static string FormatDuration(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}"
        : $"{value.Minutes:00}:{value.Seconds:00}";
}
