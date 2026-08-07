namespace KoikatuManager.Core;

public sealed record MmdPlaylistInspection(
    GameInstanceId SourceInstance,
    GameInstanceId DestinationInstance,
    string SourcePlaylistPath,
    string DestinationPlaylistPath,
    string SourceIniPath,
    string DestinationIniPath,
    bool SourcePlaylistExists,
    bool DestinationPlaylistExists,
    string? SourceConfiguredDefaultList,
    string? DestinationConfiguredDefaultList,
    int DanceCount);

public sealed record UserDataLinkInspection(
    GameInstanceId SourceInstance,
    GameInstanceId DestinationInstance,
    string FolderName,
    string SourceFolderPath,
    string DestinationFolderPath,
    bool SourceExists,
    bool DestinationExists,
    bool DestinationIsLink,
    string? LinkTarget);

public sealed record StilettoSyncInspection(
    GameInstanceId SourceInstance,
    GameInstanceId DestinationInstance,
    string SourceDirectory,
    string DestinationDirectory,
    bool FlagsIdentical,
    IReadOnlyList<string> FilesToCopy,
    IReadOnlyList<string> FilesToReplace);

public sealed record ReShadeDedupeEntry(
    string RelativePath,
    string Sha256,
    DateTimeOffset ModifiedAt,
    long SizeBytes);

public sealed record ReShadeDedupeGroup(
    string EffectName,
    ReShadeDedupeEntry Kept,
    IReadOnlyList<ReShadeDedupeEntry> Removed);

public sealed record ReShadeDedupeInspection(
    GameInstanceId Instance,
    string ShaderRoot,
    int TotalEffects,
    int DuplicateGroups,
    IReadOnlyList<ReShadeDedupeGroup> Groups);
