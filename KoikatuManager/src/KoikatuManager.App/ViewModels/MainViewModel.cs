using System.Collections.ObjectModel;
using KoikatuManager.Core;

namespace KoikatuManager.App.ViewModels;

public sealed class NavigationItemViewModel(
    string id,
    string title,
    string iconGlyph,
    int order,
    object content) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string IconGlyph { get; } = iconGlyph;
    public int Order { get; } = order;
    public object Content { get; } = content;
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private NavigationItemViewModel? _selectedNavigation;

    public MainViewModel(
        ModuleCatalog catalog,
        DashboardViewModel dashboard,
        StudioRescueViewModel rescue,
        RuntimeMonitorViewModel runtime,
        BepInExManagerViewModel bepinEx,
        ReShadeManagerViewModel reshade,
        CharacterManagerViewModel characters,
        PluginManagerViewModel pluginManager,
        ModDependencyViewModel modDependency,
        InstanceLinksViewModel instanceLinks,
        HistoryViewModel history,
        RestoreViewModel restore,
        DataToolsViewModel dataTools,
        AboutViewModel about,
        AiBackendSettingsViewModel aiBackend)
    {
        Dashboard = dashboard;
        Rescue = rescue;
        Runtime = runtime;
        BepInEx = bepinEx;
        ReShade = reshade;
        Characters = characters;
        PluginManager = pluginManager;
        ModDependency = modDependency;
        InstanceLinks = instanceLinks;
        History = history;
        Restore = restore;
        DataTools = dataTools;
        About = about;
        AiBackend = aiBackend;
        aiBackend.SaveCommand.RaiseCanExecuteChanged();
        aiBackend.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(AiBackendSettingsViewModel.SelectedBackend) or
                nameof(AiBackendSettingsViewModel.SelectedModel) or
                nameof(AiBackendSettingsViewModel.DeepSeekApiKey) or
                nameof(AiBackendSettingsViewModel.OpencodeModel))
            {
                RefreshAiAvailability();
            }
        };

        var contentById = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["launch-health"] = dashboard,
            ["studio-rescue"] = rescue,
            ["runtime-monitor"] = runtime,
            ["bepinex-management"] = bepinEx,
            ["reshade-management"] = reshade,
            ["character-management"] = characters,
            ["plugin-management"] = pluginManager,
            ["mod-dependency"] = modDependency,
            ["instance-links"] = instanceLinks,
            ["run-history"] = history,
            ["backup-restore"] = restore,
            ["data-tools"] = dataTools
        };

        var navigation = catalog.Modules
            .SelectMany(module => module.Descriptor.Navigation)
            .Where(item => contentById.ContainsKey(item.Id))
            .OrderBy(item => item.Order)
            .Select(item => new NavigationItemViewModel(
                item.Id,
                item.Title,
                item.IconGlyph,
                item.Order,
                contentById[item.Id]));
        foreach (var item in navigation)
        {
            NavigationItems.Add(item);
        }
        NavigationItems.Add(new NavigationItemViewModel(
            "about",
            "关于",
            "\uE946",
            1000,
            about));

        _selectedNavigation = NavigationItems.FirstOrDefault();
        Dashboard.RunRecordsChanged += async (_, _) =>
        {
            await History.RefreshAsync().ConfigureAwait(true);
            await Restore.RefreshAsync().ConfigureAwait(true);
        };
        Dashboard.RequestNavigation += (_, id) =>
        {
            SelectedNavigation = NavigationItems.FirstOrDefault(item =>
                                     item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                                 ?? SelectedNavigation;
        };
        PluginManager.RequestNavigation += async (_, id) =>
        {
            if (id.Equals("backup-restore", StringComparison.OrdinalIgnoreCase))
            {
                await Restore.RefreshAsync().ConfigureAwait(true);
            }
            SelectedNavigation = NavigationItems.FirstOrDefault(item =>
                                     item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                                 ?? SelectedNavigation;
        };
    }

    public DashboardViewModel Dashboard { get; }
    public StudioRescueViewModel Rescue { get; }
    public RuntimeMonitorViewModel Runtime { get; }
    public BepInExManagerViewModel BepInEx { get; }
    public ReShadeManagerViewModel ReShade { get; }
    public CharacterManagerViewModel Characters { get; }
    public PluginManagerViewModel PluginManager { get; }
    public ModDependencyViewModel ModDependency { get; }
    public InstanceLinksViewModel InstanceLinks { get; }
    public HistoryViewModel History { get; }
    public RestoreViewModel Restore { get; }
    public DataToolsViewModel DataTools { get; }
    public AboutViewModel About { get; }
    public AiBackendSettingsViewModel AiBackend { get; }
    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; } = new();

    public NavigationItemViewModel? SelectedNavigation
    {
        get => _selectedNavigation;
        set
        {
            if (!SetProperty(ref _selectedNavigation, value))
            {
                return;
            }

            if (value?.Id.Equals(
                    "mod-dependency",
                    StringComparison.OrdinalIgnoreCase) == true)
            {
                ModDependency.Activate();
            }
            else if (value?.Id.Equals(
                         "plugin-management",
                         StringComparison.OrdinalIgnoreCase) == true)
            {
                PluginManager.Activate();
            }
            else if (value?.Id.Equals(
                         "bepinex-management",
                         StringComparison.OrdinalIgnoreCase) == true)
            {
                BepInEx.Activate();
            }
            else if (value?.Id.Equals(
                         "reshade-management",
                         StringComparison.OrdinalIgnoreCase) == true)
            {
                ReShade.Activate();
            }
        }
    }

    public async Task InitializeAsync()
    {
        await Dashboard.InitializeAsync().ConfigureAwait(true);
        await Rescue.RefreshAsync().ConfigureAwait(true);
        await Runtime.RefreshAsync().ConfigureAwait(true);
        await Characters.RefreshAsync().ConfigureAwait(true);
        await InstanceLinks.RefreshAsync().ConfigureAwait(true);
        await History.RefreshAsync().ConfigureAwait(true);
        await Restore.RefreshAsync().ConfigureAwait(true);
        await About.CheckForUpdatesAsync().ConfigureAwait(true);
    }

    public ManagerSettings MergeAiSettings(ManagerSettings current) =>
        current with
        {
            AiBackend = AiBackend.SelectedBackend.Value,
            DeepSeekApiKey = AiBackend.DeepSeekApiKey.Trim(),
            DeepSeekModel = AiBackend.SelectedModel,
            OpencodeModel = AiBackend.OpencodeModel.Trim()
        };

    private void RefreshAiAvailability()
    {
        Rescue.RefreshAiAvailability();
        ReShade.RefreshAiAvailability();
        PluginManager.RefreshAiAvailability();
        History.RefreshAiAvailability();
    }

    public void Dispose()
    {
        Runtime.Dispose();
        BepInEx.Dispose();
        ReShade.Dispose();
        Rescue.Dispose();
        Characters.Dispose();
        PluginManager.Dispose();
        ModDependency.Dispose();
        InstanceLinks.Dispose();
    }
}
