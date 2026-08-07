namespace KoikatuManager.Core;

public sealed record RunLocalAnalysisGroup(
    string RuleId,
    string Category,
    string Severity,
    string Title,
    int Count,
    string Evidence);

public sealed record RunLocalActionStep(
    OperationKind Kind,
    string SourcePath,
    string? DestinationPath,
    string Description);

public sealed record RunLocalActionDraft(
    string DraftId,
    string Title,
    string Category,
    string Risk,
    IReadOnlyList<RunLocalActionStep> Steps);

public sealed record RunLocalAnalysis(
    GameInstanceId Instance,
    string RunId,
    string Status,
    int CriticalCount,
    int WarningCount,
    int InfoCount,
    int AppliedCount,
    IReadOnlyList<RunLocalAnalysisGroup> Groups,
    IReadOnlyList<RunLocalActionDraft> ActionDrafts,
    string Summary);

public sealed record RunAiAvailability(
    bool IsAvailable,
    string Status,
    string? ExecutablePath,
    string? Version);

public sealed record RunAiRequestPreview(
    int SchemaVersion,
    GameInstanceId Instance,
    string RunId,
    string RunStatus,
    int EvidenceItemCount,
    int RelevantFindingCount,
    string LocalSummary,
    string RedactedEvidence);

public sealed record RunAiFinding(
    string Severity,
    string Title,
    string Evidence,
    string Reason);

public sealed record RunAiRecommendedAction(
    int Order,
    string? DraftId,
    string Action,
    string ExpectedResult,
    string Risk,
    string RollbackTrigger);

public sealed record RunAiAnalysisDocument(
    int SchemaVersion,
    string Summary,
    string RunType,
    string LikelyCause,
    int Confidence,
    IReadOnlyList<RunAiFinding> Findings,
    IReadOnlyList<RunAiRecommendedAction> RecommendedActions,
    string SafeRepairBoundaries,
    string AdditionalEvidenceNeeded,
    string Disclaimer);

public sealed record RunAiAnalysisResult(
    string AnalysisId,
    GameInstanceId Instance,
    DateTimeOffset CompletedAt,
    string AnalysisDirectory,
    string ReportPath,
    string RunId,
    RunAiAnalysisDocument Document);

public sealed record RunAiAnalysisCompletedEvent(
    GameInstanceId Instance,
    RunAiAnalysisResult Result);

public interface IRunAiAnalysisService
{
    RunAiAvailability GetAvailability();

    Task<RunLocalAnalysis> AnalyzeLocallyAsync(
        GameInstanceId instance,
        string runId,
        CancellationToken cancellationToken);

    Task<RunAiRequestPreview> BuildPreviewAsync(
        GameInstanceId instance,
        string runId,
        CancellationToken cancellationToken);

    Task<RunAiAnalysisResult> AnalyzeAsync(
        GameInstanceId instance,
        string runId,
        CancellationToken cancellationToken);

    OperationPlan BuildPlan(
        GameInstanceId instance,
        string runId,
        RunLocalActionDraft draft);
}
