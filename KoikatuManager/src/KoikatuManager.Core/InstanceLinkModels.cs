namespace KoikatuManager.Core;

public sealed record InstanceDataLinkDescriptor(
    string Name,
    string LinkPath,
    string? TargetPath,
    bool IsLinked,
    bool TargetExists,
    string? PreservedPath,
    bool PreservedExists,
    bool HasPhysicalData,
    string StateText,
    bool IsBuiltIn = false,
    bool IsCustom = false,
    bool IsDiscovered = false);

public sealed record InstanceDataLinkInspection(
    GameInstanceId Instance,
    string InstanceRoot,
    IReadOnlyList<InstanceDataLinkDescriptor> Links,
    int LinkedCount,
    int FemaleCount,
    int MaleCount,
    int SceneCount,
    string Summary);

public sealed record InstanceLinkSyncResult(
    GameInstanceId Instance,
    GameInstanceId SharedInstance,
    DateTimeOffset AppliedAt,
    string BackupRoot,
    string ManifestPath,
    IReadOnlyList<string> CreatedLinks,
    IReadOnlyList<string> PreservedDirectories,
    string Summary);

public interface IInstanceLinkService
{
    Task<InstanceDataLinkInspection> InspectAsync(
        GameInstanceId instance,
        IReadOnlyList<string>? additionalDirectories,
        CancellationToken cancellationToken);

    string NormalizeRelativeDirectory(string relativeDirectory);

    Task SetCustomDirectoriesAsync(
        GameInstanceId instance,
        IReadOnlyList<string> relativeDirectories,
        CancellationToken cancellationToken);

    Task<InstanceLinkSyncResult> SyncAsync(
        GameInstanceId instance,
        GameInstanceId sharedInstance,
        IReadOnlyList<string> relativeDirectories,
        bool confirmed,
        CancellationToken cancellationToken);

    Task<InstanceLinkSyncResult> RestoreAsync(
        GameInstanceId instance,
        bool confirmed,
        CancellationToken cancellationToken);
}
