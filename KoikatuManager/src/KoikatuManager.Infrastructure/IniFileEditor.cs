using System.Text;

namespace KoikatuManager.Infrastructure;

internal static class IniFileEditor
{
    public static async Task UpdateValueAsync(
        string path,
        string section,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var hadTrailingNewline = text.EndsWith("\n", StringComparison.Ordinal);
        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .ToList();
        if (hadTrailingNewline && lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var sectionHeader = $"[{section.Trim()}]";
        var sectionStart = lines.FindIndex(line =>
            line.Trim().Equals(sectionHeader, StringComparison.OrdinalIgnoreCase));
        if (sectionStart < 0)
        {
            if (lines.Count > 0 && lines[^1].Length > 0)
            {
                lines.Add(string.Empty);
            }
            lines.Add(sectionHeader);
            lines.Add($"{key.Trim()} = {value}");
        }
        else
        {
            var sectionEnd = lines.FindIndex(
                sectionStart + 1,
                line =>
                {
                    var trimmed = line.Trim();
                    return trimmed.StartsWith("[", StringComparison.Ordinal) &&
                           trimmed.EndsWith("]", StringComparison.Ordinal);
                });
            if (sectionEnd < 0)
            {
                sectionEnd = lines.Count;
            }

            var keyIndex = -1;
            for (var index = sectionStart + 1; index < sectionEnd; index++)
            {
                var trimmed = lines[index].TrimStart();
                if (trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                {
                    continue;
                }

                var separator = trimmed.IndexOf('=');
                if (separator > 0 &&
                    trimmed[..separator].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    keyIndex = index;
                    break;
                }
            }

            if (keyIndex >= 0)
            {
                var indentationLength = lines[keyIndex].Length -
                                        lines[keyIndex].TrimStart().Length;
                var indentation = lines[keyIndex][..indentationLength];
                lines[keyIndex] = $"{indentation}{key.Trim()} = {value}";
            }
            else
            {
                lines.Insert(sectionEnd, $"{key.Trim()} = {value}");
            }
        }

        var updated = string.Join(newline, lines) + (hadTrailingNewline ? newline : string.Empty);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                    temporary,
                    updated,
                    new UTF8Encoding(false),
                    cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
