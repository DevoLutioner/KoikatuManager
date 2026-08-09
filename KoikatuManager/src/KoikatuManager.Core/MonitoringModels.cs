namespace KoikatuManager.Core;

public sealed record RuntimeProcessSnapshot(
    int ProcessId,
    string ProcessName,
    string ApplicationLabel,
    DateTimeOffset StartedAt,
    TimeSpan Uptime,
    double CpuPercent,
    long WorkingSetBytes,
    long PrivateBytes,
    long VirtualBytes,
    int ThreadCount,
    int HandleCount,
    bool Responding,
    bool InstancePathVerified);

public sealed record SystemMemorySnapshot(
    long TotalBytes,
    long AvailableBytes,
    int LoadPercent);

public sealed record SceneObservation(
    string? CandidatePath,
    DateTimeOffset? ModifiedAt,
    string Confidence,
    string Activity,
    double? LastLoadSeconds,
    DateTimeOffset? LogUpdatedAt);

public sealed record ReShadeObservation(
    bool IsInstalled,
    string? ConfigurationPath,
    string? PresetPath,
    string PresetName,
    int EnabledTechniqueCount,
    IReadOnlyList<string> EnabledTechniques,
    bool PerformanceMode);

public sealed record RenderHealthSnapshot(
    int MaterialWarnings,
    int ShaderWarnings,
    int Exceptions,
    int OutOfMemoryEvents,
    string Summary);

public sealed record PhysicsPluginObservation(
    string Id,
    string DisplayName,
    bool IsInstalled,
    bool IsEnabled,
    string? Version,
    bool IsLoaded,
    bool IsActive,
    int ErrorCount,
    string State,
    string Detail,
    string? Path);

public sealed record PhysicsIntegrationSnapshot(
    PhysicsPluginObservation SomaDynamics,
    PhysicsPluginObservation MmdDynamicBoneStabilizer,
    IReadOnlyList<string> ActiveLegacyConflicts,
    string OverallStatus,
    string? LogPath,
    IReadOnlyList<string> RecentEvents);

public sealed record RuntimeSnapshot(
    int SchemaVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    RuntimeProcessSnapshot? Process,
    SystemMemorySnapshot SystemMemory,
    SceneObservation Scene,
    ReShadeObservation ReShade,
    RenderHealthSnapshot RenderHealth,
    PhysicsIntegrationSnapshot? Physics = null);

public sealed record WorkingSetTrimResult(
    int ProcessId,
    long BeforeBytes,
    long AfterBytes,
    long ReleasedBytes,
    DateTimeOffset CompletedAt);

public enum CharacterCardKind
{
    All,
    Female,
    Male
}

public sealed record CharacterCardQuery(
    GameInstanceId Instance,
    CharacterCardKind Kind,
    string? SearchText,
    int Offset,
    int Limit);

public sealed record CharacterCardEntry(
    string Id,
    GameInstanceId Instance,
    CharacterCardKind Kind,
    string Name,
    string Path,
    long SizeBytes,
    DateTimeOffset ModifiedAt);

public sealed record CharacterCardPage(
    IReadOnlyList<CharacterCardEntry> Items,
    int Offset,
    int TotalCount,
    bool HasMore);

public sealed record CharacterCardAnalysis(
    string Path,
    string Sha256,
    IReadOnlyList<string> DuplicatePaths,
    int CandidateCount,
    bool IsPartial);
