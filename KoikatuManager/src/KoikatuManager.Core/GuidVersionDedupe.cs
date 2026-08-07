using System.Text.RegularExpressions;

namespace KoikatuManager.Core;

public sealed record GuidDuplicateGroup<T>(
    string Guid,
    T Kept,
    IReadOnlyList<T> Removed);

/// <summary>
/// 按 GUID 找出重复项，并选出版本最新的一个保留；版本缺失或无法解析时视为更旧。
/// </summary>
public static class GuidVersionDedupe
{
    public static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var match = Regex.Match(value, @"\d+(?:\.\d+){0,3}");
        return match.Success &&
               Version.TryParse(match.Value, out var parsed) &&
               parsed is not null &&
               (version = parsed) is not null;
    }

    public static IReadOnlyList<GuidDuplicateGroup<T>> FindDuplicateGroups<T>(
        IEnumerable<T> source,
        Func<T, string?> getGuid,
        Func<T, string?> getVersion,
        Func<T, DateTimeOffset> getModifiedAt,
        Func<T, bool> getIsCorrupt,
        Func<T, string> getPath)
    {
        return source
            .Where(item => !string.IsNullOrWhiteSpace(getGuid(item)))
            .GroupBy(item => getGuid(item)!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(item =>
                        TryParseVersion(getVersion(item), out var version)
                            ? version
                            : new Version(0, 0))
                    .ThenByDescending(item => !getIsCorrupt(item))
                    .ThenByDescending(item => getModifiedAt(item))
                    .ThenBy(item => getPath(item), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return new GuidDuplicateGroup<T>(
                    group.Key,
                    ordered[0],
                    ordered.Skip(1).ToArray());
            })
            .OrderBy(group => group.Guid, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
