using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class ExternalPluginChangeJournalService(
    IReportStore reports,
    IGameInstanceService instances)
{
    private const int BaselineSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<IReadOnlyList<RunRecord>> CaptureAsync(
        CancellationToken cancellationToken)
    {
        var created = new List<RunRecord>();
        foreach (var instance in instances.GetAll().Where(item => item.IsAvailable))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = await CaptureInstanceAsync(instance, cancellationToken)
                .ConfigureAwait(false);
            if (record is not null)
            {
                created.Add(record);
            }
        }

        return created;
    }

    private async Task<RunRecord?> CaptureInstanceAsync(
        GameInstanceDescriptor instance,
        CancellationToken cancellationToken)
    {
        var vaultRoot = Path.Combine(
            ManagerPaths.ProfileRoot,
            "SafetyVault",
            instance.Id.ToString());
        var indexPath = Path.Combine(vaultRoot, "plugin-baseline-v1.json");
        var previous = await LoadIndexAsync(indexPath, cancellationToken)
            .ConfigureAwait(false);
        var current = await CaptureCurrentAsync(instance, vaultRoot, cancellationToken)
            .ConfigureAwait(false);

        if (previous is null)
        {
            await SaveIndexAsync(
                    indexPath,
                    new BaselineIndex(
                        BaselineSchemaVersion,
                        DateTimeOffset.Now,
                        current.Values.OrderBy(item => item.Key).ToArray()),
                    cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        var managedTransitions = await LoadManagedTransitionsAsync(
                instance.Id,
                previous.CapturedAt,
                cancellationToken)
            .ConfigureAwait(false);
        var changes = new List<DetectedChange>();
        foreach (var key in previous.Entries.Select(item => item.Key)
                     .Union(current.Keys, StringComparer.OrdinalIgnoreCase)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var before = previous.Entries.FirstOrDefault(item =>
                item.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            current.TryGetValue(key, out var after);
            if (before is not null &&
                after is not null &&
                before.Sha256.Equals(after.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var targetPath = after?.Path ?? before?.Path;
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                continue;
            }

            var transition = BuildTransitionKey(
                targetPath,
                before?.Sha256,
                after?.Sha256);
            if (!managedTransitions.Contains(transition))
            {
                changes.Add(new DetectedChange(key, targetPath, before, after));
            }
        }

        RunRecord? runRecord = null;
        if (changes.Count > 0)
        {
            runRecord = await SaveExternalChangeRunAsync(
                    instance.Id,
                    changes,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await SaveIndexAsync(
                indexPath,
                new BaselineIndex(
                    BaselineSchemaVersion,
                    DateTimeOffset.Now,
                    current.Values.OrderBy(item => item.Key).ToArray()),
                cancellationToken)
            .ConfigureAwait(false);
        return runRecord;
    }

    private async Task<Dictionary<string, BaselineEntry>> CaptureCurrentAsync(
        GameInstanceDescriptor instance,
        string vaultRoot,
        CancellationToken cancellationToken)
    {
        var roots = new[]
        {
            new WatchedRoot(
                "plugins",
                instance.ContentPaths?.Plugins ??
                Path.Combine(instance.BepInExPath, "plugins")),
            new WatchedRoot("core", Path.Combine(instance.BepInExPath, "core"))
        };
        var entries = new Dictionary<string, BaselineEntry>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(root => Directory.Exists(root.Path)))
        {
            foreach (var path in Directory.EnumerateFiles(
                         root.Path,
                         "*.dll",
                         SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!instances.IsPathAllowed(instance.Id, path))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(path);
                var relative = Path.GetRelativePath(root.Path, fullPath)
                    .Replace(Path.DirectorySeparatorChar, '/');
                var key = $"{root.Label}/{relative}";
                var hash = await BackupService.HashAsync(fullPath, cancellationToken)
                    .ConfigureAwait(false);
                var objectRelativePath = Path.Combine(
                    "objects",
                    hash[..2],
                    hash + ".dll");
                var objectPath = Path.Combine(vaultRoot, objectRelativePath);
                if (!File.Exists(objectPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(objectPath)!);
                    File.Copy(fullPath, objectPath);
                    var copiedHash = await BackupService.HashAsync(
                            objectPath,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!copiedHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException(
                            $"Safety-vault copy verification failed: {fullPath}");
                    }
                }

                entries[key] = new BaselineEntry(
                    key,
                    fullPath,
                    hash,
                    new FileInfo(fullPath).Length,
                    objectRelativePath);
            }
        }

        return entries;
    }

    private async Task<RunRecord> SaveExternalChangeRunAsync(
        GameInstanceId instance,
        IReadOnlyList<DetectedChange> changes,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.Now;
        var runId =
            $"external_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..36];
        var runDirectory = reports.GetRunDirectory(instance, runId);
        var backupRoot = Path.Combine(
            runDirectory,
            "managed-backups",
            "external-script-change");
        Directory.CreateDirectory(backupRoot);
        var records = new List<BackupRecord>();

        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            var actionId = $"external-plugin-change-{index + 1:D4}";
            if (change.Before is null && change.After is not null)
            {
                records.Add(new BackupRecord(
                    actionId,
                    OperationKind.CopyFile,
                    change.TargetPath,
                    string.Empty,
                    string.Empty,
                    change.After.Sha256,
                    change.After.SizeBytes,
                    startedAt,
                    change.TargetPath,
                    instance,
                    false,
                    instance));
                continue;
            }

            var before = change.Before ??
                         throw new InvalidDataException(
                             "External change is missing its previous baseline.");
            var sourceObject = Path.Combine(
                ManagerPaths.ProfileRoot,
                "SafetyVault",
                instance.ToString(),
                before.VaultRelativePath);
            var backupPath = Path.Combine(
                backupRoot,
                $"{index + 1:D4}_{Path.GetFileName(change.TargetPath)}");
            if (!File.Exists(sourceObject))
            {
                throw new FileNotFoundException(
                    "Safety-vault baseline object is missing.",
                    sourceObject);
            }

            File.Copy(sourceObject, backupPath);
            var backupHash = await BackupService.HashAsync(
                    backupPath,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!backupHash.Equals(before.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Safety-vault baseline hash mismatch: {sourceObject}");
            }

            records.Add(new BackupRecord(
                actionId,
                OperationKind.ReplaceFile,
                change.TargetPath,
                backupPath,
                before.Sha256,
                change.After?.Sha256,
                before.SizeBytes,
                startedAt,
                null,
                null,
                true,
                instance));
        }

        var manifestPath = Path.Combine(runDirectory, "operation-manifest.json");
        await File.WriteAllTextAsync(
                manifestPath,
                JsonSerializer.Serialize(records, JsonOptions),
                cancellationToken)
            .ConfigureAwait(false);
        var runRecord = new RunRecord(
            ManagerApi.ReportSchemaVersion,
            runId,
            instance,
            GameApplication.Studio,
            startedAt,
            DateTimeOffset.Now,
            "ExternalChangeDetected",
            0,
            changes.Count,
            records.Count,
            manifestPath);
        await reports.SaveRunAsync(runRecord, cancellationToken).ConfigureAwait(false);
        return runRecord;
    }

    private async Task<HashSet<string>> LoadManagedTransitionsAsync(
        GameInstanceId instance,
        DateTimeOffset capturedAt,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = ManagerPaths.GetAutoRepairRoot(instance);
        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var manifestPath in Directory.EnumerateFiles(
                     root,
                     "operation-manifest.json",
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var runDirectory = Path.GetDirectoryName(manifestPath)!;
            var restoreReceiptPath = Path.Combine(
                runDirectory,
                "restore-result.json");
            var manifestIsNew =
                File.GetLastWriteTimeUtc(manifestPath) >= capturedAt.UtcDateTime;
            var restoreIsNew =
                File.Exists(restoreReceiptPath) &&
                File.GetLastWriteTimeUtc(restoreReceiptPath) >=
                capturedAt.UtcDateTime;
            if (!manifestIsNew && !restoreIsNew)
            {
                continue;
            }

            try
            {
                var records = JsonSerializer.Deserialize<List<BackupRecord>>(
                                  await File.ReadAllTextAsync(
                                          manifestPath,
                                          cancellationToken)
                                      .ConfigureAwait(false),
                                  JsonOptions)
                              ?? new List<BackupRecord>();
                foreach (var record in records)
                {
                    var target = record.Kind == OperationKind.CopyFile
                        ? record.DestinationPath
                        : record.OriginalPath;
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        continue;
                    }

                    var after = record.Kind is OperationKind.MoveFile
                        or OperationKind.MoveDirectory
                        or OperationKind.MoveToQuarantine
                        ? null
                        : record.Sha256After;
                    var before = string.IsNullOrWhiteSpace(record.Sha256Before)
                        ? null
                        : record.Sha256Before;
                    if (manifestIsNew)
                    {
                        result.Add(BuildTransitionKey(target, before, after));
                    }
                    if (restoreIsNew)
                    {
                        result.Add(BuildTransitionKey(target, after, before));
                    }
                }
            }
            catch (JsonException)
            {
                // A malformed historical record cannot authorize an external change.
            }
        }

        return result;
    }

    private static string BuildTransitionKey(
        string path,
        string? before,
        string? after) =>
        $"{Path.GetFullPath(path).ToUpperInvariant()}|" +
        $"{before?.ToUpperInvariant() ?? "<MISSING>"}|" +
        $"{after?.ToUpperInvariant() ?? "<MISSING>"}";

    private static async Task<BaselineIndex?> LoadIndexAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return JsonSerializer.Deserialize<BaselineIndex>(
            await File.ReadAllTextAsync(path, cancellationToken)
                .ConfigureAwait(false),
            JsonOptions);
    }

    private static async Task SaveIndexAsync(
        string path,
        BaselineIndex index,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + ".tmp";
        await File.WriteAllTextAsync(
                temporaryPath,
                JsonSerializer.Serialize(index, JsonOptions),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporaryPath, path, true);
    }

    private sealed record WatchedRoot(string Label, string Path);
    private sealed record BaselineIndex(
        int SchemaVersion,
        DateTimeOffset CapturedAt,
        IReadOnlyList<BaselineEntry> Entries);
    private sealed record BaselineEntry(
        string Key,
        string Path,
        string Sha256,
        long SizeBytes,
        string VaultRelativePath);
    private sealed record DetectedChange(
        string Key,
        string TargetPath,
        BaselineEntry? Before,
        BaselineEntry? After);
}
