using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class ResourceFolderItemViewModel
{
    public ResourceFolderItemViewModel(ResourceFolderDescriptor folder)
    {
        Folder = folder;
        foreach (var child in folder.Children)
        {
            Children.Add(new ResourceFolderItemViewModel(child));
        }
    }

    public ResourceFolderDescriptor Folder { get; }
    public string Name => Folder.DirectFileCount == 0
        ? Folder.Name
        : $"{Folder.Name}  ({Folder.DirectFileCount:N0})";
    public ObservableCollection<ResourceFolderItemViewModel> Children { get; } = new();
}

public sealed class ManagedResourceItemViewModel(
    ManagedResourceEntry entry) : ObservableObject
{
    private bool _isMarked;

    public ManagedResourceEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string Folder => string.IsNullOrWhiteSpace(Entry.RelativeFolder)
        ? "根目录"
        : Entry.RelativeFolder;
    public string SizeText => FormatBytes(Entry.SizeBytes);
    public string ModifiedText => Entry.ModifiedAt.ToString("yyyy-MM-dd HH:mm");
    public string Path => Entry.FullPath;

    public bool IsMarked
    {
        get => _isMarked;
        set => SetProperty(ref _isMarked, value);
    }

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

public sealed class CharacterManagerViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 100;
    private readonly IResourceLibraryService _library;
    private readonly IOperationService _operations;
    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly IUserDialogService _dialogs;
    private readonly IDisposable _instanceSubscription;
    private GameInstanceId _instance;
    private NamedOption<ManagedResourceKind> _selectedKind;
    private ResourceFolderItemViewModel? _selectedFolder;
    private ManagedResourceItemViewModel? _selectedResource;
    private ImageSource? _previewImage;
    private bool _isBusy;
    private bool _includeSubfolders = true;
    private string _searchText = string.Empty;
    private string _statusText = "尚未加载角色卡与场景。";
    private string _hashText = "尚未计算 SHA-256";
    private string _duplicateText = "选择资源后可分析重复文件。";
    private int _offset;
    private int _totalCount;
    private bool _hasMore;

    public CharacterManagerViewModel(
        IResourceLibraryService library,
        IOperationService operations,
        IGameInstanceService instances,
        IEventBus events,
        IUserDialogService dialogs,
        GameInstanceId initialInstance)
    {
        _library = library;
        _operations = operations;
        _instances = instances;
        _events = events;
        _dialogs = dialogs;
        _instance = initialInstance;
        KindOptions = new[]
        {
            new NamedOption<ManagedResourceKind>(
                ManagedResourceKind.FemaleCharacter,
                "女性角色卡"),
            new NamedOption<ManagedResourceKind>(
                ManagedResourceKind.MaleCharacter,
                "男性角色卡"),
            new NamedOption<ManagedResourceKind>(
                ManagedResourceKind.StudioScene,
                "Studio 场景")
        };
        _selectedKind = KindOptions[0];
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy, OnError);
        PreviousCommand = new AsyncRelayCommand(PreviousAsync, () => !IsBusy && Offset > 0, OnError);
        NextCommand = new AsyncRelayCommand(NextAsync, () => !IsBusy && HasMore, OnError);
        AnalyzeCommand = new AsyncRelayCommand(
            AnalyzeSelectedAsync,
            () => !IsBusy && SelectedResource is not null,
            OnError);
        OpenCommand = new RelayCommand(OpenSelected, () => SelectedResource is not null);
        CreateFolderCommand = new AsyncRelayCommand(CreateFolderAsync, () => !IsBusy, OnError);
        RenameFolderCommand = new AsyncRelayCommand(
            RenameFolderAsync,
            () => !IsBusy &&
                  !string.IsNullOrWhiteSpace(SelectedFolder?.Folder.RelativePath),
            OnError);
        OpenFolderCommand = new RelayCommand(
            OpenCurrentFolder,
            () => SelectedFolder is not null);
        RenameCommand = new AsyncRelayCommand(
            RenameSelectedAsync,
            () => !IsBusy && SelectedResource is not null,
            OnError);
        MoveCommand = new AsyncRelayCommand(
            MoveSelectedAsync,
            () => !IsBusy && SelectedResource is not null,
            OnError);
        CopyOtherInstanceCommand = new AsyncRelayCommand(
            CopyToOtherInstanceAsync,
            () => !IsBusy && SelectedResource is not null,
            OnError);
        QuarantineCommand = new AsyncRelayCommand(
            QuarantineSelectedAsync,
            () => !IsBusy && SelectedResource is not null,
            OnError);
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

    public IReadOnlyList<NamedOption<ManagedResourceKind>> KindOptions { get; }
    public ObservableCollection<ResourceFolderItemViewModel> Folders { get; } = new();
    public ObservableCollection<ManagedResourceItemViewModel> Items { get; } = new();
    public ObservableCollection<string> DuplicatePaths { get; } = new();
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PreviousCommand { get; }
    public AsyncRelayCommand NextCommand { get; }
    public AsyncRelayCommand AnalyzeCommand { get; }
    public RelayCommand OpenCommand { get; }
    public AsyncRelayCommand CreateFolderCommand { get; }
    public AsyncRelayCommand RenameFolderCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public AsyncRelayCommand RenameCommand { get; }
    public AsyncRelayCommand MoveCommand { get; }
    public AsyncRelayCommand CopyOtherInstanceCommand { get; }
    public AsyncRelayCommand QuarantineCommand { get; }
    public AsyncRelayCommand SelectAnalysisFolderCommand { get; }
    public AsyncRelayCommand ResetAnalysisFolderCommand { get; }
    public RelayCommand OpenAnalysisFolderCommand { get; }
    public string AnalysisPath
    {
        get
        {
            var descriptor = _instances.Get(_instance);
            var paths = descriptor.ContentPaths ??
                        InstanceContentPaths.CreateDefault(
                            descriptor.RootPath,
                            descriptor.BepInExPath,
                            descriptor.ModRoots);
            return paths.Get(GetContentPathKind());
        }
    }

    public NamedOption<ManagedResourceKind> SelectedKind
    {
        get => _selectedKind;
        set
        {
            if (SetProperty(ref _selectedKind, value))
            {
                _offset = 0;
                SelectedFolder = null;
                OnPropertyChanged(nameof(AnalysisPath));
                OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(PageText));
                UpdateCommands();
            }
        }
    }

    public ResourceFolderItemViewModel? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (SetProperty(ref _selectedFolder, value))
            {
                _offset = 0;
                OnPropertyChanged(nameof(PageText));
                RenameFolderCommand.RaiseCanExecuteChanged();
                OpenFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set => SetProperty(ref _includeSubfolders, value);
    }

    public ManagedResourceItemViewModel? SelectedResource
    {
        get => _selectedResource;
        set
        {
            if (!SetProperty(ref _selectedResource, value))
            {
                return;
            }

            PreviewImage = value is null ? null : LoadPreview(value.Path);
            HashText = "尚未计算 SHA-256";
            DuplicateText = value is null
                ? "请选择角色卡或场景。"
                : "点击“重复分析”按需计算哈希。";
            DuplicatePaths.Clear();
            UpdateCommands();
        }
    }

    public ImageSource? PreviewImage
    {
        get => _previewImage;
        private set => SetProperty(ref _previewImage, value);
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

    public string HashText
    {
        get => _hashText;
        private set => SetProperty(ref _hashText, value);
    }

    public string DuplicateText
    {
        get => _duplicateText;
        private set => SetProperty(ref _duplicateText, value);
    }

    public int Offset
    {
        get => _offset;
        private set
        {
            if (SetProperty(ref _offset, value))
            {
                OnPropertyChanged(nameof(PageText));
            }
        }
    }

    public bool HasMore
    {
        get => _hasMore;
        private set => SetProperty(ref _hasMore, value);
    }

    public string PageText => _totalCount == 0
        ? "0 项"
        : $"{Offset + 1:N0}–{Math.Min(Offset + Items.Count, _totalCount):N0} / {_totalCount:N0}";

    private async Task HandleInstanceChangedAsync(InstanceChangedEvent changed)
    {
        _instance = changed.Instance.Id;
        _offset = 0;
        OnPropertyChanged(nameof(AnalysisPath));
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        await RefreshAsync().ConfigureAwait(true);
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

        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "正在读取目录树和资源列表…";
            var selectedRelative = SelectedFolder?.Folder.RelativePath ?? string.Empty;
            var folders = await _library.GetFoldersAsync(
                    _instance,
                    SelectedKind.Value,
                    CancellationToken.None)
                .ConfigureAwait(true);
            Folders.Clear();
            foreach (var folder in folders)
            {
                Folders.Add(new ResourceFolderItemViewModel(folder));
            }

            if (Folders.Count > 0)
            {
                SelectedFolder = FindFolder(Folders, selectedRelative) ?? Folders[0];
            }

            var page = await _library.QueryAsync(
                    new ManagedResourceQuery(
                        _instance,
                        SelectedKind.Value,
                        SelectedFolder?.Folder.RelativePath,
                        IncludeSubfolders,
                        SearchText,
                        Offset,
                        PageSize),
                    CancellationToken.None)
                .ConfigureAwait(true);
            Items.Clear();
            foreach (var entry in page.Items)
            {
                Items.Add(new ManagedResourceItemViewModel(entry));
            }

            _totalCount = page.TotalCount;
            HasMore = page.HasMore;
            OnPropertyChanged(nameof(PageText));
            SelectedResource = Items.FirstOrDefault();
            StatusText =
                $"已加载 {_totalCount:N0} 项；移动、重命名、跨实例复制和隔离均会生成回滚记录。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task PreviousAsync()
    {
        Offset = Math.Max(0, Offset - PageSize);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task NextAsync()
    {
        if (HasMore)
        {
            Offset += PageSize;
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    private async Task AnalyzeSelectedAsync()
    {
        var selected = SelectedResource?.Entry;
        if (selected is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "正在计算 SHA-256 并核对同尺寸候选…";
            var analysis = await _library.AnalyzeAsync(selected, CancellationToken.None)
                .ConfigureAwait(true);
            HashText = analysis.Sha256;
            DuplicatePaths.Clear();
            foreach (var path in analysis.DuplicatePaths)
            {
                DuplicatePaths.Add(path);
            }

            DuplicateText = analysis.DuplicatePaths.Count == 0
                ? $"未发现相同内容；检查了 {Math.Min(analysis.CandidateCount, 32)} 个同尺寸候选。" +
                  (analysis.IsPartial ? " 候选较多，本次为安全限量扫描。" : string.Empty)
                : $"发现 {analysis.DuplicatePaths.Count} 个内容相同的文件。";
            StatusText = "重复分析完成。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CreateFolderAsync()
    {
        var name = _dialogs.Prompt("新建文件夹", "请输入文件夹名称：");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var plan = _library.BuildCreateFolderPlan(
            _instance,
            SelectedKind.Value,
            SelectedFolder?.Folder.RelativePath ?? string.Empty,
            name);
        await ExecutePlanAsync(plan).ConfigureAwait(true);
    }

    private async Task RenameSelectedAsync()
    {
        var selected = SelectedResource?.Entry;
        if (selected is null)
        {
            return;
        }

        var name = _dialogs.Prompt("重命名资源", "请输入新的文件名：", selected.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await ExecutePlanAsync(_library.BuildRenamePlan(selected, name)).ConfigureAwait(true);
    }

    private async Task RenameFolderAsync()
    {
        var folder = SelectedFolder?.Folder;
        if (folder is null || string.IsNullOrWhiteSpace(folder.RelativePath))
        {
            return;
        }

        var name = _dialogs.Prompt(
            "重命名文件夹",
            "请输入新的文件夹名称：",
            folder.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await ExecutePlanAsync(_library.BuildRenameFolderPlan(
                _instance,
                SelectedKind.Value,
                folder.RelativePath,
                name))
            .ConfigureAwait(true);
    }

    private async Task MoveSelectedAsync()
    {
        var entries = GetMarkedOrSelected();
        if (entries.Count == 0)
        {
            return;
        }

        var folder = _dialogs.Prompt(
            "移动资源",
            "输入目标相对文件夹（留空表示资源根目录）：",
            SelectedFolder?.Folder.RelativePath ?? string.Empty);
        if (folder is null)
        {
            return;
        }

        await ExecutePlanAsync(_library.BuildMovePlan(entries, folder)).ConfigureAwait(true);
    }

    private async Task CopyToOtherInstanceAsync()
    {
        var entries = GetMarkedOrSelected();
        if (entries.Count == 0)
        {
            return;
        }

        var targetDescriptor = _instances.GetAlternative(_instance) ??
                               throw new InvalidOperationException(
                                   "没有配置其他可用游戏实例。");
        var target = targetDescriptor.Id;
        var folder = _dialogs.Prompt(
            $"复制到 {target}",
            "输入目标实例中的相对文件夹（留空表示根目录）：",
            SelectedFolder?.Folder.RelativePath ?? string.Empty);
        if (folder is null)
        {
            return;
        }

        await ExecutePlanAsync(
                _library.BuildCopyToInstancePlan(entries, target, folder))
            .ConfigureAwait(true);
    }

    private async Task SelectAnalysisFolderAsync()
    {
        var selected = _dialogs.SelectFolder(
            $"选择 {SelectedKind.Label} 分析目录",
            AnalysisPath);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                GetContentPathKind(),
                selected,
                CancellationToken.None)
            .ConfigureAwait(true);
        OnPropertyChanged(nameof(AnalysisPath));
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        _offset = 0;
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
    }

    private async Task ResetAnalysisFolderAsync()
    {
        var descriptor = await _instances.ConfigureContentPathAsync(
                _instance,
                GetContentPathKind(),
                null,
                CancellationToken.None)
            .ConfigureAwait(true);
        OnPropertyChanged(nameof(AnalysisPath));
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
        _offset = 0;
        await _events.PublishAsync(new InstanceChangedEvent(descriptor))
            .ConfigureAwait(true);
    }

    private InstanceContentPathKind GetContentPathKind() =>
        SelectedKind.Value switch
        {
            ManagedResourceKind.FemaleCharacter =>
                InstanceContentPathKind.FemaleCharacters,
            ManagedResourceKind.MaleCharacter =>
                InstanceContentPathKind.MaleCharacters,
            ManagedResourceKind.StudioScene =>
                InstanceContentPathKind.StudioScenes,
            _ => throw new ArgumentOutOfRangeException()
        };

    private async Task QuarantineSelectedAsync()
    {
        var entries = GetMarkedOrSelected();
        if (entries.Count == 0)
        {
            return;
        }

        await ExecutePlanAsync(_library.BuildQuarantinePlan(entries)).ConfigureAwait(true);
    }

    private async Task ExecutePlanAsync(OperationPlan plan)
    {
        var details = string.Join(
            Environment.NewLine,
            plan.Steps.Take(12).Select(step =>
                $"• {step.Description}{Environment.NewLine}  {step.SourcePath}" +
                (step.DestinationPath is null
                    ? string.Empty
                    : $"{Environment.NewLine}  → {step.DestinationPath}")));
        if (plan.Steps.Count > 12)
        {
            details += $"{Environment.NewLine}…另有 {plan.Steps.Count - 12} 项";
        }

        if (!_dialogs.Confirm(
                plan.Title,
                $"{details}{Environment.NewLine}{Environment.NewLine}" +
                "操作不会覆盖现有目标；完成后可在“备份与回滚”恢复。是否继续？"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"正在执行：{plan.Title}";
            var result = await _operations.ExecuteAsync(
                    plan,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(true);
            StatusText = $"操作完成；回滚 RunId：{result.RunId}";
        }
        finally
        {
            IsBusy = false;
        }

        Offset = 0;
        await RefreshAsync().ConfigureAwait(true);
    }

    private IReadOnlyList<ManagedResourceEntry> GetMarkedOrSelected()
    {
        var marked = Items.Where(item => item.IsMarked).Select(item => item.Entry).ToArray();
        if (marked.Length > 0)
        {
            return marked;
        }

        return SelectedResource is null
            ? Array.Empty<ManagedResourceEntry>()
            : new[] { SelectedResource.Entry };
    }

    private void OpenSelected()
    {
        if (SelectedResource is not null)
        {
            _dialogs.OpenFolder(SelectedResource.Path);
        }
    }

    private void OpenCurrentFolder()
    {
        if (SelectedFolder is not null)
        {
            _dialogs.OpenFolder(SelectedFolder.Folder.FullPath);
        }
    }

    private static ResourceFolderItemViewModel? FindFolder(
        IEnumerable<ResourceFolderItemViewModel> folders,
        string relativePath)
    {
        foreach (var folder in folders)
        {
            if (folder.Folder.RelativePath.Equals(
                    relativePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                return folder;
            }

            var child = FindFolder(folder.Children, relativePath);
            if (child is not null)
            {
                return child;
            }
        }

        return null;
    }

    private void UpdateCommands()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        PreviousCommand.RaiseCanExecuteChanged();
        NextCommand.RaiseCanExecuteChanged();
        AnalyzeCommand.RaiseCanExecuteChanged();
        OpenCommand.RaiseCanExecuteChanged();
        CreateFolderCommand.RaiseCanExecuteChanged();
        RenameFolderCommand.RaiseCanExecuteChanged();
        OpenFolderCommand.RaiseCanExecuteChanged();
        RenameCommand.RaiseCanExecuteChanged();
        MoveCommand.RaiseCanExecuteChanged();
        CopyOtherInstanceCommand.RaiseCanExecuteChanged();
        QuarantineCommand.RaiseCanExecuteChanged();
        SelectAnalysisFolderCommand.RaiseCanExecuteChanged();
        ResetAnalysisFolderCommand.RaiseCanExecuteChanged();
        OpenAnalysisFolderCommand.RaiseCanExecuteChanged();
    }

    private void OnError(Exception exception)
    {
        StatusText = "资源操作失败。";
        _dialogs.ShowError("角色与场景管理失败", exception.Message);
    }

    public void Dispose() => _instanceSubscription.Dispose();

    private static ImageSource? LoadPreview(string path)
    {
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
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = 420;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }
}
