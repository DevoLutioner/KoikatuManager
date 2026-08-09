using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using KoikatuManager.App.Services;
using KoikatuManager.App.ViewModels;
using KoikatuManager.Core;
using KoikatuManager.Infrastructure;
using KoikatuManager.Modules;

namespace KoikatuManager.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private MainWindow? _window;
    private MainViewModel? _viewModel;
    private ISettingsStore? _settings;
    private ManagerSettings? _loadedSettings;
    private EventWaitHandle? _activationEvent;
    private CancellationTokenSource? _activationCancellation;
    private Task? _activationTask;
    private readonly List<IDisposable> _eventSubscriptions = new();
    private IReadOnlyList<IGameManagementModule> _modules = Array.Empty<IGameManagementModule>();
    private const string ActivationEventName =
        @"Local\KoikatuManager.Stable.1.Show";
    private const string SingleInstanceMutexName =
        @"Local\KoikatuManager.Stable.1";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _activationEvent = new EventWaitHandle(
            false,
            EventResetMode.AutoReset,
            ActivationEventName);
        _singleInstanceMutex = new Mutex(false, SingleInstanceMutexName);
        _ownsMutex = _singleInstanceMutex.WaitOne(0);
        if (!_ownsMutex)
        {
            _activationEvent.Set();
            _activationEvent.Dispose();
            _activationEvent = null;
            Shutdown();
            return;
        }

        try
        {
            var instances = new GameInstanceService();
            var events = new EventBus();
            var reports = new JsonReportStore();
            var backups = new BackupService(reports, instances);
            var restore = new RestoreService(reports, instances, events);
            var operations = new OperationService(instances, backups, reports, events);
            var tools = new ToolRegistry(new IToolAdapter[]
            {
                new PowerShellAutoRepairAdapter(instances),
                new ProfileLauncherAdapter(instances),
                new KKManagerAdapter(instances)
            });
            _settings = new SettingsStore();
            _loadedSettings = await _settings.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            var aiBackendOptions = new AiBackendOptionsProvider();
            aiBackendOptions.Update(new AiBackendOptions(
                _loadedSettings.AiBackend,
                _loadedSettings.DeepSeekApiKey,
                _loadedSettings.DeepSeekModel,
                _loadedSettings.OpencodeModel));
            var dialogs = new UserDialogService();
            var resourceProvider = new ResourceCapabilityProvider();
            var runtimeMonitor = new RuntimeMonitorService(instances);
            var characterCards = new CharacterCardService(instances);
            var resourceLibrary = new ResourceLibraryService(instances);
            var modIndex = new ModIndexService(instances, events);
            var pluginCatalog = new PluginCatalogService(instances, events);
            var pluginUpdates = new PluginUpdateService(instances, events);
            var pluginAi = new CodexPluginAnalysisService(
                instances,
                events,
                aiBackendOptions);
            var aiHistory = new AiAnalysisHistoryStore();
            var reshade = new ReShadeService(instances, events);
            var bepinEx = new BepInExService(instances);
            var reshadeAi = new CodexReShadeAnalysisService(
                instances,
                events,
                aiBackendOptions);
            var officialModSource = new OfficialModSourceService(instances);
            var gameBridge = new GameBridgeService(instances);
            var studioRescue = new StudioRescueService(instances, gameBridge);
            var studioIncidentAi =
                new CodexStudioIncidentAnalysisService(
                    instances,
                    events,
                    aiBackendOptions);
            var runAi = new CodexRunAnalysisService(
                reports,
                instances,
                events,
                aiBackendOptions);
            var instanceLinks = new InstanceLinkService(
                instances,
                operations,
                restore);
            var dataTools = new InstanceDataToolsService(instances);
            var applicationUpdates = new ApplicationUpdateService();
            var externalChangeJournal =
                new ExternalPluginChangeJournalService(reports, instances);

            var moduleContext = new ModuleContext
            {
                Instances = instances,
                Operations = operations,
                Backups = backups,
                Restore = restore,
                Reports = reports,
                Events = events,
                Tools = tools,
                RuntimeMonitor = runtimeMonitor,
                CharacterCards = characterCards,
                ResourceLibrary = resourceLibrary,
                ModIndex = modIndex,
                PluginCatalog = pluginCatalog,
                PluginUpdates = pluginUpdates,
                PluginAi = pluginAi,
                ReShade = reshade,
                ReShadeAi = reshadeAi,
                OfficialModSource = officialModSource,
                GameBridge = gameBridge,
                StudioRescue = studioRescue,
                RunAi = runAi,
                DataTools = dataTools,
                BepInEx = bepinEx
            };
            var catalog = new ModuleCatalog();
            _modules = BuiltInModules.Create();
            foreach (var module in _modules)
            {
                catalog.Register(module);
                await module.InitializeAsync(moduleContext, CancellationToken.None).ConfigureAwait(true);
            }
            _eventSubscriptions.Add(events.Subscribe<InstanceChangedEvent>(async changed =>
            {
                foreach (var module in _modules)
                {
                    await module.OnInstanceChangedAsync(changed.Instance, CancellationToken.None).ConfigureAwait(false);
                }
            }));
            _eventSubscriptions.Add(events.Subscribe<GameStartedEvent>(async started =>
            {
                foreach (var module in _modules)
                {
                    await module.OnGameStartedAsync(started, CancellationToken.None).ConfigureAwait(false);
                }
            }));
            _eventSubscriptions.Add(events.Subscribe<GameExitedEvent>(async exited =>
            {
                foreach (var module in _modules)
                {
                    await module.OnGameExitedAsync(exited, CancellationToken.None).ConfigureAwait(false);
                }
            }));

            var dashboard = new DashboardViewModel(
                instances,
                tools,
                events,
                resourceProvider,
                dialogs,
                bepinEx);
            dashboard.ApplySettings(_loadedSettings);
            var initialInstance = dashboard.SelectedInstance.Value;
            var runtime = new RuntimeMonitorViewModel(
                runtimeMonitor,
                gameBridge,
                studioRescue,
                operations,
                events,
                dialogs,
                initialInstance);
            var rescue = new StudioRescueViewModel(
                studioRescue,
                studioIncidentAi,
                gameBridge,
                operations,
                events,
                dialogs,
                initialInstance);
            var reshadeManager = new ReShadeManagerViewModel(
                reshade,
                reshadeAi,
                aiHistory,
                operations,
                instances,
                events,
                dialogs,
                initialInstance);
            var bepinExManager = new BepInExManagerViewModel(
                bepinEx,
                operations,
                instances,
                events,
                dialogs,
                initialInstance);
            var characters = new CharacterManagerViewModel(
                resourceLibrary,
                operations,
                instances,
                events,
                dialogs,
                initialInstance);
            var modDependency = new ModDependencyViewModel(
                modIndex,
                resourceLibrary,
                officialModSource,
                operations,
                tools,
                instances,
                events,
                dialogs,
                initialInstance);
            var pluginManager = new PluginManagerViewModel(
                pluginCatalog,
                pluginUpdates,
                pluginAi,
                aiHistory,
                operations,
                instances,
                events,
                dialogs,
                initialInstance);
            var instanceLinksViewModel = new InstanceLinksViewModel(
                instanceLinks,
                instances,
                events,
                dialogs,
                initialInstance);
            var history = new HistoryViewModel(
                reports,
                runAi,
                operations,
                aiHistory,
                dialogs);
            var restoreViewModel = new RestoreViewModel(reports, tools, restore, dialogs);
            var dataToolsViewModel = new DataToolsViewModel(
                dataTools,
                operations,
                instances,
                events,
                dialogs,
                initialInstance);
            var aiBackendViewModel = new AiBackendSettingsViewModel(
                _settings,
                aiBackendOptions);
            var aboutViewModel = new AboutViewModel(
                applicationUpdates,
                dialogs);
            _viewModel = new MainViewModel(
                catalog,
                dashboard,
                rescue,
                runtime,
                bepinExManager,
                reshadeManager,
                characters,
                pluginManager,
                modDependency,
                instanceLinksViewModel,
                history,
                restoreViewModel,
                dataToolsViewModel,
                aboutViewModel,
                aiBackendViewModel);
            _eventSubscriptions.Add(events.Subscribe<OperationCompletedEvent>(async _ =>
            {
                var refreshTask = await Dispatcher.InvokeAsync(() =>
                    Task.WhenAll(
                        history.RefreshAsync(),
                        restoreViewModel.RefreshAsync()));
                await refreshTask.ConfigureAwait(false);
            }));
            _window = new MainWindow(_viewModel, _loadedSettings);
            MainWindow = _window;
            _window.Show();
            StartActivationListener();
            await _viewModel.InitializeAsync().ConfigureAwait(true);
            var externalChangeRuns = await Task.Run(
                    () => externalChangeJournal.CaptureAsync(
                        CancellationToken.None))
                .ConfigureAwait(true);
            await Task.WhenAll(
                    history.RefreshAsync(),
                    restoreViewModel.RefreshAsync())
                .ConfigureAwait(true);
            if (externalChangeRuns.Count > 0)
            {
                dialogs.ShowInfo(
                    "检测到脚本或外部插件变更",
                    $"发现 {externalChangeRuns.Count:N0} 个实例存在未经过管理器的 DLL 变化。" +
                    $"{Environment.NewLine}{Environment.NewLine}" +
                    "变化前文件已进入安全基线保险库，并生成标准 RunId。" +
                    "请到“备份与回滚”核对或恢复。");
            }
        }
        catch (Exception exception)
        {
            System.Windows.MessageBox.Show(
                exception.ToString(),
                "Koikatu 管理器启动失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _activationCancellation?.Cancel();
            _activationEvent?.Set();
            _viewModel?.Dispose();

            if (_settings is not null && _viewModel is not null && _loadedSettings is not null)
            {
                var settings = _viewModel.Dashboard.MergeSettings(_loadedSettings);
                settings = _viewModel.MergeAiSettings(settings);
                if (_window is not null)
                {
                    settings = settings with
                    {
                        WindowLeft = _window.RestoreBounds.Left,
                        WindowTop = _window.RestoreBounds.Top,
                        WindowWidth = _window.RestoreBounds.Width,
                        WindowHeight = _window.RestoreBounds.Height
                    };
                }
                try
                {
                    _settings.SaveAsync(settings, CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception exception) when (
                    exception is IOException or
                        UnauthorizedAccessException or
                        JsonException)
                {
                    System.Diagnostics.Trace.WriteLine(
                        "Settings save failed during shutdown: " + exception);
                }
            }

            foreach (var module in _modules)
            {
                module.ShutdownAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        finally
        {
            foreach (var subscription in _eventSubscriptions)
            {
                subscription.Dispose();
            }
            try
            {
                _activationTask?.Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException)
            {
                // Cancellation is expected while the application is shutting down.
            }
            _activationCancellation?.Dispose();
            _activationEvent?.Dispose();
            if (_ownsMutex)
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            _singleInstanceMutex?.Dispose();
        }
        base.OnExit(e);
    }

    private void StartActivationListener()
    {
        if (_activationEvent is null || _window is null)
        {
            return;
        }

        _activationCancellation = new CancellationTokenSource();
        var cancellationToken = _activationCancellation.Token;
        _activationTask = Task.Run(() =>
        {
            var handles = new WaitHandle[] { _activationEvent, cancellationToken.WaitHandle };
            while (!cancellationToken.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles) != 0)
                {
                    break;
                }

                Dispatcher.BeginInvoke(() => _window?.ShowFromExternalActivation());
            }
        }, cancellationToken);
    }
}
