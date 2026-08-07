using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class InstanceLinkRowViewModel(
    InstanceDataLinkInspection inspection) : ObservableObject
{
    public InstanceDataLinkInspection Inspection { get; } = inspection;
    public string InstanceLabel => Inspection.Instance.ToString();
    public string InstanceRoot => Inspection.InstanceRoot;
    public string CharaState => StateOf("chara");
    public string CoordinateState => StateOf("coordinate");
    public string PoseState => StateOf(@"studio\pose");
    public string SceneState => StateOf(@"studio\scene");
    public string DataCountText =>
        $"女性 {Inspection.FemaleCount:N0} / 男性 {Inspection.MaleCount:N0} / " +
        $"场景 {Inspection.SceneCount:N0}";
    public string BackupText =>
        Inspection.Links.Any(link => link.PreservedExists) ? "存在" : "无";
    public string LinkedText => $"{Inspection.LinkedCount}/{Inspection.Links.Count}";
    public string Summary => Inspection.Summary;

    private string StateOf(string name) =>
        Inspection.Links
            .FirstOrDefault(link =>
                link.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?.StateText ?? "—";
}

public sealed class InstanceLinkItemViewModel(
    InstanceDataLinkDescriptor descriptor,
    bool isSelected) : ObservableObject
{
    private bool _isSelected = isSelected;

    public InstanceDataLinkDescriptor Descriptor { get; } = descriptor;
    public string Name => Descriptor.Name;
    public string LinkPath => Descriptor.LinkPath;
    public string TargetPath => Descriptor.TargetPath ?? "—";
    public string StateText => Descriptor.StateText;
    public string BackupText => Descriptor.PreservedExists
        ? Descriptor.PreservedPath ?? "存在"
        : "—";
    public string KindText => Descriptor.IsBuiltIn
        ? "内置"
        : Descriptor.IsCustom
            ? "自定义"
            : Descriptor.IsDiscovered
                ? "已发现"
                : "附加";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class InstanceLinksViewModel : ObservableObject, IDisposable
{
    private readonly IInstanceLinkService _links;
    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private GameInstanceId _instance;
    private bool _isBusy;
    private string _statusText = "尚未检查实例数据链接。";
    private InstanceLinkRowViewModel? _selectedRow;
    private IReadOnlyList<NamedOption<GameInstanceId>> _sharedOptions =
        Array.Empty<NamedOption<GameInstanceId>>();
    private NamedOption<GameInstanceId>? _selectedSharedOption;
    private InstanceLinkItemViewModel? _selectedLinkItem;
    private readonly Dictionary<GameInstanceId, HashSet<string>> _selections = new();

    public InstanceLinksViewModel(
        IInstanceLinkService links,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _links = links;
        _instances = instances;
        _events = events;
        _dialogs = dialogs;
        _instance = initialInstance;
        RefreshCommand = new AsyncRelayCommand(
            RefreshAsync,
            () => !IsBusy,
            OnError);
        SyncCommand = new AsyncRelayCommand(
            SyncAsync,
            () => !IsBusy &&
                  SelectedRow is not null &&
                  SelectedSharedOption is not null &&
                  HasSelectedDirectories,
            OnError);
        RestoreCommand = new AsyncRelayCommand(
            RestoreAsync,
            () => !IsBusy && SelectedRow is not null,
            OnError);
        AddCustomDirectoryCommand = new AsyncRelayCommand(
            AddCustomDirectoryAsync,
            () => !IsBusy && SelectedRow is not null,
            OnError);
        RemoveCustomDirectoryCommand = new AsyncRelayCommand(
            RemoveCustomDirectoryAsync,
            () => !IsBusy &&
                  SelectedRow is not null &&
                  SelectedLinkItem?.Descriptor.IsCustom == true,
            OnError);
        OpenBackupCommand = new RelayCommand(
            OpenBackup,
            () => SelectedRow?.Inspection.Links.Any(link =>
                link.PreservedExists) == true);
        _instanceSubscription = SubscribeInstanceChanged();
    }

    public ObservableCollection<InstanceLinkRowViewModel> Rows { get; } = new();
    public ObservableCollection<InstanceLinkItemViewModel> LinkItems { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SyncCommand { get; }
    public AsyncRelayCommand RestoreCommand { get; }
    public AsyncRelayCommand AddCustomDirectoryCommand { get; }
    public AsyncRelayCommand RemoveCustomDirectoryCommand { get; }
    public RelayCommand OpenBackupCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                SyncCommand.RaiseCanExecuteChanged();
                RestoreCommand.RaiseCanExecuteChanged();
                AddCustomDirectoryCommand.RaiseCanExecuteChanged();
                RemoveCustomDirectoryCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public InstanceLinkRowViewModel? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value))
            {
                return;
            }

            SyncCommand.RaiseCanExecuteChanged();
            RestoreCommand.RaiseCanExecuteChanged();
            AddCustomDirectoryCommand.RaiseCanExecuteChanged();
            RemoveCustomDirectoryCommand.RaiseCanExecuteChanged();
            OpenBackupCommand.RaiseCanExecuteChanged();
            UpdateSharedOptions();
            PopulateLinkItems(value?.Inspection);
        }
    }

    public InstanceLinkItemViewModel? SelectedLinkItem
    {
        get => _selectedLinkItem;
        set
        {
            if (SetProperty(ref _selectedLinkItem, value))
            {
                RemoveCustomDirectoryCommand.RaiseCanExecuteChanged();
                OpenBackupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<NamedOption<GameInstanceId>> SharedOptions
    {
        get => _sharedOptions;
        private set
        {
            if (SetProperty(ref _sharedOptions, value))
            {
                OnPropertyChanged(nameof(HasSharedOptions));
            }
        }
    }

    public bool HasSharedOptions => SharedOptions.Count > 0;

    public NamedOption<GameInstanceId>? SelectedSharedOption
    {
        get => _selectedSharedOption;
        set
        {
            if (SetProperty(ref _selectedSharedOption, value))
            {
                SyncCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedDirectories => LinkItems.Any(item => item.IsSelected);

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
            var selectedId = SelectedRow?.Inspection.Instance;
            Rows.Clear();
            foreach (var instance in _instances.GetAll().Select(item => item.Id))
            {
                var inspection = await _links.InspectAsync(
                        instance,
                        null,
                        CancellationToken.None)
                    .ConfigureAwait(true);
                Rows.Add(new InstanceLinkRowViewModel(inspection));
            }

            SelectedRow = Rows.FirstOrDefault(row =>
                              row.Inspection.Instance == selectedId)
                          ?? Rows.FirstOrDefault(row =>
                              row.Inspection.Instance == _instance)
                          ?? Rows.FirstOrDefault();
            StatusText = SelectedRow?.Inspection.Summary ??
                         "没有可用实例。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SyncAsync()
    {
        var row = SelectedRow;
        var shared = SelectedSharedOption?.Value;
        if (row is null || !shared.HasValue)
        {
            return;
        }

        var instance = row.Inspection.Instance;
        var sharedDescriptor = _instances.Get(shared.Value);
        var selectedDirectories = LinkItems
            .Where(item => item.IsSelected)
            .Select(item => item.Name)
            .ToArray();
        if (selectedDirectories.Length == 0)
        {
            return;
        }
        var details = string.Join(
            Environment.NewLine,
            LinkItems.Where(item => item.IsSelected).Select(item =>
                $"• {item.Name}：{item.LinkPath}" +
                (item.Descriptor.IsLinked
                    ? $"（当前 {item.StateText}）"
                    : item.Descriptor.HasPhysicalData
                    ? "（将先备份再链接）"
                    : "（将创建链接）")));
        if (!_dialogs.Confirm(
                "备份并同步实例数据",
                $"实例：{row.Inspection.InstanceRoot}" +
                Environment.NewLine +
                $"共享源：{sharedDescriptor.DisplayName}" +
                Environment.NewLine + Environment.NewLine +
                details +
                Environment.NewLine + Environment.NewLine +
                "原目录会先移动到管理器隔离备份，" +
                "随后创建指向共享源的目录链接；全部过程可逆。"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"正在备份并链接 {instance}…";
            var result = await _links.SyncAsync(
                    instance,
                    shared.Value,
                    selectedDirectories,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            StatusText = string.IsNullOrWhiteSpace(result.BackupRoot)
                ? result.Summary
                : result.Summary +
                  Environment.NewLine +
                  $"备份目录：{result.BackupRoot}";
            _dialogs.ShowInfo(
                "实例数据同步完成",
                result.Summary +
                (string.IsNullOrWhiteSpace(result.BackupRoot)
                    ? string.Empty
                    : Environment.NewLine + Environment.NewLine +
                      $"备份目录：{result.BackupRoot}") +
                Environment.NewLine +
                $"清单：{result.ManifestPath}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AddCustomDirectoryAsync()
    {
        var row = SelectedRow;
        if (row is null)
        {
            return;
        }

        var input = _dialogs.Prompt(
            "添加自定义链接目录",
            "请输入 UserData 下的相对目录。示例：Overlays、MaterialEditor、studio\\scene。\n" +
            "只允许目录相对路径，不接受盘符、.. 或 UserData 外部位置。");
        if (input is null)
        {
            return;
        }

        var normalized = _links.NormalizeRelativeDirectory(input);
        var custom = row.Inspection.Links
            .Where(link => link.IsCustom)
            .Select(link => link.Name)
            .Append(normalized)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        IsBusy = true;
        try
        {
            await _links.SetCustomDirectoriesAsync(
                    row.Inspection.Instance,
                    custom,
                    CancellationToken.None)
                .ConfigureAwait(true);
            RememberSelection(row.Inspection.Instance, normalized, true);
            await RefreshAsync().ConfigureAwait(true);
            SelectedLinkItem = LinkItems.FirstOrDefault(item =>
                item.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            StatusText = $"已添加自定义目录：{normalized}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RemoveCustomDirectoryAsync()
    {
        var row = SelectedRow;
        var selected = SelectedLinkItem;
        if (row is null || selected?.Descriptor.IsCustom != true)
        {
            return;
        }

        var custom = row.Inspection.Links
            .Where(link => link.IsCustom &&
                           !link.Name.Equals(
                               selected.Name,
                               StringComparison.OrdinalIgnoreCase))
            .Select(link => link.Name)
            .ToArray();
        IsBusy = true;
        try
        {
            await _links.SetCustomDirectoriesAsync(
                    row.Inspection.Instance,
                    custom,
                    CancellationToken.None)
                .ConfigureAwait(true);
            RememberSelection(row.Inspection.Instance, selected.Name, false);
            await RefreshAsync().ConfigureAwait(true);
            StatusText = selected.Descriptor.IsLinked
                ? $"已移除自定义标记；现有链接仍会自动发现：{selected.Name}"
                : $"已移除自定义目录：{selected.Name}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RestoreAsync()
    {
        var row = SelectedRow;
        if (row is null)
        {
            return;
        }

        var instance = row.Inspection.Instance;
        if (!_dialogs.Confirm(
                "断开链接并恢复原数据",
                $"实例：{row.Inspection.InstanceRoot}" +
                Environment.NewLine + Environment.NewLine +
                "将移除该实例的 UserData 目录链接，并从备份中恢复原目录。" +
                Environment.NewLine +
                "没有备份的链接只会被移除，不会创建空目录。"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"正在恢复 {instance} 的原数据…";
            var result = await _links.RestoreAsync(
                    instance,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            StatusText = result.Summary;
            _dialogs.ShowInfo(
                "原数据已恢复",
                result.Summary);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenBackup()
    {
        var preserved = SelectedLinkItem?.Descriptor.PreservedExists == true
            ? SelectedLinkItem.Descriptor.PreservedPath
            : SelectedRow?.Inspection.Links
            .FirstOrDefault(link => link.PreservedExists)
            ?.PreservedPath;
        if (!string.IsNullOrWhiteSpace(preserved))
        {
            _dialogs.OpenFolder(preserved);
        }
    }

    private void PopulateLinkItems(InstanceDataLinkInspection? inspection)
    {
        foreach (var item in LinkItems)
        {
            item.PropertyChanged -= HandleLinkSelectionChanged;
        }
        LinkItems.Clear();
        SelectedLinkItem = null;
        if (inspection is null)
        {
            SyncCommand.RaiseCanExecuteChanged();
            return;
        }

        _selections.TryGetValue(inspection.Instance, out var remembered);
        foreach (var descriptor in inspection.Links)
        {
            var selected = remembered?.Contains(descriptor.Name) ??
                           (descriptor.IsBuiltIn ||
                            descriptor.IsCustom ||
                            descriptor.IsLinked);
            var item = new InstanceLinkItemViewModel(descriptor, selected);
            item.PropertyChanged += HandleLinkSelectionChanged;
            LinkItems.Add(item);
        }
        SaveSelections(inspection.Instance);
        SelectedLinkItem = LinkItems.FirstOrDefault();
        SyncCommand.RaiseCanExecuteChanged();
    }

    private void HandleLinkSelectionChanged(
        object? sender,
        PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName != nameof(InstanceLinkItemViewModel.IsSelected) ||
            SelectedRow is null)
        {
            return;
        }

        SaveSelections(SelectedRow.Inspection.Instance);
        OnPropertyChanged(nameof(HasSelectedDirectories));
        SyncCommand.RaiseCanExecuteChanged();
    }

    private void SaveSelections(GameInstanceId instance)
    {
        _selections[instance] = LinkItems
            .Where(item => item.IsSelected)
            .Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(HasSelectedDirectories));
    }

    private void RememberSelection(
        GameInstanceId instance,
        string name,
        bool selected)
    {
        if (!_selections.TryGetValue(instance, out var values))
        {
            values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _selections[instance] = values;
        }
        if (selected)
        {
            values.Add(name);
        }
        else
        {
            values.Remove(name);
        }
    }

    private void UpdateSharedOptions()
    {
        var selected = SelectedRow?.Inspection.Instance;
        var previous = SelectedSharedOption?.Value;
        var inferred = InferSharedInstance();
        SharedOptions = _instances.GetAll()
            .Where(item => !selected.HasValue || item.Id != selected.Value)
            .OrderBy(item => item.Id)
            .Select(item => new NamedOption<GameInstanceId>(
                item.Id,
                item.DisplayName))
            .ToArray();
        SelectedSharedOption = SharedOptions.FirstOrDefault(option =>
                                   option.Value == inferred)
                               ?? SharedOptions.FirstOrDefault(option =>
                                   option.Value == previous)
                               ?? SharedOptions.FirstOrDefault();
    }

    private GameInstanceId? InferSharedInstance()
    {
        var inspection = SelectedRow?.Inspection;
        if (inspection is null)
        {
            return null;
        }

        var candidates = _instances.GetAll()
            .Where(item => item.Id != inspection.Instance)
            .ToArray();
        return inspection.Links
            .Where(link => link.IsLinked &&
                           !string.IsNullOrWhiteSpace(link.TargetPath))
            .Select(link => candidates.FirstOrDefault(candidate =>
                IsWithin(
                    link.TargetPath!,
                    Path.Combine(candidate.RootPath, "UserData"))))
            .Where(candidate => candidate is not null)
            .GroupBy(candidate => candidate!.Id)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key)
            .Select(group => (GameInstanceId?)group.Key)
            .FirstOrDefault();
    }

    private static bool IsWithin(string path, string root)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            var fullPath = Path.GetFullPath(path).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            return fullPath.Equals(
                       fullRoot,
                       StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith(
                       fullRoot + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private IDisposable SubscribeInstanceChanged()
    {
        return _events.Subscribe<InstanceChangedEvent>(changed =>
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

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        await RefreshAsync().ConfigureAwait(true);
    }

    private void OnError(Exception exception)
    {
        StatusText = "实例数据共享操作失败。";
        _dialogs.ShowError("实例数据共享", exception.Message);
    }

    public void Dispose()
    {
        _instanceSubscription.Dispose();
    }

}
