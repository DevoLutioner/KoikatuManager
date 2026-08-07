using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class ToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, IToolAdapter> _adapters;

    public ToolRegistry(IEnumerable<IToolAdapter> adapters)
    {
        _adapters = new Dictionary<string, IToolAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
        {
            if (!_adapters.TryAdd(adapter.Id, adapter))
            {
                throw new InvalidOperationException($"Duplicate tool adapter ID: {adapter.Id}");
            }
        }
    }

    public IReadOnlyCollection<string> RegisteredIds => _adapters.Keys.ToArray();

    public IToolAdapter GetRequired(string id) =>
        _adapters.TryGetValue(id, out var adapter)
            ? adapter
            : throw new KeyNotFoundException($"Tool adapter is not registered: {id}");
}
