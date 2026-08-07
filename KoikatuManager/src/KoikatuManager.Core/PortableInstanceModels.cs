namespace KoikatuManager.Core;

public enum GamePackFlavor
{
    Unknown,
    Legacy,
    HfPatch
}

public sealed record GamePackCandidate(
    string RootPath,
    string DisplayName,
    GamePackFlavor Flavor,
    string? PackVersion,
    int ConfidenceScore,
    IReadOnlySet<GameApplication> AvailableApplications,
    bool HasBepInEx,
    bool HasUserData,
    bool HasMods,
    IReadOnlyList<string> Evidence);

public sealed record GameInstancePathConfiguration(
    int SchemaVersion,
    string? LegacyRoot,
    string? Hf4Root,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<GameInstanceConfiguration>? Instances = null);

public enum InstanceContentPathKind
{
    FemaleCharacters,
    MaleCharacters,
    StudioScenes,
    Plugins,
    Mods,
    ReShade,
    ReShadeScreenshots
}

public sealed record InstanceContentPathOverrides(
    string? FemaleCharacters = null,
    string? MaleCharacters = null,
    string? StudioScenes = null,
    string? Plugins = null,
    string? Mods = null,
    string? ReShade = null,
    string? ReShadeScreenshots = null);

public sealed record GameInstanceConfiguration(
    GameInstanceId Id,
    string? DisplayName,
    string RootPath,
    InstanceContentPathOverrides Paths);

public sealed record InstanceContentPaths(
    string FemaleCharacters,
    string MaleCharacters,
    string StudioScenes,
    string Plugins,
    IReadOnlyList<string> Mods,
    string ReShade,
    string ReShadeScreenshots)
{
    public static InstanceContentPaths CreateDefault(
        string gameRoot,
        string bepinExPath,
        IReadOnlyList<string> modRoots) =>
        new(
            Path.Combine(gameRoot, "UserData", "chara", "female"),
            Path.Combine(gameRoot, "UserData", "chara", "male"),
            Path.Combine(gameRoot, "UserData", "studio", "scene"),
            Path.Combine(bepinExPath, "plugins"),
            modRoots,
            gameRoot,
            Path.Combine(gameRoot, "ReShade", "Screenshots"));

    public string Get(InstanceContentPathKind kind) => kind switch
    {
        InstanceContentPathKind.FemaleCharacters => FemaleCharacters,
        InstanceContentPathKind.MaleCharacters => MaleCharacters,
        InstanceContentPathKind.StudioScenes => StudioScenes,
        InstanceContentPathKind.Plugins => Plugins,
        InstanceContentPathKind.Mods => Mods.FirstOrDefault() ?? string.Empty,
        InstanceContentPathKind.ReShade => ReShade,
        InstanceContentPathKind.ReShadeScreenshots => ReShadeScreenshots,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
