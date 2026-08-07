using System.Collections.ObjectModel;
using System.IO;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class RestoreViewModel : ObservableObject
{
    private readonly IReportStore _reports;
    private readonly IToolRegistry _tools;
    private readonly IRestoreService _restore;
    private readonly IUserDialogService _dialogs;
    private RunRecord? _selectedRun;
    private bool _isBusy;
    private string _statusText = "选择包含修复动作的运行记录。";

    public RestoreViewModel(
        IReportStore reports,
        IToolRegistry tools,
        IRestoreService restore,
        IUserDialogService dialogs)
    {
        _reports = reports;
        _tools = tools;
        _restore = restore;
        _dialogs = dialogs;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy, OnError);
        RestoreCommand = new AsyncRelayCommand(RestoreSelectedAsync, CanRestore, OnError);
        OpenCommand = new RelayCommand(OpenSelected, () => SelectedRun is not null);
    }

    public ObservableCollection<RunRecord> Runs { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand RestoreCommand { get; }
    public RelayCommand OpenCommand { get; }

    public RunRecord? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (SetProperty(ref _selectedRun, value))
            {
                RestoreCommand.RaiseCanExecuteChanged();
                OpenCommand.RaiseCanExecuteChanged();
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
                RestoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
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
            var previousRunId = SelectedRun?.RunId;
            var records = await _reports.ListRunsAsync(null, CancellationToken.None).ConfigureAwait(true);
            Runs.Clear();
            foreach (var record in records.Where(record => record.AppliedCount > 0))
            {
                Runs.Add(record);
            }
            SelectedRun = Runs.FirstOrDefault(record =>
                              record.RunId.Equals(
                                  previousRunId,
                                  StringComparison.OrdinalIgnoreCase))
                          ?? Runs.FirstOrDefault();
            StatusText = Runs.Count == 0
                ? "当前没有可回滚的修复记录。"
                : $"找到 {Runs.Count} 条修复记录；已选中最新记录 {SelectedRun!.RunId}。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreSelectedAsync()
    {
        var selectedRun = SelectedRun;
        if (selectedRun is null ||
            !_dialogs.Confirm(
                "确认回滚",
                $"将回滚运行 {selectedRun.RunId} 的修复。" +
                $"{Environment.NewLine}实例：{selectedRun.Instance}" +
                $"{Environment.NewLine}时间：{selectedRun.StartedAt:yyyy-MM-dd HH:mm:ss}" +
                $"{Environment.NewLine}动作数：{selectedRun.AppliedCount}" +
                $"{Environment.NewLine}{Environment.NewLine}" +
                "恢复前会同时校验当前文件和更新前备份的 SHA-256；" +
                "发现后来改动或备份损坏时绝不覆盖。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        StatusText = "正在校验并回滚…";
        try
        {
            var managedManifest = Path.Combine(
                _reports.GetRunDirectory(selectedRun.Instance, selectedRun.RunId),
                "operation-manifest.json");
            if (File.Exists(managedManifest))
            {
                var result = await _restore.RestoreRunAsync(
                        selectedRun.Instance,
                        selectedRun.RunId,
                        confirmed: true,
                        CancellationToken.None)
                    .ConfigureAwait(true);
                await RefreshAsync().ConfigureAwait(true);
                StatusText =
                    $"回滚完成：{selectedRun.RunId}；已恢复 {result.Backups.Count:N0} 项并生成恢复凭据。";
                _dialogs.ShowInfo(
                    "回滚完成",
                    $"已恢复运行 {selectedRun.RunId} 的更新前备份。" +
                    $"{Environment.NewLine}恢复项：{result.Backups.Count:N0}" +
                    $"{Environment.NewLine}{Environment.NewLine}" +
                    "该记录已从“可回滚”列表移除，恢复凭据保存在原 RunId 目录。");
            }
            else
            {
                var adapter = _tools.GetRequired("auto-repair");
                var result = await adapter.ExecuteAsync(
                    new ToolRequest(
                        "Restore",
                        selectedRun.Instance,
                        selectedRun.Application,
                        new Dictionary<string, string> { ["RunId"] = selectedRun.RunId }),
                    null,
                    CancellationToken.None).ConfigureAwait(true);
                StatusText = result.ExitCode == 0 ? "回滚完成。" : "回滚被安全检查阻止。";
                if (result.ExitCode != 0)
                {
                    _dialogs.ShowError(
                        "回滚未完成",
                        string.Join(Environment.NewLine, result.Messages));
                }
                await RefreshAsync().ConfigureAwait(true);
                StatusText = result.ExitCode == 0
                    ? $"回滚完成：{selectedRun.RunId}。"
                    : $"回滚未完成：{selectedRun.RunId}；请查看错误详情。";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRestore() => !IsBusy && SelectedRun is not null;

    private void OpenSelected()
    {
        if (SelectedRun is not null)
        {
            _dialogs.OpenFolder(SelectedRun.ReportPath);
        }
    }

    private void OnError(Exception exception)
    {
        StatusText = "操作失败。";
        _dialogs.ShowError("备份与回滚", exception.Message);
        IsBusy = false;
    }
}
