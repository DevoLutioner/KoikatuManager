using System.Security.Cryptography;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class CharacterCardService(IGameInstanceService instances) : ICharacterCardService
{
    private const int MaximumDuplicateCandidates = 32;
    private readonly object _gate = new();
    private readonly Dictionary<GameInstanceId, CardCache> _cache = new();

    public Task<CharacterCardPage> QueryAsync(
        CharacterCardQuery query,
        CancellationToken cancellationToken) =>
        Task.Run(() => Query(query, cancellationToken), cancellationToken);

    public async Task<CharacterCardAnalysis> AnalyzeAsync(
        CharacterCardEntry entry,
        CancellationToken cancellationToken)
    {
        EnsureCardPath(entry);
        var selectedHash = await ComputeSha256Async(entry.Path, cancellationToken).ConfigureAwait(false);
        var cards = GetCards(entry.Instance, cancellationToken);
        var candidates = cards
            .Where(card =>
                !card.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) &&
                card.SizeBytes == entry.SizeBytes)
            .ToArray();
        var duplicates = new List<string>();
        foreach (var candidate in candidates.Take(MaximumDuplicateCandidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateHash = await ComputeSha256Async(candidate.Path, cancellationToken)
                .ConfigureAwait(false);
            if (candidateHash.Equals(selectedHash, StringComparison.OrdinalIgnoreCase))
            {
                duplicates.Add(candidate.Path);
            }
        }

        return new CharacterCardAnalysis(
            entry.Path,
            selectedHash,
            duplicates,
            candidates.Length,
            candidates.Length > MaximumDuplicateCandidates);
    }

    private CharacterCardPage Query(CharacterCardQuery query, CancellationToken cancellationToken)
    {
        if (query.Offset < 0 || query.Limit is < 1 or > 250)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "分页范围无效。");
        }

        IEnumerable<CharacterCardEntry> cards = GetCards(query.Instance, cancellationToken);
        if (query.Kind != CharacterCardKind.All)
        {
            cards = cards.Where(card => card.Kind == query.Kind);
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var search = query.SearchText.Trim();
            cards = cards.Where(card =>
                card.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                card.Path.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = cards.ToArray();
        var page = filtered
            .Skip(query.Offset)
            .Take(query.Limit)
            .ToArray();
        return new CharacterCardPage(
            page,
            query.Offset,
            filtered.Length,
            query.Offset + page.Length < filtered.Length);
    }

    private IReadOnlyList<CharacterCardEntry> GetCards(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(instance, out var cached) &&
                DateTimeOffset.Now - cached.CapturedAt < TimeSpan.FromMinutes(2))
            {
                return cached.Cards;
            }
        }

        var descriptor = instances.Get(instance);
        var cards = new List<CharacterCardEntry>();
        AddCards(cards, descriptor, CharacterCardKind.Female, "female", cancellationToken);
        AddCards(cards, descriptor, CharacterCardKind.Male, "male", cancellationToken);
        var ordered = cards
            .OrderByDescending(card => card.ModifiedAt)
            .ThenBy(card => card.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        lock (_gate)
        {
            _cache[instance] = new CardCache(DateTimeOffset.Now, ordered);
        }

        return ordered;
    }

    private static void AddCards(
        ICollection<CharacterCardEntry> destination,
        GameInstanceDescriptor descriptor,
        CharacterCardKind kind,
        string directoryName,
        CancellationToken cancellationToken)
    {
        var root = Path.Combine(descriptor.RootPath, "UserData", "chara", directoryName);
        if (!Directory.Exists(root))
        {
            return;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var path in Directory.EnumerateFiles(root, "*.png", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var file = new FileInfo(path);
                destination.Add(new CharacterCardEntry(
                    $"{descriptor.Id}:{kind}:{Path.GetRelativePath(root, path)}",
                    descriptor.Id,
                    kind,
                    Path.GetFileNameWithoutExtension(path),
                    file.FullName,
                    file.Length,
                    new DateTimeOffset(file.LastWriteTime)));
            }
            catch (IOException)
            {
                // Ignore a card that is being replaced by the game.
            }
        }
    }

    private void EnsureCardPath(CharacterCardEntry entry)
    {
        var descriptor = instances.Get(entry.Instance);
        var cardRoot = Path.Combine(descriptor.RootPath, "UserData", "chara");
        var fullPath = Path.GetFullPath(entry.Path);
        var fullRoot = Path.GetFullPath(cardRoot).TrimEnd(Path.DirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(fullPath).Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullPath))
        {
            throw new InvalidOperationException("角色卡路径不属于当前实例。");
        }
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private sealed record CardCache(
        DateTimeOffset CapturedAt,
        IReadOnlyList<CharacterCardEntry> Cards);
}
