using System.IO;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class BepInExComponentItemViewModel(
    BepInExComponentStatus component)
{
    public string Name => component.Name;
    public string State => component.Present ? "正常" : "缺失";
    public string Detail => component.Detail;
    public bool Present => component.Present;
}

public sealed class BepInExManagerViewModel : ObservableObject, IDisposable
{
    private readonly IBepInExService _bepinEx;
    private readonly IOperationService _operations;
    private readonly IGameInstanceService _instances;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private GameInstanceId _instance;
    private BepInExEnvironmentStatus? _snapshot;
    private BepInExKitStatus? _kit;
    private OperationPlan? _installPlan;
    private bool _isBusy;
    private bool _isActive;
    private string _statusText = "BepInEx 页面尚未加载。";

    public BepInExManagerViewModel(
        IBepInExService bepinEx,
        IOperationService operations,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _bepinEx = bepinEx;
        _operations = operations;
        _instances = instances;
        _dialogs = dialogs;
        _instance = initialInstance;

        RefreshCommand = new AsyncRelayCommand(
            RefreshAsync,
            () => !IsBusy,
            OnError);
        InstallCommand = new AsyncRelayCommand(
            InstallAsync,
            () => !IsBusy && CanInstall,
            OnError);
        OpenKitFolderCommand = new RelayCommand(
            OpenKitFolder,
            () => Kit is not null && Directory.Exists(Kit.KitRoot));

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
    public AsyncRelayCommand InstallCommand { get; }
    public RelayCommand OpenKitFolderCommand { get; }

    public BepInExEnvironmentStatus? Snapshot
    {
        get => _snapshot;
        private set
        {
            if (SetProperty(ref _snapshot, value))
            {
                OnPropertyChanged(nameof(HealthTitle));
                OnPropertyChanged(nameof(HealthDetail));
                OnPropertyChanged(nameof(Components));
                OnPropertyChanged(nameof(Issues));
                OnPropertyChanged(nameof(IssuesEmptyText));
                InstallCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public BepInExKitStatus? Kit
    {
        get => _kit;
        private set
        {
            if (SetProperty(ref _kit, value))
            {
                OnPropertyChanged(nameof(KitTitle));
                OnPropertyChanged(nameof(KitDetail));
                OnPropertyChanged(nameof(InstallSummary));
                InstallCommand.RaiseCanExecuteChanged();
                OpenKitFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<BepInExComponentItemViewModel> Components =>
        Snapshot?.Components
            .Select(component => new BepInExComponentItemViewModel(component))
            .ToArray()
        ?? Array.Empty<BepInExComponentItemViewModel>();

    public IReadOnlyList<string> Issues =>
        Snapshot?.Issues ?? Array.Empty<string>();

    public string IssuesEmptyText => Issues.Count == 0
        ? "没有发现问题，环境组件完整。"
        : string.Empty;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                InstallCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string HealthTitle => Snapshot is null
        ? "未检测"
        : Snapshot.Healthy
            ? "BepInEx 环境正常"
            : "BepInEx 环境异常";

    public string HealthDetail
    {
        get
        {
            var snapshot = Snapshot;
            if (snapshot is null)
            {
                return "等待检测。";
            }

            var version = snapshot.HasBepInExFolder
                ? $"当前版本：{snapshot.Version ?? "未知"}"
                : "当前未安装 BepInEx。";
            return string.Join(
                Environment.NewLine,
                new[] { version }
                    .Concat(snapshot.Issues)
                    .Distinct());
        }
    }

    public string KitTitle => Kit?.Complete == true
        ? $"内置套件就绪（BepInEx {Kit.BepInExVersion}）"
        : "内置套件不完整";

    public string KitDetail => Kit is null
        ? "等待检测。"
        : $"套件版本：{Kit.KitVersion}　所在目录：{Kit.KitRoot}" +
          (Kit.Complete
              ? string.Empty
              : Environment.NewLine +
                "缺失：" + string.Join("、", Kit.MissingFiles.Take(5)) +
                (Kit.CorruptFiles.Count > 0
                    ? Environment.NewLine +
                      "校验失败：" + string.Join("、", Kit.CorruptFiles.Take(5))
                    : string.Empty));

    public string InstallSummary
    {
        get
        {
            if (Kit?.Complete != true)
            {
                return "内置套件未就绪，暂不能安装。";
            }

            var plan = _installPlan;
            if (plan is null)
            {
                return "检测后将显示安装计划。";
            }

            var newFiles = plan.Steps.Count(step =>
                step.Kind == OperationKind.CopyFile);
            var updatedFiles = plan.Steps.Count(step =>
                step.Kind == OperationKind.ReplaceFile);
            if (newFiles == 0 && updatedFiles == 0)
            {
                return "当前环境已经与内置套件一致，无需改动。";
            }

            return $"将安装 {newFiles:N0} 个新文件、更新 {updatedFiles:N0} 个文件；" +
                   "现有插件、配置、MOD 不会被删除。";
        }
    }

    public bool CanInstall => Kit?.Complete == true;

    public void Activate()
    {
        _isActive = true;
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
            StatusText = "正在检测 BepInEx 环境…";
            var kit = await _bepinEx.GetKitStatusAsync(CancellationToken.None)
                .ConfigureAwait(true);
            Kit = kit;
            var snapshot = await _bepinEx.InspectAsync(
                    _instance,
                    CancellationToken.None)
                .ConfigureAwait(true);
            Snapshot = snapshot;
            if (kit.Complete)
            {
                _installPlan = _bepinEx.BuildInstallPlan(_instance);
                OnPropertyChanged(nameof(InstallSummary));
            }

            StatusText = snapshot.Healthy
                ? $"检测完成：BepInEx {snapshot.Version ?? "版本未知"} 环境正常。" +
                  (kit.Complete
                      ? $" 内置套件 {kit.KitVersion} 可用。"
                      : string.Empty)
                : $"检测完成：发现 {snapshot.Issues.Count:N0} 个环境问题。" +
                  (kit.Complete
                      ? " 可以使用内置套件一键修复。"
                      : " 内置套件不完整，请重新安装管理器。");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task InstallAsync()
    {
        if (!CanInstall || IsBusy)
        {
            return;
        }

        if (_instances.IsGameRunning(_instance))
        {
            _dialogs.ShowError(
                "BepInEx 安装",
                "请先关闭该实例的 Koikatu / CharaStudio，再安装或修复 BepInEx。");
            return;
        }

        var plan = _bepinEx.BuildInstallPlan(_instance);
        _installPlan = plan;
        OnPropertyChanged(nameof(InstallSummary));
        var message =
            "将使用内置 Koikatu BepInEx 套件安装/修复当前实例：" +
            Environment.NewLine + Environment.NewLine +
            InstallSummary +
            Environment.NewLine + Environment.NewLine +
            "操作前会备份将被替换的文件；失败自动回滚，完成后可在“备份与回滚”恢复。" +
            Environment.NewLine +
            "不会删除现有插件、配置、翻译或 MOD。是否继续？";
        if (!_dialogs.Confirm("安装 / 修复 BepInEx", message))
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "正在应用 BepInEx 套件…";
            var result = await _operations.ExecuteAsync(
                    plan,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = $"BepInEx 安装完成；RunId：{result.RunId}";
            _dialogs.ShowInfo(
                "BepInEx 安装完成",
                $"已按内置套件安装/更新 {plan.Steps.Count:N0} 个文件。{Environment.NewLine}" +
                "下次启动 Koikatu / CharaStudio 时会加载完整 BepInEx 环境。");
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    private void OpenKitFolder()
    {
        if (Kit is not null)
        {
            _dialogs.OpenFolder(Kit.KitRoot);
        }
    }

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        Snapshot = null;
        Kit = null;
        _installPlan = null;
        StatusText = "实例已切换。";
        if (_isActive)
        {
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    private void OnError(Exception exception)
    {
        StatusText = "BepInEx 操作失败。";
        _dialogs.ShowError("BepInEx 环境", exception.Message);
    }

    public void Dispose()
    {
        _isActive = false;
        _instanceSubscription.Dispose();
    }
}
