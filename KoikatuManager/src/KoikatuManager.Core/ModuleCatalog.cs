namespace KoikatuManager.Core;

public sealed class ModuleCatalog
{
    private readonly Dictionary<string, IGameManagementModule> _modules =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IGameManagementModule> Modules =>
        _modules.Values.OrderBy(module => module.Descriptor.Navigation.MinBy(item => item.Order)?.Order ?? int.MaxValue)
            .ToArray();

    public void Register(IGameManagementModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var descriptor = module.Descriptor;

        if (descriptor.RequiredApiVersion != ManagerApi.ModuleApiVersion)
        {
            throw new InvalidOperationException(
                $"Module '{descriptor.Id}' requires API {descriptor.RequiredApiVersion}, " +
                $"but the host provides API {ManagerApi.ModuleApiVersion}.");
        }

        if (string.IsNullOrWhiteSpace(descriptor.Id))
        {
            throw new InvalidOperationException("A module must have a stable ID.");
        }

        if (!_modules.TryAdd(descriptor.Id, module))
        {
            throw new InvalidOperationException($"Duplicate module ID: {descriptor.Id}");
        }
    }

    public IGameManagementModule GetRequired(string id) =>
        _modules.TryGetValue(id, out var module)
            ? module
            : throw new KeyNotFoundException($"Module is not registered: {id}");
}
