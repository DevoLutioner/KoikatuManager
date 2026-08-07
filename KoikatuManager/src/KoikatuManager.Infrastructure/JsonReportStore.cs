using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class JsonReportStore : IReportStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string GetRunDirectory(GameInstanceId instance, string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) ||
            runId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            runId.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid run ID.", nameof(runId));
        }

        return Path.Combine(ManagerPaths.GetAutoRepairRoot(instance), runId);
    }

    public async Task SaveRunAsync(RunRecord record, CancellationToken cancellationToken)
    {
        var directory = GetRunDirectory(record.Instance, record.RunId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "run-record.json");
        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None))
            {
                await JsonSerializer.SerializeAsync(
                        stream,
                        record,
                        JsonOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public async Task<IReadOnlyList<RunRecord>> ListRunsAsync(
        GameInstanceId? instance,
        CancellationToken cancellationToken)
    {
        var instances = instance.HasValue
            ? new[] { instance.Value }
            : ManagerPaths.GetConfiguredInstanceIds();
        var records = new List<RunRecord>();

        foreach (var id in instances)
        {
            var root = ManagerPaths.GetAutoRepairRoot(id);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(root, "run-record.json", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var record = await JsonSerializer.DeserializeAsync<RunRecord>(
                        stream,
                        JsonOptions,
                        cancellationToken).ConfigureAwait(false);
                    if (record is not null)
                    {
                        records.Add(record);
                    }
                }
                catch (JsonException)
                {
                    // A malformed or interrupted run stays on disk but does not break the history page.
                }
            }
        }

        return records.OrderByDescending(record => record.StartedAt).ToArray();
    }
}
