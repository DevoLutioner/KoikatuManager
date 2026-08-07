using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class AiAnalysisHistoryStore : IAiAnalysisHistoryStore
{
    private const int MaximumHistoryItems = 200;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<IReadOnlyList<PluginAiAnalysisResult>>
        LoadPluginHistoryAsync(
            GameInstanceId instance,
            CancellationToken cancellationToken)
    {
        var root = ManagerPaths.GetPluginAiRoot(instance);
        var results = new List<PluginAiAnalysisResult>();
        foreach (var directory in EnumerateAnalysisDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reportPath = Path.Combine(directory.FullName, "analysis.json");
            try
            {
                var document = JsonSerializer.Deserialize<PluginAiAnalysisDocument>(
                    await File.ReadAllTextAsync(reportPath, cancellationToken)
                        .ConfigureAwait(false),
                    JsonOptions);
                if (document is null || document.SchemaVersion != 1)
                {
                    continue;
                }

                var metadata = await ReadManifestMetadataAsync(
                        directory.FullName,
                        cancellationToken)
                    .ConfigureAwait(false);
                results.Add(new PluginAiAnalysisResult(
                    directory.Name,
                    instance,
                    metadata.CreatedAt ?? new DateTimeOffset(
                        File.GetLastWriteTimeUtc(reportPath),
                        TimeSpan.Zero),
                    directory.FullName,
                    reportPath,
                    document,
                    metadata.SubjectId,
                    metadata.SubjectName));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or
                    JsonException or InvalidDataException)
            {
                // A partial or old audit directory must not hide valid history.
            }
        }

        return results
            .OrderByDescending(item => item.CompletedAt)
            .Take(MaximumHistoryItems)
            .ToArray();
    }

    public async Task<IReadOnlyList<ReShadeAiAnalysisResult>>
        LoadReShadeHistoryAsync(
            GameInstanceId instance,
            CancellationToken cancellationToken)
    {
        var root = ManagerPaths.GetReShadeAiRoot(instance);
        var results = new List<ReShadeAiAnalysisResult>();
        foreach (var directory in EnumerateAnalysisDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reportPath = Path.Combine(directory.FullName, "analysis.json");
            try
            {
                var document = JsonSerializer.Deserialize<ReShadeAiAnalysisDocument>(
                    await File.ReadAllTextAsync(reportPath, cancellationToken)
                        .ConfigureAwait(false),
                    JsonOptions);
                if (document is null || document.SchemaVersion != 1)
                {
                    continue;
                }

                var metadata = await ReadManifestMetadataAsync(
                        directory.FullName,
                        cancellationToken)
                    .ConfigureAwait(false);
                results.Add(new ReShadeAiAnalysisResult(
                    directory.Name,
                    instance,
                    metadata.CreatedAt ?? new DateTimeOffset(
                        File.GetLastWriteTimeUtc(reportPath),
                        TimeSpan.Zero),
                    directory.FullName,
                    reportPath,
                    document,
                    metadata.SubjectName,
                    metadata.AnalysisMode ?? "PresetComparison"));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or
                    JsonException or InvalidDataException)
            {
                // A partial or old audit directory must not hide valid history.
            }
        }

        return results
            .OrderByDescending(item => item.CompletedAt)
            .Take(MaximumHistoryItems)
            .ToArray();
    }

    public async Task<IReadOnlyList<RunAiAnalysisResult>>
        LoadRunHistoryAsync(
            GameInstanceId instance,
            CancellationToken cancellationToken)
    {
        var root = ManagerPaths.GetRunAiRoot(instance);
        var results = new List<RunAiAnalysisResult>();
        foreach (var directory in EnumerateAnalysisDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reportPath = Path.Combine(directory.FullName, "analysis.json");
            try
            {
                var document = JsonSerializer.Deserialize<RunAiAnalysisDocument>(
                    await File.ReadAllTextAsync(reportPath, cancellationToken)
                        .ConfigureAwait(false),
                    JsonOptions);
                if (document is null || document.SchemaVersion != 1)
                {
                    continue;
                }

                var metadata = await ReadManifestMetadataAsync(
                        directory.FullName,
                        cancellationToken)
                    .ConfigureAwait(false);
                results.Add(new RunAiAnalysisResult(
                    directory.Name,
                    instance,
                    metadata.CreatedAt ?? new DateTimeOffset(
                        File.GetLastWriteTimeUtc(reportPath),
                        TimeSpan.Zero),
                    directory.FullName,
                    reportPath,
                    metadata.RunId ?? string.Empty,
                    document));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or
                    JsonException or InvalidDataException)
            {
                // A partial or old audit directory must not hide valid history.
            }
        }

        return results
            .OrderByDescending(item => item.CompletedAt)
            .Take(MaximumHistoryItems)
            .ToArray();
    }

    private static IReadOnlyList<DirectoryInfo> EnumerateAnalysisDirectories(
        string root)
    {
        if (!Directory.Exists(root))
        {
            return Array.Empty<DirectoryInfo>();
        }

        return new DirectoryInfo(root)
            .EnumerateDirectories()
            .Where(directory =>
                File.Exists(Path.Combine(directory.FullName, "analysis.json")))
            .OrderByDescending(directory => directory.LastWriteTimeUtc)
            .Take(MaximumHistoryItems)
            .ToArray();
    }

    private static async Task<ManifestMetadata> ReadManifestMetadataAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, "input-manifest.json");
        if (!File.Exists(path))
        {
            return new ManifestMetadata(null, null, null, null, null);
        }

        using var document = JsonDocument.Parse(
            await File.ReadAllTextAsync(path, cancellationToken)
                .ConfigureAwait(false));
        var root = document.RootElement;
        return new ManifestMetadata(
            ReadString(root, "pluginId"),
            ReadString(root, "pluginName") ??
            ReadString(root, "presetName"),
            ReadString(root, "analysisMode"),
            ReadDateTimeOffset(root, "createdAt"),
            ReadString(root, "runId"));
    }

    private static string? ReadString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? ReadDateTimeOffset(
        JsonElement root,
        string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var parsed)
            ? parsed
            : null;

    private sealed record ManifestMetadata(
        string? SubjectId,
        string? SubjectName,
        string? AnalysisMode,
        DateTimeOffset? CreatedAt,
        string? RunId);
}
