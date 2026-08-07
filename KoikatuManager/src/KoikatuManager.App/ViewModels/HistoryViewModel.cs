using System.Collections.ObjectModel;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class RunAiHistoryItemViewModel(RunAiAnalysisResult result) : ObservableObject
{
    public RunAiAnalysisResult Result { get; } = result;
    public string AnalysisId => Result.AnalysisId;
    public string RunId => Result.RunId;
    public string Label =>
        $"{Result.CompletedAt:yyyy-MM-dd HH:mm} · {Result.RunId} · " +
        $"{Truncate(Result.Document.Summary, 42)}";

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength
            ? value
            : value[..maximumLength] + "…";
}

public sealed class HistoryViewModel : ObservableObject
{
    private readonly IReportStore _reports;
    private readonly IRunAiAnalysisService _runAi;
    private readonly IOperationService _operations;
    private readonly IAiAnalysisHistoryStore _aiHistoryStore;
    private readonly IUserDialogService _dialogs;
    private RunAiAvailability _aiAvailability;
    private RunRecord? _selectedRun;
    private bool _isBusy;
    private bool _isAiHistoryLoading;
    private bool _aiHistoryLoaded;
    private GameInstanceId? _aiHistoryInstance;
    private string? _localAnalysisRunId;
    private RunLocalAnalysis? _localAnalysis;
    private RunLocalActionDraft? _selectedDraft;
    private RunAiAnalysisResult? _lastAiAnalysis;
    private IReadOnlyList<RunAiHistoryItemViewModel> _aiHistory =
        Array.Empty<RunAiHistoryItemViewModel>();
    private RunAiHistoryItemViewModel? _selectedAiHistory;

    public HistoryViewModel(
        IReportStore reports,
        IRunAiAnalysisService runAi,
        IOperationService operations,
        IAiAnalysisHistoryStore aiHistoryStore,
        IUserDialogService dialogs)
    {
        _reports = reports;
        _runAi = runAi;
        _operations = operations;
        _aiHistoryStore = aiHistoryStore;
        _dialogs = dialogs;
        _aiAvailability = runAi.GetAvailability();
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy, OnError);
        OpenCommand = new RelayCommand(OpenSelected, () => SelectedRun is not null);
        AnalyzeLocallyCommand = new AsyncRelayCommand(
            AnalyzeLocallyAsync,
            () => SelectedRun is not null && !IsBusy,
            OnError);
        PreviewCommand = new AsyncRelayCommand(
            PreviewAsync,
            () => SelectedRun is not null && !IsBusy,
            OnError);
        AnalyzeAiCommand = new AsyncRelayCommand(
            AnalyzeAiAsync,
            () => SelectedRun is not null && !IsBusy && _aiAvailability.IsAvailable,
            OnError);
        ExecuteDraftCommand = new AsyncRelayCommand(
            ExecuteDraftAsync,
            () => SelectedDraft is not null && !IsBusy,
            OnError);
        RefreshAiHistoryCommand = new AsyncRelayCommand(
            () => LoadAiHistoryAsync(force: true),
            () => !_isAiHistoryLoading,
            OnError);
        OpenAiReportCommand = new RelayCommand(
            OpenAiReport,
            () => LastAiAnalysis is not null);
    }

    public ObservableCollection<RunRecord> Runs { get; } = new();
    public ObservableCollection<RunLocalAnalysisGroup> LocalGroups { get; } = new();
    public ObservableCollection<RunLocalActionDraft> ActionDrafts { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand OpenCommand { get; }
    public AsyncRelayCommand AnalyzeLocallyCommand { get; }
    public AsyncRelayCommand PreviewCommand { get; }
    public AsyncRelayCommand AnalyzeAiCommand { get; }
    public AsyncRelayCommand ExecuteDraftCommand { get; }
    public AsyncRelayCommand RefreshAiHistoryCommand { get; }
    public RelayCommand OpenAiReportCommand { get; }

    public RunRecord? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (!SetProperty(ref _selectedRun, value))
            {
                return;
            }

            OpenCommand.RaiseCanExecuteChanged();
            AnalyzeLocallyCommand.RaiseCanExecuteChanged();
            PreviewCommand.RaiseCanExecuteChanged();
            AnalyzeAiCommand.RaiseCanExecuteChanged();
            ExecuteDraftCommand.RaiseCanExecuteChanged();
            if (value is not null)
            {
                var instance = value.Instance;
                if (_aiHistoryInstance != instance)
                {
                    _ = LoadAiHistoryAsync(force: true);
                }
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
                RefreshCommand.RaiseCanExecuteChanged();
                AnalyzeLocallyCommand.RaiseCanExecuteChanged();
                PreviewCommand.RaiseCanExecuteChanged();
                AnalyzeAiCommand.RaiseCanExecuteChanged();
                ExecuteDraftCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string LocalSummaryText { get; private set; } =
        "选择一条运行记录后，点击“本地规则归并”查看按规则合并的问题与可执行修复计划。";

    public RunLocalActionDraft? SelectedDraft
    {
        get => _selectedDraft;
        set
        {
            if (SetProperty(ref _selectedDraft, value))
            {
                ExecuteDraftCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string AiAvailabilityText => _aiAvailability.Status;

    public void RefreshAiAvailability()
    {
        _aiAvailability = _runAi.GetAvailability();
        OnPropertyChanged(nameof(AiAvailabilityText));
        AnalyzeAiCommand.RaiseCanExecuteChanged();
    }

    public RunAiAnalysisResult? LastAiAnalysis
    {
        get => _lastAiAnalysis;
        private set
        {
            if (SetProperty(ref _lastAiAnalysis, value))
            {
                OpenAiReportCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(AiSummary));
                OnPropertyChanged(nameof(AiCauseText));
                OnPropertyChanged(nameof(AiFindingsText));
                OnPropertyChanged(nameof(AiActionsText));
                OnPropertyChanged(nameof(AiDisclaimer));
            }
        }
    }

    public string AiSummary => LastAiAnalysis is null
        ? "尚未生成 AI 分析；运行记录会先经过本地规则归并和脱敏预览。"
        : LastAiAnalysis.Document.Summary;

    public string AiCauseText => LastAiAnalysis is null
        ? string.Empty
        : $"类型：{LastAiAnalysis.Document.RunType}　" +
          $"置信度：{LastAiAnalysis.Document.Confidence}%\n" +
          $"可能原因：{LastAiAnalysis.Document.LikelyCause}";

    public string AiFindingsText => LastAiAnalysis is null
        ? string.Empty
        : LastAiAnalysis.Document.Findings.Count == 0
            ? "没有拆分出的独立判断。"
            : string.Join(
                Environment.NewLine + Environment.NewLine,
                LastAiAnalysis.Document.Findings.Select(item =>
                    $"[{item.Severity}] {item.Title}\n证据：{item.Evidence}\n理由：{item.Reason}"));

    public string AiActionsText => LastAiAnalysis is null
        ? string.Empty
        : LastAiAnalysis.Document.RecommendedActions.Count == 0
            ? "没有给出处置建议。"
            : string.Join(
                Environment.NewLine + Environment.NewLine,
                LastAiAnalysis.Document.RecommendedActions.Select(item =>
                    $"{item.Order}. {item.Action}" +
                    (string.IsNullOrWhiteSpace(item.DraftId)
                        ? string.Empty
                        : $"（对应本地计划：{item.DraftId}）") +
                    $"\n预期结果：{item.ExpectedResult}；风险：{item.Risk}" +
                    $"\n回滚触发条件：{item.RollbackTrigger}"));

    public string AiDisclaimer => LastAiAnalysis is null
        ? string.Empty
        : string.Join(
            Environment.NewLine,
            new[]
            {
                LastAiAnalysis.Document.SafeRepairBoundaries,
                LastAiAnalysis.Document.AdditionalEvidenceNeeded,
                LastAiAnalysis.Document.Disclaimer
            }.Where(line => !string.IsNullOrWhiteSpace(line)));

    public IReadOnlyList<RunAiHistoryItemViewModel> AiHistory
    {
        get => _aiHistory;
        private set
        {
            if (SetProperty(ref _aiHistory, value))
            {
                OnPropertyChanged(nameof(HasAiHistory));
            }
        }
    }

    public bool HasAiHistory => AiHistory.Count > 0;

    public RunAiHistoryItemViewModel? SelectedAiHistory
    {
        get => _selectedAiHistory;
        set
        {
            if (!SetProperty(ref _selectedAiHistory, value))
            {
                return;
            }

            LastAiAnalysis = value?.Result;
        }
    }

    public async Task RefreshAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => RefreshAsync())
                .Task
                .Unwrap();
            return;
        }

        IsBusy = true;
        try
        {
            var selectedRunId = SelectedRun?.RunId;
            var records = await _reports.ListRunsAsync(null, CancellationToken.None)
                .ConfigureAwait(true);
            Runs.Clear();
            foreach (var record in records)
            {
                Runs.Add(record);
            }

            if (selectedRunId is not null)
            {
                SelectedRun = Runs.FirstOrDefault(item =>
                    item.RunId.Equals(selectedRunId, StringComparison.Ordinal));
            }

            if (_localAnalysisRunId is not null &&
                SelectedRun is not null &&
                _localAnalysisRunId.Equals(
                    SelectedRun.RunId,
                    StringComparison.Ordinal))
            {
                await AnalyzeLocallyAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AnalyzeLocallyAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => AnalyzeLocallyAsync())
                .Task
                .Unwrap();
            return;
        }

        var run = SelectedRun;
        if (run is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var analysis = await _runAi.AnalyzeLocallyAsync(
                    run.Instance,
                    run.RunId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _localAnalysis = analysis;
            _localAnalysisRunId = run.RunId;
            LocalGroups.Clear();
            foreach (var group in analysis.Groups)
            {
                LocalGroups.Add(group);
            }

            ActionDrafts.Clear();
            foreach (var draft in analysis.ActionDrafts)
            {
                ActionDrafts.Add(draft);
            }

            SelectedDraft = ActionDrafts.FirstOrDefault();
            LocalSummaryText = analysis.Summary;
            OnPropertyChanged(nameof(LocalSummaryText));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task PreviewAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => PreviewAsync())
                .Task
                .Unwrap();
            return;
        }

        var run = SelectedRun;
        if (run is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var preview = await _runAi.BuildPreviewAsync(
                    run.Instance,
                    run.RunId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            const int displayLimit = 12_000;
            var evidence = preview.RedactedEvidence.Length <= displayLimit
                ? preview.RedactedEvidence
                : preview.RedactedEvidence[..displayLimit] +
                  Environment.NewLine + "[预览已截断]";
            _dialogs.ShowInfo(
                "脱敏证据预览",
                preview.LocalSummary +
                Environment.NewLine + Environment.NewLine +
                $"脱敏证据项：{preview.EvidenceItemCount}，" +
                $"相关规则条数：{preview.RelevantFindingCount:N0}" +
                Environment.NewLine + Environment.NewLine +
                evidence);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AnalyzeAiAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => AnalyzeAiAsync())
                .Task
                .Unwrap();
            return;
        }

        var run = SelectedRun;
        if (run is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var preview = await _runAi.BuildPreviewAsync(
                    run.Instance,
                    run.RunId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            if (!_dialogs.Confirm(
                    "确认发送 AI 分析",
                    $"即将分析运行记录 {preview.RunId}（{run.Instance}）。" +
                    Environment.NewLine +
                    $"本地归并摘要：{preview.LocalSummary}" +
                    Environment.NewLine + Environment.NewLine +
                    $"脱敏证据项：{preview.EvidenceItemCount}，" +
                    $"相关规则条数：{preview.RelevantFindingCount:N0}。" +
                    Environment.NewLine +
                    "仅发送脱敏后的 JSON 与本地归并摘要；AI 处于只读沙箱，不能修改或下载任何文件。"))
            {
                return;
            }

            var result = await _runAi.AnalyzeAsync(
                    run.Instance,
                    run.RunId,
                    CancellationToken.None)
                .ConfigureAwait(true);
            LastAiAnalysis = result;
            _dialogs.ShowInfo(
                "AI 分析完成",
                $"类型：{result.Document.RunType}；置信度 {result.Document.Confidence}%。" +
                Environment.NewLine +
                $"报告已保存：{result.ReportPath}");
            await LoadAiHistoryAsync(force: true).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ExecuteDraftAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => ExecuteDraftAsync())
                .Task
                .Unwrap();
            return;
        }

        var run = SelectedRun;
        var draft = SelectedDraft;
        if (run is null || draft is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var plan = _runAi.BuildPlan(
                run.Instance,
                run.RunId,
                draft);
            var details = string.Join(
                Environment.NewLine,
                plan.Steps.Select(step =>
                    $"{step.Description}\n  {step.SourcePath} → {step.DestinationPath}"));
            if (!_dialogs.Confirm(
                    $"确认执行：{draft.Title}",
                    $"运行记录：{run.RunId}（{run.Instance}）" +
                    Environment.NewLine + Environment.NewLine +
                    details +
                    Environment.NewLine + Environment.NewLine +
                    "执行前会备份并记录 SHA-256；可在“备份与回滚”中无覆盖回滚。"))
            {
                return;
            }

            var result = await _operations.ExecuteAsync(
                    plan,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _dialogs.ShowInfo(
                "修复计划已执行",
                $"RunId：{result.RunId}；备份 {result.Backups.Count} 个文件。" +
                Environment.NewLine +
                "可在“备份与回滚”查看本次记录并执行回滚。");
            await RefreshAsync().ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadAiHistoryAsync(bool force = false)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher
                .InvokeAsync(() => LoadAiHistoryAsync(force))
                .Task
                .Unwrap();
            return;
        }

        var instance = SelectedRun?.Instance ?? _aiHistoryInstance;
        if (!instance.HasValue ||
            _isAiHistoryLoading ||
            (!force && _aiHistoryLoaded && _aiHistoryInstance == instance))
        {
            return;
        }

        _isAiHistoryLoading = true;
        RefreshAiHistoryCommand.RaiseCanExecuteChanged();
        try
        {
            var selectedId = SelectedAiHistory?.AnalysisId;
            var results = await _aiHistoryStore.LoadRunHistoryAsync(
                    instance.Value,
                    CancellationToken.None)
                .ConfigureAwait(true);
            _aiHistoryInstance = instance;
            _aiHistoryLoaded = true;
            AiHistory = results
                .Select(item => new RunAiHistoryItemViewModel(item))
                .ToArray();
            SelectedAiHistory = string.IsNullOrWhiteSpace(selectedId)
                ? AiHistory.FirstOrDefault()
                : AiHistory.FirstOrDefault(item =>
                    item.AnalysisId.Equals(selectedId, StringComparison.Ordinal))
                  ?? AiHistory.FirstOrDefault();
        }
        finally
        {
            _isAiHistoryLoading = false;
            RefreshAiHistoryCommand.RaiseCanExecuteChanged();
        }
    }

    private void OpenSelected()
    {
        if (SelectedRun is not null)
        {
            _dialogs.OpenFolder(SelectedRun.ReportPath);
        }
    }

    private void OpenAiReport()
    {
        if (LastAiAnalysis is not null)
        {
            _dialogs.OpenFolder(LastAiAnalysis.ReportPath);
        }
    }

    private void OnError(Exception exception) =>
        _dialogs.ShowError("运行记录分析失败", exception.Message);
}
