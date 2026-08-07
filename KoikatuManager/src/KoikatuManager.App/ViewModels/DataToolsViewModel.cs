using System.IO;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed record InstanceOptionViewModel(
    GameInstanceId Id,
    string Label);

public sealed class DataToolsViewModel : ObservableObject, IDisposable
{
    private readonly IInstanceDataToolsService _dataTools;
    private readonly IOperationService _operations;
    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private GameInstanceId _targetInstance;
    private GameInstanceId _sourceInstance = GameInstanceId.Legacy;
    private string _linkFolder = "MaterialEditor";
    private MmdPlaylistInspection? _mmdInspection;
    private UserDataLinkInspection? _linkInspection;
    private StilettoSyncInspection? _stilettoInspection;
    private ReShadeDedupeInspection? _dedupeInspection;
    private string _mmdStatus = "尚未检查";
    private string _linkStatus = "尚未检查";
    private string _stilettoStatus = "尚未检查";
    private string _dedupeStatus = "尚未检查";

    public DataToolsViewModel(
        IInstanceDataToolsService dataTools,
        IOperationService operations,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _dataTools = dataTools;
        _operations = operations;
        _instances = instances;
        _events = events;
        _dialogs = dialogs;
        _targetInstance = initialInstance;
        InstanceOptions = instances.GetAll()
            .Select(descriptor => new InstanceOptionViewModel(
                descriptor.Id,
                $"{descriptor.DisplayName}（{descriptor.RootPath}）"))
            .ToArray();
        if (!InstanceOptions.Any(option => option.Id == _sourceInstance) &&
            InstanceOptions.Count > 0)
        {
            _sourceInstance = InstanceOptions[0].Id;
        }

        LinkFolderOptions = new[] { "MaterialEditor", "Overlays" };
        InspectMmdCommand = new AsyncRelayCommand(
            InspectMmdAsync,
            onError: ShowError);
        ApplyMmdCommand = new AsyncRelayCommand(
            ApplyMmdAsync,
            onError: ShowError);
        InspectLinkCommand = new AsyncRelayCommand(
            InspectLinkAsync,
            onError: ShowError);
        ApplyLinkCommand = new AsyncRelayCommand(
            ApplyLinkAsync,
            onError: ShowError);
        InspectStilettoCommand = new AsyncRelayCommand(
            InspectStilettoAsync,
            onError: ShowError);
        ApplyStilettoCommand = new AsyncRelayCommand(
            ApplyStilettoAsync,
            onError: ShowError);
        InspectDedupeCommand = new AsyncRelayCommand(
            InspectDedupeAsync,
            onError: ShowError);
        ApplyDedupeCommand = new AsyncRelayCommand(
            ApplyDedupeAsync,
            onError: ShowError);
        _instanceSubscription = events.Subscribe<InstanceChangedEvent>(changed =>
        {
            TargetInstance = changed.Instance.Id;
            return Task.CompletedTask;
        });
    }

    public IReadOnlyList<InstanceOptionViewModel> InstanceOptions { get; }
    public IReadOnlyList<string> LinkFolderOptions { get; }

    public GameInstanceId TargetInstance
    {
        get => _targetInstance;
        set
        {
            if (!SetProperty(ref _targetInstance, value))
            {
                return;
            }

            ClearInspections();
        }
    }

    public GameInstanceId SourceInstance
    {
        get => _sourceInstance;
        set
        {
            if (!SetProperty(ref _sourceInstance, value))
            {
                return;
            }

            ClearInspections();
        }
    }

    public string LinkFolder
    {
        get => _linkFolder;
        set
        {
            if (!SetProperty(ref _linkFolder, value))
            {
                return;
            }

            _linkInspection = null;
            LinkStatus = "尚未检查";
        }
    }

    public string MmdStatus
    {
        get => _mmdStatus;
        private set => SetProperty(ref _mmdStatus, value);
    }

    public string LinkStatus
    {
        get => _linkStatus;
        private set => SetProperty(ref _linkStatus, value);
    }

    public string StilettoStatus
    {
        get => _stilettoStatus;
        private set => SetProperty(ref _stilettoStatus, value);
    }

    public string DedupeStatus
    {
        get => _dedupeStatus;
        private set => SetProperty(ref _dedupeStatus, value);
    }

    public AsyncRelayCommand InspectMmdCommand { get; }
    public AsyncRelayCommand ApplyMmdCommand { get; }
    public AsyncRelayCommand InspectLinkCommand { get; }
    public AsyncRelayCommand ApplyLinkCommand { get; }
    public AsyncRelayCommand InspectStilettoCommand { get; }
    public AsyncRelayCommand ApplyStilettoCommand { get; }
    public AsyncRelayCommand InspectDedupeCommand { get; }
    public AsyncRelayCommand ApplyDedupeCommand { get; }

    private async Task InspectMmdAsync()
    {
        _mmdInspection = await _dataTools.InspectMmdPlaylistAsync(
                SourceInstance,
                TargetInstance,
                CancellationToken.None)
            .ConfigureAwait(true);
        var inspection = _mmdInspection;
        MmdStatus =
            $"源播放列表：{inspection.SourcePlaylistPath}{Environment.NewLine}" +
            $"目标位置：{inspection.DestinationPlaylistPath}{Environment.NewLine}" +
            $"舞曲数：{inspection.DanceCount}；源存在：{inspection.SourcePlaylistExists}；" +
            $"目标存在：{inspection.DestinationPlaylistExists}{Environment.NewLine}" +
            $"目标默认列表：{inspection.DestinationConfiguredDefaultList ?? "（空）"}";
    }

    private async Task ApplyMmdAsync()
    {
        if (_mmdInspection is null)
        {
            await InspectMmdAsync().ConfigureAwait(true);
        }

        if (_mmdInspection is null)
        {
            return;
        }

        var plan = _dataTools.BuildMmdPlaylistPlan(
            SourceInstance,
            TargetInstance,
            _mmdInspection);
        if (!_dialogs.Confirm(
                "迁移 MMD 播放列表",
                $"将 {plan.Steps.Count} 个步骤应用到目标实例，是否继续？"))
        {
            return;
        }

        var result = await _operations.ExecuteAsync(
                plan,
                true,
                CancellationToken.None)
            .ConfigureAwait(true);
        MmdStatus = "已应用：" + string.Join("；", result.Messages) +
                    Environment.NewLine + "RunId：" + result.RunId;
    }

    private async Task InspectLinkAsync()
    {
        _linkInspection = await _dataTools.InspectUserDataLinkAsync(
                TargetInstance,
                SourceInstance,
                LinkFolder,
                CancellationToken.None)
            .ConfigureAwait(true);
        var inspection = _linkInspection;
        LinkStatus =
            $"源目录：{inspection.SourceFolderPath}（存在：{inspection.SourceExists}）" +
            Environment.NewLine +
            $"目标目录：{inspection.DestinationFolderPath}" +
            Environment.NewLine +
            (inspection.DestinationIsLink
                ? $"已链接 → {inspection.LinkTarget}"
                : inspection.DestinationExists
                    ? "目标为真实目录，将先移入隔离区再创建链接"
                    : "目标目录不存在，将直接创建链接");
    }

    private async Task ApplyLinkAsync()
    {
        if (_linkInspection is null)
        {
            await InspectLinkAsync().ConfigureAwait(true);
        }

        if (_linkInspection is null)
        {
            return;
        }

        var plan = _dataTools.BuildUserDataLinkPlan(
            TargetInstance,
            SourceInstance,
            _linkInspection);
        if (!_dialogs.Confirm(
                "创建目录链接",
                $"将 {LinkFolder} 链接到源实例；原目录会移入隔离区保留。是否继续？"))
        {
            return;
        }

        var result = await _operations.ExecuteAsync(
                plan,
                true,
                CancellationToken.None)
            .ConfigureAwait(true);
        LinkStatus = "已应用：" + string.Join("；", result.Messages) +
                     Environment.NewLine + "RunId：" + result.RunId;
    }

    private async Task InspectStilettoAsync()
    {
        _stilettoInspection = await _dataTools.InspectStilettoAsync(
                SourceInstance,
                TargetInstance,
                CancellationToken.None)
            .ConfigureAwait(true);
        var inspection = _stilettoInspection;
        StilettoStatus =
            $"_flags.txt 一致：{inspection.FlagsIdentical}" +
            Environment.NewLine +
            $"待复制：{inspection.FilesToCopy.Count} 个；待覆盖：{inspection.FilesToReplace.Count} 个";
    }

    private async Task ApplyStilettoAsync()
    {
        if (_stilettoInspection is null)
        {
            await InspectStilettoAsync().ConfigureAwait(true);
        }

        if (_stilettoInspection is null)
        {
            return;
        }

        var plan = _dataTools.BuildStilettoSyncPlan(
            SourceInstance,
            TargetInstance,
            _stilettoInspection);
        if (!_dialogs.Confirm(
                "同步 Stiletto 高跟数据",
                $"将 {plan.Steps.Count} 个高跟数据文件按源实例版本同步，是否继续？"))
        {
            return;
        }

        var result = await _operations.ExecuteAsync(
                plan,
                true,
                CancellationToken.None)
            .ConfigureAwait(true);
        StilettoStatus = "已应用：" + string.Join("；", result.Messages) +
                         Environment.NewLine + "RunId：" + result.RunId;
    }

    private async Task InspectDedupeAsync()
    {
        _dedupeInspection = await _dataTools.InspectReShadeDedupeAsync(
                TargetInstance,
                CancellationToken.None)
            .ConfigureAwait(true);
        var inspection = _dedupeInspection;
        var removed = inspection.Groups.Sum(group => group.Removed.Count);
        DedupeStatus =
            $"效果总数：{inspection.TotalEffects}；重复组：{inspection.DuplicateGroups}；" +
            $"将移除旧副本：{removed} 个" +
            Environment.NewLine +
            string.Join(
                Environment.NewLine,
                inspection.Groups.Take(8).Select(group =>
                    $"保留 {group.Kept.RelativePath}，移除 {group.Removed.Count} 份"));
    }

    private async Task ApplyDedupeAsync()
    {
        if (_dedupeInspection is null)
        {
            await InspectDedupeAsync().ConfigureAwait(true);
        }

        if (_dedupeInspection is null)
        {
            return;
        }

        var plan = _dataTools.BuildReShadeDedupePlan(
            TargetInstance,
            _dedupeInspection);
        if (!_dialogs.Confirm(
                "ReShade 效果查重",
                $"将 {plan.Steps.Count} 个旧副本移入隔离区，只保留新版。是否继续？"))
        {
            return;
        }

        var result = await _operations.ExecuteAsync(
                plan,
                true,
                CancellationToken.None)
            .ConfigureAwait(true);
        DedupeStatus = "已应用：" + string.Join("；", result.Messages) +
                       Environment.NewLine + "RunId：" + result.RunId;
    }

    private void ClearInspections()
    {
        _mmdInspection = null;
        _linkInspection = null;
        _stilettoInspection = null;
        _dedupeInspection = null;
        MmdStatus = "尚未检查";
        LinkStatus = "尚未检查";
        StilettoStatus = "尚未检查";
        DedupeStatus = "尚未检查";
    }

    private void ShowError(Exception exception) =>
        _dialogs.ShowError("数据整理", exception.Message);

    public void Dispose() => _instanceSubscription.Dispose();
}
