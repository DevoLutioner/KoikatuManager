namespace KoikatuManager.Core;

public enum ManagedResourceKind
{
    FemaleCharacter,
    MaleCharacter,
    StudioScene
}

public sealed record ResourceFolderDescriptor(
    GameInstanceId Instance,
    ManagedResourceKind Kind,
    string Name,
    string FullPath,
    string RelativePath,
    int DirectFileCount,
    IReadOnlyList<ResourceFolderDescriptor> Children);

public sealed record ManagedResourceEntry(
    string Id,
    GameInstanceId Instance,
    ManagedResourceKind Kind,
    string Name,
    string FullPath,
    string RelativePath,
    string RelativeFolder,
    long SizeBytes,
    DateTimeOffset ModifiedAt);

public sealed record ManagedResourceQuery(
    GameInstanceId Instance,
    ManagedResourceKind Kind,
    string? RelativeFolder,
    bool IncludeSubfolders,
    string? SearchText,
    int Offset,
    int Limit);

public sealed record ManagedResourcePage(
    IReadOnlyList<ManagedResourceEntry> Items,
    int Offset,
    int TotalCount,
    bool HasMore);

public sealed record ResourceHashAnalysis(
    string Path,
    string Sha256,
    IReadOnlyList<string> DuplicatePaths,
    int CandidateCount,
    bool IsPartial);

public enum ModPackageKind
{
    Zipmod,
    Plugin
}

public sealed record ModPackageDescriptor(
    string Id,
    GameInstanceId Instance,
    ModPackageKind Kind,
    string Path,
    string FileName,
    string? Guid,
    string? Name,
    string? Version,
    string? Author,
    string? Website,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    bool IsCorrupt,
    string? Error);

public sealed record ModConflictDescriptor(
    string Guid,
    IReadOnlyList<ModPackageDescriptor> Packages,
    string Summary);

public sealed record ModIndexSnapshot(
    int SchemaVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    IReadOnlyList<ModPackageDescriptor> Packages,
    IReadOnlyList<ModConflictDescriptor> Conflicts,
    int CorruptCount);

public enum DependencyState
{
    Installed,
    Missing,
    Conflict,
    AvailableInOtherInstance,
    Unknown
}

public sealed record SceneDependencyDescriptor(
    string Guid,
    DependencyState State,
    string? InstalledPath,
    string? OtherInstancePath,
    string Evidence,
    string SuggestedAction);

public sealed record SceneDependencyAnalysis(
    GameInstanceId Instance,
    string ScenePath,
    DateTimeOffset AnalyzedAt,
    IReadOnlyList<SceneDependencyDescriptor> Dependencies,
    IReadOnlyList<string> ExtractedTokens,
    bool UsedRuntimeLog);

public sealed record CharacterCardDependencyDescriptor(
    string Guid,
    DependencyState State,
    bool IsLikelyBaseGame,
    string? InstalledPath,
    string? OtherInstancePath,
    string Evidence,
    string SuggestedAction);

public sealed record CharacterCardDependencyAnalysis(
    GameInstanceId Instance,
    ManagedResourceKind Kind,
    string CardPath,
    DateTimeOffset AnalyzedAt,
    IReadOnlyList<CharacterCardDependencyDescriptor> Dependencies,
    IReadOnlyList<string> ExtractedTokens,
    bool UsedRuntimeLog);

public sealed record OnlineModCandidate(
    string ProviderId,
    string Repository,
    string DisplayName,
    string Version,
    string AssetName,
    string DownloadUrl,
    long SizeBytes,
    string WebUrl);

public sealed record DownloadedModPackage(
    string ProviderId,
    string SourceUrl,
    string StagingPath,
    string Sha256,
    long SizeBytes,
    IReadOnlyList<string> InstallableFiles);

public sealed record BridgeRuntimeSnapshot(
    int SchemaVersion,
    string BridgeVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    string ProcessName,
    int ProcessId,
    string ActiveUnityScene,
    string? StudioScenePath,
    int CharacterCount,
    int ObjectCount,
    int RendererCount,
    int MaterialCount,
    int ShaderCount,
    int TextureCount,
    long TextureMemoryBytes,
    long ManagedMemoryBytes,
    long UnityAllocatedBytes,
    int SelectedObjectCount,
    string Status,
    long HeartbeatSequence = 0,
    string? ActiveOperation = null,
    DateTimeOffset? OperationStartedAt = null,
    int RepeatedErrorCount = 0,
    string? LastCheckpointPath = null,
    DateTimeOffset? LastCheckpointAt = null,
    string RescueStatus = "Unavailable",
    string? ActiveSubject = null,
    string? LastSceneSubject = null,
    int OperationObjectCount = 0,
    DateTimeOffset? OperationLastProgressAt = null);

public enum BridgeCommandKind
{
    CaptureSnapshot,
    CollectGarbage,
    UnloadUnusedAssets,
    AutoCleanup,
    CreateRescueCheckpoint
}

public sealed record BridgeCommand(
    int SchemaVersion,
    string CommandId,
    BridgeCommandKind Kind,
    DateTimeOffset RequestedAt);

public sealed record BridgeInstallationStatus(
    GameInstanceId Instance,
    bool IsBuilt,
    bool IsInstalled,
    string SourcePath,
    string InstalledPath,
    string Status,
    bool IsCurrent = false);

public sealed record ResourceLibraryChangedEvent(
    GameInstanceId Instance,
    ManagedResourceKind Kind,
    string Path,
    string Change);

public sealed record ModIndexChangedEvent(GameInstanceId Instance, ModIndexSnapshot Snapshot);
public sealed record BridgeSnapshotEvent(GameInstanceId Instance, BridgeRuntimeSnapshot Snapshot);
