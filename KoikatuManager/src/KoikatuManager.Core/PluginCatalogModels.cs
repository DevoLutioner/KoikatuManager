namespace KoikatuManager.Core;

public enum PluginDependencyKind
{
    Hard,
    Soft,
    Unknown
}

public enum PluginSafetyClass
{
    Leaf,
    Foundation,
    RequiredByOthers,
    SharedAssembly,
    DuplicateGuid,
    SupportAssembly,
    Unknown
}

public enum PluginArtifactKind
{
    BepInExPlugin,
    SupportAssembly,
    ScriptPlugin
}

public sealed record PluginDependencyDescriptor(
    string Guid,
    string? MinimumVersion,
    PluginDependencyKind Kind);

public sealed record PluginCatalogEntry(
    string Id,
    GameInstanceId Instance,
    string Guid,
    string Name,
    string? Version,
    string Path,
    string FileName,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    string Sha256,
    bool HasPluginMetadata,
    IReadOnlyList<string> CoHostedGuids,
    IReadOnlyList<PluginDependencyDescriptor> Dependencies,
    IReadOnlyList<string> DependentGuids,
    string Category,
    string FunctionSummary,
    string ManagementHint,
    string? Repository,
    string? Homepage,
    string? LatestVersion,
    bool OnlineVerified,
    bool IsFoundation,
    bool CanQuarantine,
    PluginSafetyClass SafetyClass,
    string SafetyReason,
    PluginArtifactKind ArtifactKind = PluginArtifactKind.BepInExPlugin,
    string SourceLabel = "BepInEx/plugins",
    IReadOnlyList<string>? ManagedPaths = null);

public sealed record OfficialPluginRepositoryInfo(
    string Repository,
    string DisplayName,
    string? Description,
    string? LatestVersion,
    string WebUrl,
    DateTimeOffset CheckedAt,
    bool IsReachable);

public sealed record PluginCatalogSnapshot(
    int SchemaVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    IReadOnlyList<PluginCatalogEntry> Entries,
    IReadOnlyList<OfficialPluginRepositoryInfo> OfficialRepositories,
    int ParseFailureCount,
    bool UsedOnlineData,
    string OnlineStatus);

public sealed record PluginCatalogChangedEvent(
    GameInstanceId Instance,
    PluginCatalogSnapshot Snapshot);
