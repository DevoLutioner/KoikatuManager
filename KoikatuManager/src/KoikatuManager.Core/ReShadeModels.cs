namespace KoikatuManager.Core;

public enum ReShadeFindingSeverity
{
    Info,
    Warning,
    Critical
}

public sealed record ReShadePresetDescriptor(
    string Id,
    GameInstanceId Instance,
    string Name,
    string Path,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    bool IsActive,
    IReadOnlyList<string> Techniques,
    IReadOnlyList<string> MissingEffectFiles,
    string? AfterPreviewPath,
    string? BeforePreviewPath,
    bool IsPortablePath);

public sealed record ReShadeScreenshotDescriptor(
    string Id,
    GameInstanceId Instance,
    string Path,
    string FileName,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    string Kind,
    string? PairedPath,
    string? PresetPath);

public sealed record ReShadeFinding(
    string Id,
    ReShadeFindingSeverity Severity,
    string Title,
    string Detail,
    string SuggestedAction);

public sealed record ReShadeConfigurationSummary(
    string? LoaderVersion,
    string? LoaderProductVersion,
    bool PerformanceMode,
    bool SaveBeforeShot,
    bool SavePresetFile,
    bool SaveOverlayShot,
    bool DepthReversed,
    bool DepthUpsideDown,
    IReadOnlyList<string> PreprocessorDefinitions,
    IReadOnlyList<string> TextureSearchRoots,
    string? IntermediateCachePath,
    bool SkipLoadingDisabledEffects,
    int ActiveTechniqueCount);

public sealed record ReShadeAddonDescriptor(
    string Id,
    GameInstanceId Instance,
    string Name,
    string Path,
    string FileName,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    string Sha256,
    string? Version,
    int? ApiVersion,
    bool IsLoaded,
    bool IsDisabled,
    string Status,
    string Source);

public sealed record ReShadeCatalogSnapshot(
    int SchemaVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    bool IsInstalled,
    string? LoaderPath,
    string? ConfigurationPath,
    string? ActivePresetPath,
    string? ScreenshotRoot,
    bool PerformanceMode,
    IReadOnlyList<string> EffectSearchRoots,
    IReadOnlyList<ReShadePresetDescriptor> Presets,
    IReadOnlyList<ReShadeScreenshotDescriptor> Screenshots,
    IReadOnlyList<ReShadeFinding> Findings,
    ReShadeConfigurationSummary? Configuration = null,
    IReadOnlyList<ReShadeAddonDescriptor>? Addons = null);

public sealed record ReShadeCatalogChangedEvent(
    GameInstanceId Instance,
    ReShadeCatalogSnapshot Snapshot);

public sealed record ReShadeAiAvailability(
    bool IsAvailable,
    string Status,
    string? ExecutablePath,
    string? Version);

public sealed record ReShadeAiRequestPreview(
    int SchemaVersion,
    GameInstanceId Instance,
    string PresetName,
    string BeforeImagePath,
    string AfterImagePath,
    string RedactedConfiguration,
    int ConfigurationItemCount,
    int AddonCount,
    IReadOnlyList<string> TransmittedFilePaths,
    string AnalysisMode = "PresetComparison");

public sealed record ReShadeAiScoreSet(
    int Exposure,
    int Contrast,
    int ColorBalance,
    int SkinTone,
    int Sharpness,
    int Mood);

public sealed record ReShadeAiVisualDifference(
    string Area,
    string Change,
    string Impact,
    int Confidence);

public sealed record ReShadeAiIssue(
    string Severity,
    string Code,
    string Title,
    string Evidence,
    string Recommendation,
    IReadOnlyList<string> PresetKeys);

public sealed record ReShadeAiRecommendation(
    int Priority,
    string Category,
    string Action,
    string Rationale,
    IReadOnlyList<string> ConfigurationHints);

public sealed record ReShadeAiPluginAdvice(
    string Plugin,
    string Status,
    string Recommendation,
    string Reason);

public sealed record ReShadeAiAnalysisDocument(
    int SchemaVersion,
    string Summary,
    ReShadeAiScoreSet Scores,
    IReadOnlyList<ReShadeAiVisualDifference> VisualDifferences,
    IReadOnlyList<ReShadeAiIssue> Issues,
    IReadOnlyList<ReShadeAiRecommendation> Recommendations,
    IReadOnlyList<ReShadeAiPluginAdvice> PluginAdvice,
    string Disclaimer);

public sealed record ReShadeAiAnalysisResult(
    string AnalysisId,
    GameInstanceId Instance,
    DateTimeOffset CompletedAt,
    string AnalysisDirectory,
    string ReportPath,
    ReShadeAiAnalysisDocument Document,
    string? SubjectName = null,
    string AnalysisMode = "PresetComparison");

public sealed record ReShadeAiAnalysisCompletedEvent(
    GameInstanceId Instance,
    ReShadeAiAnalysisResult Result);
