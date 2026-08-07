using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoikatuManager.Core;

public static class ManagerApi
{
    public const int ModuleApiVersion = 2;
    public const int ReportSchemaVersion = 2;
    public const int SettingsSchemaVersion = 1;
    public const int BackendProtocolVersion = 2;
}

[JsonConverter(typeof(GameInstanceIdJsonConverter))]
public readonly record struct GameInstanceId : IComparable<GameInstanceId>
{
    public static readonly GameInstanceId Legacy = new("legacy");
    public static readonly GameInstanceId HF4 = new("hf4");

    public GameInstanceId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > 64 ||
            value.Any(character =>
                !char.IsLetterOrDigit(character) &&
                character is not '-' and not '_' and not '.'))
        {
            throw new ArgumentException(
                "Instance IDs may contain only letters, digits, '-', '_' and '.'.",
                nameof(value));
        }

        Value = value.Trim().ToLowerInvariant();
    }

    public string Value { get; }

    public static GameInstanceId CreateCustom() =>
        new($"pack-{Guid.NewGuid():N}");

    public int CompareTo(GameInstanceId other) =>
        StringComparer.OrdinalIgnoreCase.Compare(Value, other.Value);

    public override string ToString() => Value ?? string.Empty;
}

public sealed class GameInstanceIdJsonConverter : JsonConverter<GameInstanceId>
{
    public override GameInstanceId Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return new GameInstanceId(
            string.IsNullOrWhiteSpace(value)
                ? throw new JsonException("Game instance ID is missing.")
                : value);
    }

    public override void Write(
        Utf8JsonWriter writer,
        GameInstanceId value,
        JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public enum GameApplication
{
    Studio,
    Game,
    VR
}

public enum RiskLevel
{
    None,
    Low,
    Medium,
    High
}

public enum FindingSeverity
{
    Info,
    Warning,
    Critical
}

public enum OperationKind
{
    ReadOnly,
    CreateDirectory,
    CreateJunction,
    CopyFile,
    MoveFile,
    MoveDirectory,
    MoveToQuarantine,
    ReplaceFile,
    RestoreFile,
    UpdateIniValue
}

public sealed record GameInstanceDescriptor(
    GameInstanceId Id,
    string DisplayName,
    string RootPath,
    string BepInExPath,
    IReadOnlyList<string> LogPaths,
    IReadOnlyList<string> ModRoots,
    IReadOnlyDictionary<GameApplication, string> Executables,
    bool IsAvailable,
    IReadOnlyList<string> ConfigurationWarnings,
    InstanceContentPaths? ContentPaths = null);

public sealed record HealthFinding(
    string Id,
    string RuleId,
    FindingSeverity Severity,
    string Category,
    string Title,
    string Description,
    int Count,
    string Evidence,
    string? ActionId,
    RiskLevel Risk,
    bool CanApply);

public sealed record OperationStep(
    string Id,
    OperationKind Kind,
    string SourcePath,
    string? DestinationPath,
    string Description,
    bool AllowUserData = false,
    GameInstanceId? DestinationInstance = null,
    GameInstanceId? SourceInstance = null,
    string? IniSection = null,
    string? IniKey = null,
    string? IniValue = null);

public sealed record OperationPlan(
    string Id,
    GameInstanceId Instance,
    string ModuleId,
    string Title,
    RiskLevel Risk,
    bool RequiresConfirmation,
    bool RequiresGameStopped,
    bool SupportsRollback,
    IReadOnlyList<OperationStep> Steps);

public sealed record OperationResult(
    string PlanId,
    bool Succeeded,
    string RunId,
    IReadOnlyList<string> Messages,
    IReadOnlyList<BackupRecord> Backups);

public sealed record BackupRecord(
    string ActionId,
    OperationKind Kind,
    string OriginalPath,
    string BackupPath,
    string Sha256Before,
    string? Sha256After,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    string? DestinationPath = null,
    GameInstanceId? DestinationInstance = null,
    bool OriginalExisted = true,
    GameInstanceId? SourceInstance = null);

public sealed record RunRecord(
    int SchemaVersion,
    string RunId,
    GameInstanceId Instance,
    GameApplication Application,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Status,
    int CriticalCount,
    int WarningCount,
    int AppliedCount,
    string ReportPath);

public sealed record ResourceDescriptor(
    string Id,
    string ResourceType,
    GameInstanceId Instance,
    string Path,
    long SizeBytes,
    DateTimeOffset ModifiedAt,
    string Sha256,
    string? Title,
    string? Author,
    IReadOnlyList<string> Tags,
    string? PreviewPath,
    IReadOnlyList<string> Dependencies);

public sealed record ResourceQuery(
    GameInstanceId Instance,
    string? SearchText,
    string? ResourceType,
    int Offset,
    int Limit);

public sealed record ResourcePage(
    IReadOnlyList<ResourceDescriptor> Items,
    int Offset,
    int TotalCount,
    bool HasMore);

public sealed record NavigationDefinition(
    string Id,
    string Title,
    string IconGlyph,
    int Order);

public sealed record ModuleDescriptor(
    string Id,
    string DisplayName,
    Version Version,
    int RequiredApiVersion,
    IReadOnlySet<GameInstanceId> SupportedInstances,
    IReadOnlySet<GameApplication> SupportedApplications,
    IReadOnlySet<string> Capabilities,
    IReadOnlyList<NavigationDefinition> Navigation);

public sealed record ToolRequest(
    string Operation,
    GameInstanceId Instance,
    GameApplication Application,
    IReadOnlyDictionary<string, string> Arguments);

public sealed record ToolEvent(
    int SchemaVersion,
    string Type,
    DateTimeOffset Timestamp,
    string JsonData);

public sealed record ToolResult(
    int ExitCode,
    string? RunId,
    string? ReportPath,
    bool Blocked,
    IReadOnlyList<HealthFinding> Findings,
    IReadOnlyList<string> Messages);

public sealed record ManagerSettings(
    int SchemaVersion,
    GameInstanceId LastInstance,
    GameApplication LastApplication,
    string Resolution,
    string WindowMode,
    int Quality,
    int Monitor,
    double WindowLeft,
    double WindowTop,
    double WindowWidth,
    double WindowHeight,
    AiBackendKind AiBackend = AiBackendKind.Codex,
    string DeepSeekApiKey = "",
    string DeepSeekModel = "deepseek-chat",
    string OpencodeModel = "");

public enum AiBackendKind
{
    Codex,
    DeepSeek,
    Opencode
}

public sealed record InstanceChangedEvent(GameInstanceDescriptor Instance);
public sealed record ScanProgressEvent(GameInstanceId Instance, string Message, int? Percent);
public sealed record FindingDiscoveredEvent(GameInstanceId Instance, HealthFinding Finding);
public sealed record OperationCompletedEvent(GameInstanceId Instance, OperationResult Result);
public sealed record GameStartedEvent(GameInstanceId Instance, GameApplication Application, int ProcessId);
public sealed record GameExitedEvent(GameInstanceId Instance, GameApplication Application, int ExitCode, TimeSpan Duration);
public sealed record ResourceChangedEvent(GameInstanceId Instance, string ResourceType, string Path);
