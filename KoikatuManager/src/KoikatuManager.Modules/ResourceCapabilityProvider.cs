using KoikatuManager.Core;

namespace KoikatuManager.Modules;

/// <summary>
/// V1 deliberately exposes resource capabilities without indexing or modifying UserData.
/// Future card, scene, pose and preset modules can replace this provider behind the same contract.
/// </summary>
public sealed class ResourceCapabilityProvider : IResourceProvider
{
    public string Id => "resource-capability-probe";

    public IReadOnlySet<string> SupportedResourceTypes { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CharacterCard",
            "StudioScene",
            "Pose",
            "Coordinate",
            "ReShadePreset",
            "Zipmod"
        };

    public Task<ResourcePage> QueryAsync(ResourceQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ResourcePage(
            Array.Empty<ResourceDescriptor>(),
            query.Offset,
            0,
            false));
    }

    public Task<IReadOnlyList<string>> DiscoverRootsAsync(
        GameInstanceDescriptor instance,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = new[]
        {
            Path.Combine(instance.RootPath, "UserData", "chara"),
            Path.Combine(instance.RootPath, "UserData", "studio"),
            Path.Combine(instance.RootPath, "UserData", "coordinate"),
            Path.Combine(instance.RootPath, "UserData", "pose"),
            Path.Combine(instance.RootPath, "ReShade"),
            Path.Combine(instance.RootPath, "reshade-shaders")
        };

        IReadOnlyList<string> result = candidates
            .Concat(instance.ModRoots)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return Task.FromResult(result);
    }
}
