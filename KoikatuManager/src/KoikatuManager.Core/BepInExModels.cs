namespace KoikatuManager.Core;

public sealed record BepInExComponentStatus(
    string Name,
    bool Present,
    string Detail);

public sealed record BepInExEnvironmentStatus(
    int SchemaVersion,
    GameInstanceId Instance,
    DateTimeOffset CapturedAt,
    bool HasBepInExFolder,
    string? Version,
    bool CoreComplete,
    bool HasDoorstop,
    bool HasIpaLoader,
    bool HasHarmonyShimmer,
    bool HasVirtualizer,
    bool HasExtensibleSavePatcher,
    bool HasMainGameVrPatcher,
    bool HasNestedBepInExFolder,
    bool Healthy,
    IReadOnlyList<string> Issues,
    IReadOnlyList<BepInExComponentStatus> Components);

public sealed record BepInExKitStatus(
    int SchemaVersion,
    string KitVersion,
    string BepInExVersion,
    string KitRoot,
    bool Complete,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> CorruptFiles);

public sealed record BepInExEnvironmentChangedEvent(
    GameInstanceId Instance,
    BepInExEnvironmentStatus Status);
