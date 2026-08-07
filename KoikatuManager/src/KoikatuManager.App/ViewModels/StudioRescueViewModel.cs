using System.IO;
using System.Windows.Threading;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class StudioRescueViewModel : ObservableObject, IDisposable
{
    private readonly IStudioRescueService _rescue;
    private readonly IStudioIncidentAiAnalysisService _incidentAi;
    private readonly IGameBridgeService _bridge;
    private readonly IOperationService _operations;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private readonly DispatcherTimer _timer;
    private StudioIncidentAiAvailability _aiAvailability;
    private GameInstanceId _instance;
    private StudioRescueStatus? _status;
    private StudioIncidentAiAnalysisResult? _lastAiAnalysis;
    private bool _isBusy;
    private string _statusText = "正在读取保护状态…";

    public StudioRescueViewModel(
        IStudioRescueService rescue,
        IStudioIncidentAiAnalysisService incidentAi,
        IGameBridgeService bridge,
        IOperationService operations,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _rescue = rescue;
        _incidentAi = incidentAi;
        _bridge = bridge;
        _operations = operations;
        _dialogs = dialogs;
        _instance = initialInstance;
        _aiAvailability = incidentAi.GetAvailability();

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy, OnError);
        EnableAutosaveCommand = new AsyncRelayCommand(
            EnableAutosaveAsync,
            () => !IsBusy && Status?.Autosave.ConfigFound == true &&
                  Status.Autosave.Enabled == false,
            OnError);
        InstallBridgeCommand = new AsyncRelayCommand(
            InstallBridgeAsync,
            () => !IsBusy,
            OnError);
        CreateCheckpointCommand = new AsyncRelayCommand(
            CreateCheckpointAsync,
            () => !IsBusy && Status?.BridgeLive == true,
            OnError);
        OpenRecoveryFolderCommand = new RelayCommand(OpenRecoveryFolder);
        OpenIncidentFolderCommand = new RelayCommand(
            OpenIncidentFolder,
            () => !string.IsNullOrWhiteSpace(Status?.LatestIncidentPath));
        AcknowledgeIncidentCommand = new AsyncRelayCommand(
            AcknowledgeIncidentAsync,
            () => !IsBusy && CanAcknowledgeIncident,
            OnError);
        AnalyzeIncidentCommand = new AsyncRelayCommand(
            AnalyzeIncidentAsync,
            () => !IsBusy &&
                  _aiAvailability.IsAvailable &&
                  !string.IsNullOrWhiteSpace(Status?.LatestIncidentPath),
            OnError);
        OpenAiReportCommand = new RelayCommand(
            OpenAiReport,
            () => LastAiAnalysis is not null);

        _instanceSubscription = events.Subscribe<InstanceChangedEvent>(async changed =>
        {
            var refreshTask = await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                _instance = changed.Instance.Id;
                LastAiAnalysis = null;
                return RefreshAsync();
            });
            await refreshTask.ConfigureAwait(false);
        });
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _timer.Tick += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        _timer.Start();
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand EnableAutosaveCommand { get; }
    public AsyncRelayCommand InstallBridgeCommand { get; }
    public AsyncRelayCommand CreateCheckpointCommand { get; }
    public RelayCommand OpenRecoveryFolderCommand { get; }
    public RelayCommand OpenIncidentFolderCommand { get; }
    public AsyncRelayCommand AcknowledgeIncidentCommand { get; }
    public AsyncRelayCommand AnalyzeIncidentCommand { get; }
    public RelayCommand OpenAiReportCommand { get; }

    public StudioRescueStatus? Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                if (LastAiAnalysis is not null &&
                    !LastAiAnalysis.IncidentPath.Equals(
                        value?.LatestIncidentPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    LastAiAnalysis = null;
                }
                NotifyStatusProperties();
            }
        }
    }

    public StudioIncidentAiAnalysisResult? LastAiAnalysis
    {
        get => _lastAiAnalysis;
        private set
        {
            if (SetProperty(ref _lastAiAnalysis, value))
            {
                OnPropertyChanged(nameof(AiSummary));
                OnPropertyChanged(nameof(AiCauseText));
                OnPropertyChanged(nameof(AiFindingsText));
                OnPropertyChanged(nameof(AiActionsText));
                OnPropertyChanged(nameof(AiDisclaimer));
                OpenAiReportCommand.RaiseCanExecuteChanged();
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

    public string ProtectionTitle => Status?.Health switch
    {
        StudioRescueHealth.Protected => "急救保护已就绪",
        StudioRescueHealth.Incident => "发现待处理事故",
        StudioRescueHealth.Warning => "保护尚未完整",
        _ => "急救状态不可用"
    };

    public string ProtectionDetail =>
        Status?.Summary ?? "等待首次检查。";

    public string AutosaveTitle => Status?.Autosave.Enabled == true
        ? "Autosave 已启用"
        : "Autosave 未启用";

    public string AutosaveDetail =>
        Status?.Autosave.Summary ?? "尚未读取 Autosave 配置。";

    public string BridgeTitle => Status?.BridgeLive == true
        ? "Studio 心跳在线"
        : Status?.BridgeInstalled == true
            ? "急救桥接已安装"
            : "急救桥接未安装";

    public string BridgeDetail
    {
        get
        {
            if (Status is null)
            {
                return "等待桥接状态。";
            }

            if (Status.BridgeLive)
            {
                return $"心跳 #{Status.HeartbeatSequence:N0} · " +
                       $"延迟 {Status.HeartbeatAge?.TotalSeconds:0.0} 秒 · " +
                       $"状态 {Status.RescueStatus}";
            }

            return Status.BridgeInstalled
                ? "启动或重启 Studio 后，桥接将建立独立心跳与急救检查点。"
                : "安装管理器自有桥接后，才能在角色载入前自动创建检查点。";
        }
    }

    public string CheckpointTitle => Status?.LastCheckpointAt is null
        ? "尚无急救检查点"
        : $"最近检查点 {Status.LastCheckpointAt:MM-dd HH:mm:ss}";

    public string CheckpointDetail => Status is null
        ? "等待恢复仓库统计。"
        : $"{Status.CheckpointCount:N0} 个检查点 · {FormatBytes(Status.CheckpointBytes)}" +
          (string.IsNullOrWhiteSpace(Status.LastCheckpointPath)
              ? string.Empty
              : Environment.NewLine + Status.LastCheckpointPath);

    public string IncidentTitle => Status?.HasUncleanSession == true
        ? "上次 Studio 可能异常结束"
        : Status is { IncidentAcknowledged: true } &&
          !string.IsNullOrWhiteSpace(Status.LatestIncidentPath)
            ? $"事故已确认 {Status.LatestIncidentAt:MM-dd HH:mm:ss}（证据保留）"
        : !string.IsNullOrWhiteSpace(Status?.LatestIncidentPath)
            ? $"已保存事故证据 {Status.LatestIncidentAt:MM-dd HH:mm:ss}"
        : Status?.RescueStatus.Equals(
            "Suspected",
            StringComparison.OrdinalIgnoreCase) == true
            ? "正在监测疑似加载事故"
            : "未发现未处理事故";

    public string IncidentDetail
    {
        get
        {
            if (Status is null)
            {
                return "等待事故状态。";
            }

            if (Status.HasUncleanSession)
            {
                return "恢复仓库中保留了未完成会话标记。" +
                       (string.IsNullOrWhiteSpace(Status.LatestIncidentPath)
                           ? "请先检查最近场景卡，再继续工作。"
                           : Environment.NewLine + Status.LatestIncidentPath);
            }

            if (!string.IsNullOrWhiteSpace(Status.LatestIncidentPath))
            {
                return Status.LatestIncidentPath +
                       (Status.IncidentAcknowledged
                           ? "（已确认，证据保留）"
                           : string.Empty);
            }

            if (!string.IsNullOrWhiteSpace(Status.ActiveOperation))
            {
                return $"{Status.ActiveOperation} · 开始于 " +
                       $"{Status.OperationStartedAt:HH:mm:ss} · " +
                       $"重复错误 {Status.RepeatedErrorCount:N0}";
            }

            return "危险载入操作、重复异常和主线程心跳会被写入本地事故记录。";
        }
    }

    public bool CanAcknowledgeIncident =>
        Status is not null &&
        !Status.IncidentAcknowledged &&
        (Status.HasUncleanSession ||
         !string.IsNullOrWhiteSpace(Status.LatestIncidentPath));

    public string BridgeActionText => Status?.BridgeInstalled == true
        ? "更新急救桥接"
        : "安装急救桥接";

    public string AiAvailabilityText => _aiAvailability.Status;

    public void RefreshAiAvailability()
    {
        _aiAvailability = _incidentAi.GetAvailability();
        OnPropertyChanged(nameof(AiAvailabilityText));
        AnalyzeIncidentCommand.RaiseCanExecuteChanged();
    }

    public string AiSummary => LastAiAnalysis?.Document.Summary ??
        "选择最近事故后，可让 Codex 基于脱敏事故字段、匹配的桥接快照和相关错误行进行只读分析。";

    public string AiCauseText => LastAiAnalysis is null
        ? "尚无 AI 事故分类"
        : $"类型：{LastAiAnalysis.Document.IncidentType}　" +
          $"置信度：{LastAiAnalysis.Document.Confidence}%" +
          Environment.NewLine +
          $"可能原因：{LastAiAnalysis.Document.LikelyCause}";

    public string AiFindingsText => LastAiAnalysis is null
        ? "分析后将在这里显示证据与判断。"
        : LastAiAnalysis.Document.Findings.Count == 0
            ? "AI 未从现有证据中提取出确定性发现。"
            : string.Join(
                Environment.NewLine + Environment.NewLine,
                LastAiAnalysis.Document.Findings.Select(item =>
                    $"[{item.Severity}] {item.Title}" +
                    Environment.NewLine +
                    $"证据：{item.Evidence}" +
                    Environment.NewLine +
                    $"判断：{item.Reason}"));

    public string AiActionsText => LastAiAnalysis is null
        ? "AI 只给出建议，不会自动改写游戏、插件或存档。"
        : LastAiAnalysis.Document.RecommendedActions.Count == 0
            ? "没有足够证据生成受控处置建议。"
            : string.Join(
                Environment.NewLine + Environment.NewLine,
                LastAiAnalysis.Document.RecommendedActions
                    .OrderBy(item => item.Order)
                    .Select(item =>
                        $"{item.Order}. {item.Action}（风险：{item.Risk}）" +
                        Environment.NewLine +
                        $"预期：{item.ExpectedResult}" +
                        Environment.NewLine +
                        $"回滚触发：{item.RollbackTrigger}"));

    public string AiDisclaimer => LastAiAnalysis is null
        ? "发送内容不包含原始事故文件、转储或绝对路径；执行任何修复前仍需单独确认。"
        : LastAiAnalysis.Document.SafeRepairBoundaries +
          Environment.NewLine +
          "仍需证据：" +
          LastAiAnalysis.Document.AdditionalEvidenceNeeded +
          Environment.NewLine +
          LastAiAnalysis.Document.Disclaimer;

    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            Status = await _rescue.InspectAsync(_instance, CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = Status.Summary;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EnableAutosaveAsync()
    {
        var plan = _rescue.BuildEnableAutosavePlan(_instance);
        if (!_dialogs.Confirm(
                plan.Title,
                "将备份当前 Autosave 配置，并把 [Config] 下的 " +
                "Autosave Enabled 设置为 true。" +
                Environment.NewLine + Environment.NewLine +
                "需要先关闭所选实例，操作可在“备份与回滚”中撤销。是否继续？"))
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
            StatusText = $"Autosave 已启用；回滚 RunId：{result.RunId}";
            Status = await _rescue.InspectAsync(_instance, CancellationToken.None)
                .ConfigureAwait(true);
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
                "将安装或更新管理器自有 BepInEx 桥接。正式版会建立 Studio 心跳、" +
                "危险载入前检查点和本地事故证据，不加载外部代码。" +
                Environment.NewLine + Environment.NewLine +
                "需要关闭当前实例，操作可回滚。是否继续？"))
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
            StatusText = $"急救桥接已安装；回滚 RunId：{result.RunId}。请启动 Studio。";
            Status = await _rescue.InspectAsync(_instance, CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CreateCheckpointAsync()
    {
        if (!_dialogs.Confirm(
                "立即创建急救检查点",
                "将请求 Studio 在游戏主线程保存一个独立场景副本。" +
                "保存期间可能短暂停顿，不会覆盖当前场景。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var commandId = await _bridge.SendCommandAsync(
                    _instance,
                    BridgeCommandKind.CreateRescueCheckpoint,
                    CancellationToken.None,
                    "CharaStudio")
                .ConfigureAwait(true);
            StatusText = $"检查点命令已发送（{commandId[..8]}），等待 Studio 完成保存。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AcknowledgeIncidentAsync()
    {
        if (!_dialogs.Confirm(
                "确认事故已处理",
                "确认后不再显示本次异常结束/事故告警；事故证据、检查点与" +
                "恢复仓库都会保留，新的异常仍会照常记录。" +
                Environment.NewLine + Environment.NewLine +
                "是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var acknowledged = await _rescue.AcknowledgeIncidentAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = acknowledged
                ? "事故已确认，证据与恢复点已保留。"
                : "确认写入失败，请检查恢复仓库权限。";
            Status = await _rescue.InspectAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AnalyzeIncidentAsync()
    {
        var incidentPath = Status?.LatestIncidentPath;
        if (string.IsNullOrWhiteSpace(incidentPath))
        {
            throw new InvalidOperationException("没有可分析的事故证据。");
        }

        var preview = _incidentAi.BuildPreview(_instance, incidentPath);
        if (!_dialogs.Confirm(
                "Codex AI 分析 Studio 事故",
                $"即将分析：{preview.IncidentName}" +
                Environment.NewLine +
                $"事故类型：{preview.IncidentKind}" +
                Environment.NewLine +
                $"脱敏证据项：{preview.EvidenceItemCount:N0}，" +
                $"相关日志行：{preview.RelevantLogLineCount:N0}" +
                Environment.NewLine + Environment.NewLine +
                "仅把脱敏后的事故字段和错误文本发送给当前 AI 后端（Codex / DeepSeek）；" +
                "原始事故文件、转储、场景存档和绝对路径不会上传。" +
                Environment.NewLine +
                "AI 使用只读临时会话，不会自动执行修复。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "AI 正在分析事故证据…";
            LastAiAnalysis = await _incidentAi.AnalyzeAsync(
                    _instance,
                    incidentPath,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText =
                $"AI 分析完成：{LastAiAnalysis.Document.IncidentType}，" +
                $"置信度 {LastAiAnalysis.Document.Confidence}%；报告已保存。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenRecoveryFolder()
    {
        var path = Status?.RecoveryRoot;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _dialogs.ShowInfo(
                "恢复仓库",
                "恢复仓库尚未创建。安装桥接并启动一次 Studio 后会自动建立。");
            return;
        }

        _dialogs.OpenFolder(path!);
    }

    private void OpenIncidentFolder()
    {
        var path = Status?.LatestIncidentPath;
        var directory = string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory) &&
            Directory.Exists(directory))
        {
            _dialogs.OpenFolder(directory);
        }
    }

    private void OpenAiReport()
    {
        if (LastAiAnalysis is not null)
        {
            _dialogs.OpenFolder(LastAiAnalysis.ReportPath);
        }
    }

    private void NotifyStatusProperties()
    {
        foreach (var property in new[]
                 {
                     nameof(ProtectionTitle), nameof(ProtectionDetail),
                     nameof(AutosaveTitle), nameof(AutosaveDetail),
                     nameof(BridgeTitle), nameof(BridgeDetail),
                     nameof(CheckpointTitle), nameof(CheckpointDetail),
                     nameof(IncidentTitle), nameof(IncidentDetail),
                     nameof(CanAcknowledgeIncident),
                     nameof(BridgeActionText)
                 })
        {
            OnPropertyChanged(property);
        }

        UpdateCommands();
    }

    private void UpdateCommands()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        EnableAutosaveCommand.RaiseCanExecuteChanged();
        InstallBridgeCommand.RaiseCanExecuteChanged();
        CreateCheckpointCommand.RaiseCanExecuteChanged();
        OpenIncidentFolderCommand.RaiseCanExecuteChanged();
        AcknowledgeIncidentCommand.RaiseCanExecuteChanged();
        AnalyzeIncidentCommand.RaiseCanExecuteChanged();
        OpenAiReportCommand.RaiseCanExecuteChanged();
    }

    private void OnError(Exception exception)
    {
        StatusText = "工作室急救操作失败";
        _dialogs.ShowError("工作室急救", exception.Message);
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
}
