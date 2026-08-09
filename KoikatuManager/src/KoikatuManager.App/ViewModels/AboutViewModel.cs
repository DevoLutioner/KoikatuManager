using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using KoikatuManager.App.Services;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class RecommendedProjectViewModel
{
    public RecommendedProjectViewModel(
        string title,
        string category,
        string description,
        string url,
        IUserDialogService dialogs)
    {
        Title = title;
        Category = category;
        Description = description;
        Url = url;
        OpenCommand = new RelayCommand(() => dialogs.OpenUrl(Url));
    }

    public string Title { get; }
    public string Category { get; }
    public string Description { get; }
    public string Url { get; }
    public RelayCommand OpenCommand { get; }
}

public sealed class AboutViewModel : ObservableObject
{
    public const string AuthorName = "DevoLutioner";
    public const string AuthorUrl = "https://github.com/DevoLutioner";
    public const string RepositoryUrl =
        "https://github.com/DevoLutioner/KoikatuManager";

    private readonly IApplicationUpdateService _updates;
    private readonly IUserDialogService _dialogs;
    private string _latestVersion = "尚未检查";
    private string _updateStatus = "启动后会自动检查 GitHub Releases，也可随时手动重试。";
    private string _publishedAtText = "";
    private string? _latestReleaseUrl;
    private bool _updateAvailable;
    private bool _checkSucceeded;

    public AboutViewModel(
        IApplicationUpdateService updates,
        IUserDialogService dialogs)
    {
        _updates = updates;
        _dialogs = dialogs;
        CurrentVersion = GetCurrentVersion();
        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
        OpenAuthorCommand = new RelayCommand(() => _dialogs.OpenUrl(AuthorUrl));
        OpenRepositoryCommand = new RelayCommand(() => _dialogs.OpenUrl(RepositoryUrl));
        OpenLatestReleaseCommand = new RelayCommand(
            OpenLatestRelease,
            () => !string.IsNullOrWhiteSpace(_latestReleaseUrl));

        Recommendations = new ObservableCollection<RecommendedProjectViewModel>
        {
            new(
                "Soma Dynamics",
                "全身体形动力学",
                "统一管理大腿、手臂、腹部、胸部与臀部物理，并保留碰撞安全保护。",
                "https://github.com/DevoLutioner/SomaDynamics",
                dialogs),
            new(
                "MMD DynamicBone Stabilizer",
                "MMD 物理防抖",
                "自动稳定 MMD 中的头发、衣摆、Unity Cloth 与 KKPE 裙骨碰撞。",
                "https://github.com/DevoLutioner/MmdDynamicBoneStabilizer",
                dialogs),
            new(
                "Koikatu Maker Fullscreen Cam",
                "角色编辑辅助插件",
                "修复角色编辑器旋转或缩放相机时的拖影与残影。",
                "https://github.com/DevoLutioner/KoikatuMakerFullscreenCam",
                dialogs)
        };
    }

    public string CurrentVersion { get; }
    public string LatestVersion
    {
        get => _latestVersion;
        private set => SetProperty(ref _latestVersion, value);
    }

    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetProperty(ref _updateStatus, value);
    }

    public string PublishedAtText
    {
        get => _publishedAtText;
        private set => SetProperty(ref _publishedAtText, value);
    }

    public bool UpdateAvailable
    {
        get => _updateAvailable;
        private set => SetProperty(ref _updateAvailable, value);
    }

    public bool CheckSucceeded
    {
        get => _checkSucceeded;
        private set => SetProperty(ref _checkSucceeded, value);
    }

    public ObservableCollection<RecommendedProjectViewModel> Recommendations { get; }
    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public RelayCommand OpenAuthorCommand { get; }
    public RelayCommand OpenRepositoryCommand { get; }
    public RelayCommand OpenLatestReleaseCommand { get; }

    public async Task CheckForUpdatesAsync()
    {
        UpdateStatus = "正在安全连接 GitHub 检查最新版本…";
        PublishedAtText = "";
        CheckSucceeded = false;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await _updates
                .CheckAsync(CurrentVersion, timeout.Token)
                .ConfigureAwait(true);
            LatestVersion = result.LatestVersion;
            UpdateAvailable = result.UpdateAvailable;
            CheckSucceeded = true;
            _latestReleaseUrl = result.ReleaseUrl;
            PublishedAtText = result.PublishedAt is null
                ? ""
                : $"发布于 {result.PublishedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
            UpdateStatus = result.UpdateAvailable
                ? $"发现新版本 {result.LatestVersion}，可前往 GitHub 下载。"
                : "当前已经是最新公开版。";
        }
        catch (OperationCanceledException)
        {
            UpdateAvailable = false;
            UpdateStatus = "检查超时；管理器仍可正常使用，请稍后重试。";
        }
        catch (Exception exception) when (
            exception is HttpRequestException or
                InvalidDataException or
                JsonException or
                FormatException)
        {
            UpdateAvailable = false;
            UpdateStatus = "暂时无法获取版本信息；管理器仍可正常使用，请稍后重试。";
        }
        finally
        {
            OpenLatestReleaseCommand.RaiseCanExecuteChanged();
        }
    }

    private void OpenLatestRelease()
    {
        if (!string.IsNullOrWhiteSpace(_latestReleaseUrl))
        {
            _dialogs.OpenUrl(_latestReleaseUrl);
        }
    }

    private static string GetCurrentVersion()
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version ??
                      Assembly.GetExecutingAssembly().GetName().Version;
        return version is null
            ? "未知"
            : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }
}
