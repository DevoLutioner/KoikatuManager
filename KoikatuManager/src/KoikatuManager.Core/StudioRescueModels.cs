namespace KoikatuManager.Core;

public enum StudioRescueHealth
{
    Unavailable,
    Warning,
    Protected,
    Incident
}

public sealed record AutosaveProtectionStatus(
    bool PluginInstalled,
    string? PluginPath,
    string? PluginVersion,
    bool ConfigFound,
    string ConfigPath,
    bool Enabled,
    int? IntervalMinutes,
    int? FileLimit,
    string Summary);

public sealed record StudioRescueStatus(
    int SchemaVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    StudioRescueHealth Health,
    AutosaveProtectionStatus Autosave,
    bool BridgeInstalled,
    bool BridgeLive,
    TimeSpan? HeartbeatAge,
    long HeartbeatSequence,
    string RescueStatus,
    string? ActiveOperation,
    DateTimeOffset? OperationStartedAt,
    int RepeatedErrorCount,
    string? LastCheckpointPath,
    DateTimeOffset? LastCheckpointAt,
    int CheckpointCount,
    long CheckpointBytes,
    bool HasUncleanSession,
    bool IncidentAcknowledged,
    string RecoveryRoot,
    string Summary,
    string? LatestIncidentPath = null,
    DateTimeOffset? LatestIncidentAt = null);

public sealed record StudioRescueStatusChangedEvent(
    GameInstanceId Instance,
    StudioRescueStatus Status);

public sealed record StudioIncidentAiAvailability(
    bool IsAvailable,
    string Status,
    string? ExecutablePath,
    string? Version);

public sealed record StudioIncidentAiRequestPreview(
    int SchemaVersion,
    GameInstanceId Instance,
    string IncidentName,
    string IncidentKind,
    string RedactedEvidence,
    int EvidenceItemCount,
    int RelevantLogLineCount,
    bool HasWindowsEvent,
    bool HasCrashDump);

public sealed record StudioIncidentAiFinding(
    string Severity,
    string Title,
    string Evidence,
    string Reason);

public sealed record StudioIncidentAiAction(
    int Order,
    string Action,
    string ExpectedResult,
    string Risk,
    string RollbackTrigger);

public sealed record StudioIncidentAiAnalysisDocument(
    int SchemaVersion,
    string Summary,
    string IncidentType,
    string LikelyCause,
    int Confidence,
    IReadOnlyList<StudioIncidentAiFinding> Findings,
    IReadOnlyList<StudioIncidentAiAction> RecommendedActions,
    string SafeRepairBoundaries,
    string AdditionalEvidenceNeeded,
    string Disclaimer);

public sealed record StudioIncidentAiAnalysisResult(
    string AnalysisId,
    GameInstanceId Instance,
    DateTimeOffset CompletedAt,
    string AnalysisDirectory,
    string ReportPath,
    string IncidentPath,
    StudioIncidentAiAnalysisDocument Document);

public sealed record StudioIncidentAiAnalysisCompletedEvent(
    GameInstanceId Instance,
    StudioIncidentAiAnalysisResult Result);
