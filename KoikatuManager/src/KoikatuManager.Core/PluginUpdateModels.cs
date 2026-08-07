namespace KoikatuManager.Core;

public enum PluginUpdateFindingSeverity
{
    Info,
    Warning,
    Critical
}

public sealed record PluginReleaseDescriptor(
    string Id,
    string Repository,
    string Tag,
    string Name,
    DateTimeOffset PublishedAt,
    bool IsPrerelease,
    bool IsLatest,
    string AssetName,
    string DownloadUrl,
    long AssetSizeBytes,
    string? ExpectedSha256,
    string WebUrl,
    string NotesSummary);

public sealed record PluginReleaseCatalog(
    int SchemaVersion,
    GameInstanceId Instance,
    string PluginId,
    string Repository,
    DateTimeOffset CapturedAt,
    IReadOnlyList<PluginReleaseDescriptor> Releases,
    bool UsedOnlineData,
    string Status);

public sealed record PluginPackagePluginDescriptor(
    string Guid,
    string Name,
    string? Version,
    IReadOnlyList<PluginDependencyDescriptor> Dependencies);

public sealed record PluginPackageAssemblyDescriptor(
    string Path,
    string FileName,
    long SizeBytes,
    string Sha256,
    string? FileVersion,
    IReadOnlyList<PluginPackagePluginDescriptor> Plugins,
    bool ParseFailed,
    string ParseError);

public sealed record PluginUpdateFinding(
    PluginUpdateFindingSeverity Severity,
    string Code,
    string Title,
    string Detail);

public sealed record DownloadedPluginRelease(
    int SchemaVersion,
    GameInstanceId Instance,
    string PluginId,
    PluginReleaseDescriptor Release,
    string PackagePath,
    string PackageSha256,
    long PackageSizeBytes,
    IReadOnlyList<PluginPackageAssemblyDescriptor> Assemblies,
    string? MatchingAssemblyPath,
    string? MatchingPluginVersion,
    string VersionDirection,
    bool CanReplace,
    IReadOnlyList<PluginUpdateFinding> Findings,
    DateTimeOffset DownloadedAt);

public sealed record PluginReleaseDownloadedEvent(
    GameInstanceId Instance,
    DownloadedPluginRelease Package);

public sealed record PluginAiAvailability(
    bool IsAvailable,
    string Status,
    string? ExecutablePath,
    string? Version);

public sealed record PluginAiRequestPreview(
    int SchemaVersion,
    GameInstanceId Instance,
    string PluginName,
    string RedactedMetadata,
    int MetadataItemCount,
    int ReleaseCount,
    int ErrorEvidenceCount);

public sealed record PluginAiFinding(
    string Severity,
    string Title,
    string Evidence,
    string Recommendation);

public sealed record PluginAiDependencyAdvice(
    string Guid,
    string Status,
    string Recommendation,
    string Reason);

public sealed record PluginAiUpdateStep(
    int Order,
    string Action,
    string Validation,
    string RollbackTrigger);

public sealed record PluginAiAnalysisDocument(
    int SchemaVersion,
    string Summary,
    string RiskLevel,
    string RecommendedVersion,
    int Confidence,
    IReadOnlyList<PluginAiFinding> CompatibilityFindings,
    IReadOnlyList<PluginAiDependencyAdvice> DependencyAdvice,
    IReadOnlyList<PluginAiUpdateStep> UpdatePlan,
    string RollbackAdvice,
    string Disclaimer);

public sealed record PluginAiAnalysisResult(
    string AnalysisId,
    GameInstanceId Instance,
    DateTimeOffset CompletedAt,
    string AnalysisDirectory,
    string ReportPath,
    PluginAiAnalysisDocument Document,
    string? SubjectId = null,
    string? SubjectName = null);

public sealed record PluginAiAnalysisCompletedEvent(
    GameInstanceId Instance,
    PluginAiAnalysisResult Result);
