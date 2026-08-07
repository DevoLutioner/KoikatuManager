namespace KoikatuManager.Core;

public interface IGameManagementModule
{
    ModuleDescriptor Descriptor { get; }
    Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken);
    Task OnInstanceChangedAsync(GameInstanceDescriptor instance, CancellationToken cancellationToken);
    Task OnGameStartedAsync(GameStartedEvent gameEvent, CancellationToken cancellationToken);
    Task OnGameExitedAsync(GameExitedEvent gameEvent, CancellationToken cancellationToken);
    Task ShutdownAsync(CancellationToken cancellationToken);
}

public sealed class ModuleContext
{
    public required IGameInstanceService Instances { get; init; }
    public required IOperationService Operations { get; init; }
    public required IBackupService Backups { get; init; }
    public required IRestoreService Restore { get; init; }
    public required IReportStore Reports { get; init; }
    public required IEventBus Events { get; init; }
    public required IToolRegistry Tools { get; init; }
    public required IRuntimeMonitorService RuntimeMonitor { get; init; }
    public required ICharacterCardService CharacterCards { get; init; }
    public required IResourceLibraryService ResourceLibrary { get; init; }
    public required IModIndexService ModIndex { get; init; }
    public required IPluginCatalogService PluginCatalog { get; init; }
    public required IPluginUpdateService PluginUpdates { get; init; }
    public required IPluginAiAnalysisService PluginAi { get; init; }
    public required IReShadeService ReShade { get; init; }
    public required IReShadeAiAnalysisService ReShadeAi { get; init; }
    public required IOfficialModSourceService OfficialModSource { get; init; }
    public required IGameBridgeService GameBridge { get; init; }
    public required IStudioRescueService StudioRescue { get; init; }
    public required IRunAiAnalysisService RunAi { get; init; }
    public required IInstanceDataToolsService DataTools { get; init; }
    public required IBepInExService BepInEx { get; init; }
}

public interface IBepInExService
{
    Task<BepInExEnvironmentStatus> InspectAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<BepInExKitStatus> GetKitStatusAsync(
        CancellationToken cancellationToken);

    OperationPlan BuildInstallPlan(
        GameInstanceId instance);
}

public interface IInstanceDataToolsService
{
    Task<MmdPlaylistInspection> InspectMmdPlaylistAsync(
        GameInstanceId source,
        GameInstanceId destination,
        CancellationToken cancellationToken);

    OperationPlan BuildMmdPlaylistPlan(
        GameInstanceId source,
        GameInstanceId destination,
        MmdPlaylistInspection inspection);

    Task<UserDataLinkInspection> InspectUserDataLinkAsync(
        GameInstanceId destination,
        GameInstanceId source,
        string folderName,
        CancellationToken cancellationToken);

    OperationPlan BuildUserDataLinkPlan(
        GameInstanceId destination,
        GameInstanceId source,
        UserDataLinkInspection inspection);

    Task<StilettoSyncInspection> InspectStilettoAsync(
        GameInstanceId source,
        GameInstanceId destination,
        CancellationToken cancellationToken);

    OperationPlan BuildStilettoSyncPlan(
        GameInstanceId source,
        GameInstanceId destination,
        StilettoSyncInspection inspection);

    Task<ReShadeDedupeInspection> InspectReShadeDedupeAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    OperationPlan BuildReShadeDedupePlan(
        GameInstanceId instance,
        ReShadeDedupeInspection inspection);
}

public interface IGameInstanceService
{
    string ConfigurationPath { get; }
    string ProfileRoot { get; }
    GameInstanceDescriptor Get(GameInstanceId id);
    IReadOnlyList<GameInstanceDescriptor> GetAll();
    Task<GameInstanceDescriptor> RefreshAsync(GameInstanceId id, CancellationToken cancellationToken);
    Task<IReadOnlyList<GamePackCandidate>> DiscoverAsync(
        IReadOnlyList<string>? additionalSearchRoots,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken);
    Task<GameInstanceDescriptor> ConfigureAsync(
        GameInstanceId id,
        string rootPath,
        CancellationToken cancellationToken);
    Task<GameInstanceDescriptor> AddAsync(
        string rootPath,
        string? displayName,
        CancellationToken cancellationToken);
    Task RemoveAsync(
        GameInstanceId id,
        CancellationToken cancellationToken);
    Task<GameInstanceDescriptor> ConfigureContentPathAsync(
        GameInstanceId id,
        InstanceContentPathKind kind,
        string? path,
        CancellationToken cancellationToken);
    GameInstanceDescriptor? GetAlternative(GameInstanceId id);
    bool IsPathAllowed(GameInstanceId id, string path, bool allowUserData = false);
    bool IsGameRunning(GameInstanceId id);
}

public interface IOperationService
{
    Task<OperationResult> ExecuteAsync(
        OperationPlan plan,
        bool confirmed,
        CancellationToken cancellationToken);
}

public interface IBackupService
{
    Task<BackupRecord> BackupAsync(
        GameInstanceId instance,
        string runId,
        string actionId,
        string sourcePath,
        OperationKind kind,
        CancellationToken cancellationToken,
        bool allowUserData = false,
        GameInstanceId? sourceInstance = null);
}

public interface IRestoreService
{
    Task<OperationResult> RestoreRunAsync(
        GameInstanceId instance,
        string runId,
        bool confirmed,
        CancellationToken cancellationToken);
}

public interface IReportStore
{
    string GetRunDirectory(GameInstanceId instance, string runId);
    Task SaveRunAsync(RunRecord record, CancellationToken cancellationToken);
    Task<IReadOnlyList<RunRecord>> ListRunsAsync(GameInstanceId? instance, CancellationToken cancellationToken);
}

public interface IToolAdapter
{
    string Id { get; }
    Task<ToolResult> ExecuteAsync(
        ToolRequest request,
        IProgress<ToolEvent>? progress,
        CancellationToken cancellationToken);
}

public interface IToolRegistry
{
    IReadOnlyCollection<string> RegisteredIds { get; }
    IToolAdapter GetRequired(string id);
}

public interface IEventBus
{
    IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler);
    Task PublishAsync<TEvent>(TEvent value);
}

public interface ISettingsStore
{
    Task<ManagerSettings> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(ManagerSettings settings, CancellationToken cancellationToken);
}

public interface IResourceProvider
{
    string Id { get; }
    IReadOnlySet<string> SupportedResourceTypes { get; }
    Task<ResourcePage> QueryAsync(ResourceQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> DiscoverRootsAsync(GameInstanceDescriptor instance, CancellationToken cancellationToken);
}

public interface IResourceIndex
{
    Task UpdateAsync(IAsyncEnumerable<ResourceDescriptor> resources, CancellationToken cancellationToken);
    Task<ResourcePage> SearchAsync(ResourceQuery query, CancellationToken cancellationToken);
}

public interface IThumbnailProvider
{
    Task<string?> GetThumbnailAsync(ResourceDescriptor resource, CancellationToken cancellationToken);
}

public interface IRuntimeMonitorService
{
    Task<RuntimeSnapshot> CaptureAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<WorkingSetTrimResult> TrimWorkingSetAsync(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken);

    Task ForceCloseProcessAsync(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken);
}

public interface ICharacterCardService
{
    Task<CharacterCardPage> QueryAsync(
        CharacterCardQuery query,
        CancellationToken cancellationToken);

    Task<CharacterCardAnalysis> AnalyzeAsync(
        CharacterCardEntry entry,
        CancellationToken cancellationToken);
}

public interface IResourceLibraryService
{
    Task<IReadOnlyList<ResourceFolderDescriptor>> GetFoldersAsync(
        GameInstanceId instance,
        ManagedResourceKind kind,
        CancellationToken cancellationToken);

    Task<ManagedResourcePage> QueryAsync(
        ManagedResourceQuery query,
        CancellationToken cancellationToken);

    Task<ResourceHashAnalysis> AnalyzeAsync(
        ManagedResourceEntry entry,
        CancellationToken cancellationToken);

    OperationPlan BuildCreateFolderPlan(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string parentRelativePath,
        string folderName);

    OperationPlan BuildRenameFolderPlan(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string relativePath,
        string newFolderName);

    OperationPlan BuildRenamePlan(
        ManagedResourceEntry entry,
        string newFileName);

    OperationPlan BuildMovePlan(
        IReadOnlyList<ManagedResourceEntry> entries,
        string destinationRelativeFolder);

    OperationPlan BuildCopyToInstancePlan(
        IReadOnlyList<ManagedResourceEntry> entries,
        GameInstanceId destinationInstance,
        string destinationRelativeFolder);

    OperationPlan BuildQuarantinePlan(IReadOnlyList<ManagedResourceEntry> entries);
}

public interface IModIndexService
{
    Task<ModIndexSnapshot> ScanAsync(
        GameInstanceId instance,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken);

    Task<ModIndexSnapshot?> GetLatestAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<SceneDependencyAnalysis> AnalyzeSceneAsync(
        GameInstanceId instance,
        string scenePath,
        CancellationToken cancellationToken);

    Task<CharacterCardDependencyAnalysis> AnalyzeCharacterCardAsync(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string cardPath,
        CancellationToken cancellationToken);

    OperationPlan BuildCopyDependencyPlan(
        GameInstanceId destinationInstance,
        SceneDependencyDescriptor dependency);

    OperationPlan BuildQuarantineConflictPlan(
        GameInstanceId instance,
        ModPackageDescriptor package);
}

public interface IPluginCatalogService
{
    Task<PluginCatalogSnapshot> ScanAsync(
        GameInstanceId instance,
        bool refreshOnline,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken);

    Task<PluginCatalogSnapshot?> GetLatestAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    OperationPlan BuildQuarantinePlan(
        GameInstanceId instance,
        PluginCatalogEntry plugin);
}

public interface IPluginUpdateService
{
    Task<PluginReleaseCatalog> GetReleasesAsync(
        GameInstanceId instance,
        PluginCatalogEntry plugin,
        bool refreshOnline,
        CancellationToken cancellationToken);

    Task<DownloadedPluginRelease> DownloadAsync(
        GameInstanceId instance,
        PluginCatalogSnapshot snapshot,
        PluginCatalogEntry plugin,
        PluginReleaseDescriptor release,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken);

    OperationPlan BuildReplacePlan(
        GameInstanceId instance,
        PluginCatalogEntry plugin,
        DownloadedPluginRelease package);
}

public interface IPluginAiAnalysisService
{
    PluginAiAvailability GetAvailability();

    PluginAiRequestPreview BuildPreview(
        PluginCatalogEntry plugin,
        IReadOnlyList<PluginReleaseDescriptor> releases);

    Task<PluginAiAnalysisResult> AnalyzeAsync(
        PluginCatalogEntry plugin,
        IReadOnlyList<PluginReleaseDescriptor> releases,
        CancellationToken cancellationToken);
}

public interface IReShadeService
{
    Task<ReShadeCatalogSnapshot> InspectAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    OperationPlan BuildActivatePresetPlan(
        GameInstanceId instance,
        ReShadePresetDescriptor preset);

    OperationPlan BuildPortablePathPlan(
        GameInstanceId instance,
        ReShadeCatalogSnapshot snapshot);

    OperationPlan BuildEffectLoadingModePlan(
        GameInstanceId instance,
        ReShadeCatalogSnapshot snapshot,
        bool loadOnlyEnabledEffects);

    OperationPlan BuildCopyPresetPlan(
        ReShadePresetDescriptor preset,
        GameInstanceId destinationInstance);

    OperationPlan BuildQuarantineAddonPlan(
        GameInstanceId instance,
        ReShadeAddonDescriptor addon);
}

public interface IReShadeAiAnalysisService
{
    ReShadeAiAvailability GetAvailability();

    ReShadeAiRequestPreview BuildPreview(
        ReShadeCatalogSnapshot snapshot,
        ReShadePresetDescriptor preset);

    ReShadeAiRequestPreview BuildScreenshotPreview(
        ReShadeCatalogSnapshot snapshot,
        ReShadeScreenshotDescriptor screenshot);

    Task<ReShadeAiAnalysisResult> AnalyzeAsync(
        ReShadeCatalogSnapshot snapshot,
        ReShadePresetDescriptor preset,
        CancellationToken cancellationToken);

    Task<ReShadeAiAnalysisResult> AnalyzeScreenshotAsync(
        ReShadeCatalogSnapshot snapshot,
        ReShadeScreenshotDescriptor screenshot,
        CancellationToken cancellationToken);
}

public interface IOfficialModSourceService
{
    Task<IReadOnlyList<OnlineModCandidate>> SearchAsync(
        string query,
        CancellationToken cancellationToken);

    Task<DownloadedModPackage> DownloadAsync(
        GameInstanceId instance,
        OnlineModCandidate candidate,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken);

    OperationPlan BuildInstallPlan(
        GameInstanceId instance,
        DownloadedModPackage package);
}

public interface IGameBridgeService
{
    Task<BridgeInstallationStatus> GetInstallationStatusAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    OperationPlan BuildInstallPlan(GameInstanceId instance);

    Task EnsureInstanceMarkerAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<BridgeRuntimeSnapshot?> ReadSnapshotAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken,
        string? processName = null);

    Task<string> SendCommandAsync(
        GameInstanceId instance,
        BridgeCommandKind command,
        CancellationToken cancellationToken,
        string? targetProcessName = null);
}

public interface IStudioRescueService
{
    Task<StudioRescueStatus> InspectAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<string?> CaptureUnexpectedProcessExitAsync(
        GameInstanceId instance,
        RuntimeSnapshot snapshot,
        BridgeRuntimeSnapshot? lastBridgeSnapshot,
        CancellationToken cancellationToken);

    Task<string?> CapturePendingSessionEvidenceAsync(
        GameInstanceId instance,
        BridgeRuntimeSnapshot? lastBridgeSnapshot,
        CancellationToken cancellationToken);

    Task<bool> AcknowledgeIncidentAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task MarkIntentionalShutdownAsync(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken);

    OperationPlan BuildEnableAutosavePlan(GameInstanceId instance);
}

public interface IStudioIncidentAiAnalysisService
{
    StudioIncidentAiAvailability GetAvailability();

    StudioIncidentAiRequestPreview BuildPreview(
        GameInstanceId instance,
        string incidentPath);

    Task<StudioIncidentAiAnalysisResult> AnalyzeAsync(
        GameInstanceId instance,
        string incidentPath,
        CancellationToken cancellationToken);
}
