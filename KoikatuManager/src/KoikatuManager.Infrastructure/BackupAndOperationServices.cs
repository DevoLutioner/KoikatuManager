using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class BackupService(IReportStore reports, IGameInstanceService instances) : IBackupService
{
    public async Task<BackupRecord> BackupAsync(
        GameInstanceId instance,
        string runId,
        string actionId,
        string sourcePath,
        OperationKind kind,
        CancellationToken cancellationToken,
        bool allowUserData = false,
        GameInstanceId? sourceInstance = null)
    {
        var effectiveSourceInstance = sourceInstance ?? instance;
        if (!instances.IsPathAllowed(effectiveSourceInstance, sourcePath, allowUserData))
        {
            throw new InvalidOperationException($"Backup source is outside allowed roots: {sourcePath}");
        }

        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Backup source does not exist.", sourcePath);
        }

        var runDirectory = reports.GetRunDirectory(instance, runId);
        var safeAction = string.Concat(actionId.Select(ch =>
            Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var backupDirectory = Path.Combine(runDirectory, "managed-backups", safeAction);
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory, Path.GetFileName(sourcePath));
        if (File.Exists(backupPath))
        {
            throw new IOException($"Backup already exists: {backupPath}");
        }

        await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        await using (var destination = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        return new BackupRecord(
            actionId,
            kind,
            Path.GetFullPath(sourcePath),
            backupPath,
            await HashAsync(backupPath, cancellationToken).ConfigureAwait(false),
            null,
            new FileInfo(sourcePath).Length,
            DateTimeOffset.Now,
            SourceInstance: effectiveSourceInstance);
    }

    internal static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }
}

public sealed class OperationService(
    IGameInstanceService instances,
    IBackupService backups,
    IReportStore reports,
    IEventBus events) : IOperationService
{
    private readonly ConcurrentDictionary<GameInstanceId, SemaphoreSlim> _mutationLocks = new();

    public async Task<OperationResult> ExecuteAsync(
        OperationPlan plan,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        if (plan.RequiresConfirmation && !confirmed)
        {
            throw new InvalidOperationException("The operation requires explicit confirmation.");
        }

        var affectedInstances = plan.Steps
            .SelectMany(step => new[]
            {
                step.SourceInstance ?? plan.Instance,
                step.DestinationInstance ?? plan.Instance
            })
            .Append(plan.Instance)
            .Distinct()
            .ToArray();
        if (plan.RequiresGameStopped &&
            affectedInstances.Any(instances.IsGameRunning))
        {
            throw new InvalidOperationException(
                "Close every affected Koikatu instance before applying changes.");
        }

        ValidatePlan(plan);

        var startedAt = DateTimeOffset.Now;
        var runId = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
        var records = new List<BackupRecord>();
        var messages = new List<string>();
        if (plan.Steps.All(step => step.Kind == OperationKind.ReadOnly))
        {
            return new OperationResult(plan.Id, true, runId, new[] { "Read-only plan validated." }, records);
        }

        var lockedInstances = affectedInstances.OrderBy(value => value).ToArray();
        var acquiredLocks = new List<SemaphoreSlim>(lockedInstances.Length);
        foreach (var instance in lockedInstances)
        {
            var mutationLock = _mutationLocks.GetOrAdd(
                instance,
                _ => new SemaphoreSlim(1, 1));
            await mutationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquiredLocks.Add(mutationLock);
        }

        try
        {
            try
            {
                foreach (var step in plan.Steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (step.Kind == OperationKind.ReadOnly)
                    {
                        continue;
                    }

                    var record = await PrepareStepAsync(
                            plan,
                            step,
                            runId,
                            cancellationToken)
                        .ConfigureAwait(false);
                    records.Add(record);

                    // Persist the recovery intent before the mutation. If the process
                    // stops after the write but before the final hash is recorded, the
                    // manifest still contains enough information to restore the step.
                    await SaveManifestAsync(
                            plan.Instance,
                            runId,
                            records,
                            cancellationToken)
                        .ConfigureAwait(false);
                    await SaveOperationRunAsync(
                            plan,
                            runId,
                            startedAt,
                            "OperationPrepared",
                            records.Count - 1,
                            cancellationToken)
                        .ConfigureAwait(false);

                    record = await ApplyStepAsync(step, record, cancellationToken)
                        .ConfigureAwait(false);
                    records[^1] = record;
                    await SaveManifestAsync(
                            plan.Instance,
                            runId,
                            records,
                            cancellationToken)
                        .ConfigureAwait(false);
                    messages.Add(step.Description);
                }

                await SaveManifestAsync(plan.Instance, runId, records, cancellationToken)
                    .ConfigureAwait(false);
                await SaveOperationRunAsync(
                        plan,
                        runId,
                        startedAt,
                        "OperationCompleted",
                        records.Count,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception operationException)
            {
                var rollbackFailures = new List<Exception>();
                foreach (var record in records.AsEnumerable().Reverse())
                {
                    try
                    {
                        await RestoreService.RestoreRecordAsync(
                                record,
                                plan.Instance,
                                instances,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception rollbackException)
                    {
                        rollbackFailures.Add(new InvalidOperationException(
                            $"Rollback failed for operation step '{record.ActionId}'.",
                            rollbackException));
                    }
                }

                var failureStatus = rollbackFailures.Count == 0
                    ? "OperationFailedRolledBack"
                    : "OperationFailedRollbackIncomplete";
                try
                {
                    await SaveManifestAsync(
                            plan.Instance,
                            runId,
                            records,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    await SaveOperationRunAsync(
                            plan,
                            runId,
                            startedAt,
                            failureStatus,
                            records.Count,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception journalException)
                {
                    rollbackFailures.Add(new InvalidOperationException(
                        "Failed to persist the operation failure journal.",
                        journalException));
                }

                if (rollbackFailures.Count > 0)
                {
                    throw new AggregateException(
                        "The operation failed and rollback or failure journaling was incomplete.",
                        new[] { operationException }.Concat(rollbackFailures));
                }

                ExceptionDispatchInfo.Capture(operationException).Throw();
                throw;
            }
        }
        finally
        {
            foreach (var mutationLock in acquiredLocks.AsEnumerable().Reverse())
            {
                mutationLock.Release();
            }
        }

        var result = new OperationResult(plan.Id, true, runId, messages, records);
        await events.PublishAsync(new OperationCompletedEvent(plan.Instance, result)).ConfigureAwait(false);
        return result;
    }

    private void ValidatePlan(OperationPlan plan)
    {
        if (plan.Steps.Count == 0)
        {
            throw new InvalidOperationException("Operation plan does not contain any steps.");
        }

        foreach (var step in plan.Steps)
        {
            if (step.Kind != OperationKind.ReadOnly &&
                !instances.IsPathAllowed(
                    step.SourceInstance ?? plan.Instance,
                    step.SourcePath,
                    step.AllowUserData))
            {
                throw new InvalidOperationException(
                    $"Source path is outside the operation boundary: {step.SourcePath}");
            }

            if (!string.IsNullOrWhiteSpace(step.DestinationPath))
            {
                var destinationInstance = step.DestinationInstance ?? plan.Instance;
                if (!instances.IsPathAllowed(
                        destinationInstance,
                        step.DestinationPath,
                        step.AllowUserData))
                {
                    throw new InvalidOperationException(
                    $"Destination path is outside the operation boundary: {step.DestinationPath}");
                }
            }

            if (step.Kind == OperationKind.UpdateIniValue)
            {
                ValidateIniStep(step);
            }
        }
    }

    private async Task<BackupRecord> PrepareStepAsync(
        OperationPlan plan,
        OperationStep step,
        string runId,
        CancellationToken cancellationToken)
    {
        if (step.Kind == OperationKind.CreateDirectory)
        {
            if (File.Exists(step.SourcePath) || Directory.Exists(step.SourcePath))
            {
                throw new IOException($"A file or directory already exists: {step.SourcePath}");
            }

            return new BackupRecord(
                step.Id,
                step.Kind,
                Path.GetFullPath(step.SourcePath),
                string.Empty,
                string.Empty,
                null,
                0,
                DateTimeOffset.Now,
                null,
                null,
                false,
                SourceInstance: step.SourceInstance ?? plan.Instance);
        }

        if (step.Kind == OperationKind.CreateJunction)
        {
            RequireDestination(step);
            if (File.Exists(step.SourcePath) || Directory.Exists(step.SourcePath))
            {
                throw new IOException($"A file or directory already exists: {step.SourcePath}");
            }

            if (!Directory.Exists(step.DestinationPath))
            {
                throw new DirectoryNotFoundException(step.DestinationPath);
            }

            return new BackupRecord(
                step.Id,
                step.Kind,
                Path.GetFullPath(step.SourcePath),
                string.Empty,
                "JUNCTION",
                "JUNCTION",
                0,
                DateTimeOffset.Now,
                Path.GetFullPath(step.DestinationPath!),
                step.DestinationInstance,
                false,
                step.SourceInstance ?? plan.Instance);
        }

        if (step.Kind == OperationKind.MoveDirectory)
        {
            RequireDestination(step);
            if (!Directory.Exists(step.SourcePath))
            {
                throw new DirectoryNotFoundException(step.SourcePath);
            }

            EnsureDestinationAbsent(step.DestinationPath!);
            return new BackupRecord(
                step.Id,
                step.Kind,
                Path.GetFullPath(step.SourcePath),
                string.Empty,
                "DIRECTORY_MOVE",
                "DIRECTORY_MOVE",
                0,
                DateTimeOffset.Now,
                Path.GetFullPath(step.DestinationPath!),
                step.DestinationInstance,
                true,
                step.SourceInstance ?? plan.Instance);
        }

        if (!File.Exists(step.SourcePath))
        {
            throw new FileNotFoundException("Operation source does not exist.", step.SourcePath);
        }

        var backup = await backups.BackupAsync(
                plan.Instance,
                runId,
                step.Id,
                step.SourcePath,
                step.Kind,
                cancellationToken,
                step.AllowUserData,
                step.SourceInstance)
            .ConfigureAwait(false);

        switch (step.Kind)
        {
            case OperationKind.MoveToQuarantine:
            case OperationKind.MoveFile:
                RequireDestination(step);
                EnsureDestinationAbsent(step.DestinationPath!);
                break;
            case OperationKind.CopyFile:
            case OperationKind.RestoreFile:
                RequireDestination(step);
                EnsureDestinationAbsent(step.DestinationPath!);
                break;
            case OperationKind.ReplaceFile:
                RequireDestination(step);
                if (!File.Exists(step.DestinationPath))
                {
                    throw new FileNotFoundException(
                        "Replacement source does not exist.",
                        step.DestinationPath);
                }
                break;
            case OperationKind.UpdateIniValue:
                break;
            default:
                throw new NotSupportedException($"Unsupported operation kind: {step.Kind}");
        }

        return backup with
        {
            DestinationPath = step.DestinationPath is null
                ? null
                : Path.GetFullPath(step.DestinationPath),
            DestinationInstance = step.DestinationInstance
        };
    }

    private static async Task<BackupRecord> ApplyStepAsync(
        OperationStep step,
        BackupRecord prepared,
        CancellationToken cancellationToken)
    {
        switch (step.Kind)
        {
            case OperationKind.CreateDirectory:
                Directory.CreateDirectory(step.SourcePath);
                return prepared;
            case OperationKind.CreateJunction:
                Directory.CreateDirectory(Path.GetDirectoryName(step.SourcePath)!);
                await JunctionOperations.CreateAsync(
                        step.SourcePath,
                        step.DestinationPath!,
                        cancellationToken)
                    .ConfigureAwait(false);
                return prepared;
            case OperationKind.MoveDirectory:
                Directory.CreateDirectory(Path.GetDirectoryName(step.DestinationPath!)!);
                Directory.Move(step.SourcePath, step.DestinationPath!);
                return prepared;
            case OperationKind.MoveToQuarantine:
            case OperationKind.MoveFile:
                Directory.CreateDirectory(Path.GetDirectoryName(step.DestinationPath!)!);
                File.Move(step.SourcePath, step.DestinationPath!, false);
                break;
            case OperationKind.CopyFile:
            case OperationKind.RestoreFile:
                Directory.CreateDirectory(Path.GetDirectoryName(step.DestinationPath!)!);
                File.Copy(step.SourcePath, step.DestinationPath!, false);
                break;
            case OperationKind.ReplaceFile:
                File.Copy(step.DestinationPath!, step.SourcePath, true);
                break;
            case OperationKind.UpdateIniValue:
                await IniFileEditor.UpdateValueAsync(
                        step.SourcePath,
                        step.IniSection!,
                        step.IniKey!,
                        step.IniValue!,
                        cancellationToken)
                    .ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException($"Unsupported operation kind: {step.Kind}");
        }

        var afterPath = step.Kind is OperationKind.MoveToQuarantine
            or OperationKind.MoveFile
            or OperationKind.CopyFile
            or OperationKind.RestoreFile
            ? step.DestinationPath!
            : step.SourcePath;
        var afterHash = await BackupService.HashAsync(afterPath, cancellationToken)
            .ConfigureAwait(false);
        return prepared with
        {
            Sha256After = afterHash,
        };
    }

    private async Task SaveManifestAsync(
        GameInstanceId instance,
        string runId,
        IReadOnlyList<BackupRecord> records,
        CancellationToken cancellationToken)
    {
        var runDirectory = reports.GetRunDirectory(instance, runId);
        Directory.CreateDirectory(runDirectory);
        var manifestPath = Path.Combine(runDirectory, "operation-manifest.json");
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };
        var temporaryPath = manifestPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(
                    temporaryPath,
                    JsonSerializer.Serialize(records, options),
                    cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporaryPath, manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private Task SaveOperationRunAsync(
        OperationPlan plan,
        string runId,
        DateTimeOffset startedAt,
        string status,
        int appliedCount,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(
            reports.GetRunDirectory(plan.Instance, runId),
            "operation-manifest.json");
        return reports.SaveRunAsync(
            new RunRecord(
                ManagerApi.ReportSchemaVersion,
                runId,
                plan.Instance,
                GameApplication.Studio,
                startedAt,
                DateTimeOffset.Now,
                status,
                0,
                0,
                appliedCount,
                manifestPath),
            cancellationToken);
    }

    private static void RequireDestination(OperationStep step)
    {
        if (string.IsNullOrWhiteSpace(step.DestinationPath))
        {
            throw new InvalidOperationException($"Operation step '{step.Id}' requires a destination.");
        }
    }

    private static void ValidateIniStep(OperationStep step)
    {
        if (!string.IsNullOrWhiteSpace(step.DestinationPath))
        {
            throw new InvalidOperationException(
                $"INI operation '{step.Id}' must not use a destination path.");
        }

        if (string.IsNullOrWhiteSpace(step.IniSection) ||
            string.IsNullOrWhiteSpace(step.IniKey) ||
            step.IniValue is null)
        {
            throw new InvalidOperationException(
                $"INI operation '{step.Id}' is missing its typed section, key, or value.");
        }

        foreach (var value in new[] { step.IniSection, step.IniKey, step.IniValue })
        {
            if (value!.IndexOfAny(new[] { '\r', '\n' }) >= 0)
            {
                throw new InvalidOperationException(
                    $"INI operation '{step.Id}' contains an invalid line break.");
            }
        }

        if (step.IniSection.Contains('[') ||
            step.IniSection.Contains(']') ||
            step.IniKey.Contains('='))
        {
            throw new InvalidOperationException(
                $"INI operation '{step.Id}' contains an invalid section or key.");
        }
    }

    private static void EnsureDestinationAbsent(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new IOException($"Operation refuses to overwrite an existing target: {path}");
        }
    }
}

public sealed class RestoreService(
    IReportStore reports,
    IGameInstanceService instances,
    IEventBus events) : IRestoreService
{
    public async Task<OperationResult> RestoreRunAsync(
        GameInstanceId instance,
        string runId,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        if (!confirmed)
        {
            throw new InvalidOperationException("Restore requires explicit confirmation.");
        }

        var runDirectory = reports.GetRunDirectory(instance, runId);
        var manifestPath = Path.Combine(runDirectory, "operation-manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException("Operation manifest was not found.", manifestPath);
        }

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };
        var records = JsonSerializer.Deserialize<List<BackupRecord>>(
                          await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false),
                          options)
                      ?? new List<BackupRecord>();
        if (records.Count == 0)
        {
            throw new InvalidDataException(
                "Operation manifest contains no restorable records.");
        }
        var affectedInstances = records
            .SelectMany(record => new[]
            {
                record.SourceInstance ?? instance,
                record.DestinationInstance ?? instance
            })
            .Append(instance)
            .Distinct()
            .ToArray();
        if (affectedInstances.Any(instances.IsGameRunning))
        {
            throw new InvalidOperationException(
                "Close every affected Koikatu instance before restoring files.");
        }

        foreach (var record in records)
        {
            if (!string.IsNullOrWhiteSpace(record.BackupPath) &&
                !IsWithin(record.BackupPath, runDirectory))
            {
                throw new InvalidDataException(
                    $"Backup path is outside this run directory: {record.BackupPath}");
            }
        }

        var messages = new List<string>();

        foreach (var record in records.AsEnumerable().Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RestoreRecordAsync(record, instance, instances, cancellationToken)
                .ConfigureAwait(false);
            messages.Add($"Restored {record.OriginalPath}");
        }

        var runRecordPath = Path.Combine(runDirectory, "run-record.json");
        if (File.Exists(runRecordPath))
        {
            try
            {
                var runRecord = JsonSerializer.Deserialize<RunRecord>(
                    await File.ReadAllTextAsync(runRecordPath, cancellationToken)
                        .ConfigureAwait(false),
                    options);
                if (runRecord is not null)
                {
                    await reports.SaveRunAsync(
                            runRecord with
                            {
                                CompletedAt = DateTimeOffset.Now,
                                Status = "Restored",
                                AppliedCount = 0
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (JsonException)
            {
                // The file restoration succeeded; preserve a malformed historical record.
            }
        }

        var receiptPath = Path.Combine(runDirectory, "restore-result.json");
        var receipt = new
        {
            schemaVersion = ManagerApi.ReportSchemaVersion,
            runId,
            instance,
            restoredAt = DateTimeOffset.Now,
            status = "Restored",
            restoredFiles = records.Select(record => new
            {
                record.ActionId,
                kind = record.Kind.ToString(),
                record.OriginalPath,
                record.BackupPath,
                restoredSha256 = record.Sha256Before,
                replacedSha256 = record.Sha256After
            })
        };
        await File.WriteAllTextAsync(
                receiptPath,
                JsonSerializer.Serialize(receipt, options),
                cancellationToken)
            .ConfigureAwait(false);

        var result = new OperationResult("restore", true, runId, messages, records);
        await events.PublishAsync(new OperationCompletedEvent(instance, result)).ConfigureAwait(false);
        return result;
    }

    internal static async Task RestoreRecordAsync(
        BackupRecord record,
        GameInstanceId sourceInstance,
        IGameInstanceService instances,
        CancellationToken cancellationToken)
    {
        var effectiveSourceInstance = record.SourceInstance ?? sourceInstance;
        if (!instances.IsPathAllowed(
                effectiveSourceInstance,
                record.OriginalPath,
                allowUserData: true))
        {
            throw new InvalidOperationException(
                $"Restore target is outside allowed roots: {record.OriginalPath}");
        }

        if (record.Kind == OperationKind.CreateDirectory)
        {
            if (!Directory.Exists(record.OriginalPath))
            {
                return;
            }

            if (Directory.EnumerateFileSystemEntries(record.OriginalPath).Any())
            {
                throw new IOException(
                    $"Created directory is no longer empty and will not be removed: {record.OriginalPath}");
            }

            Directory.Delete(record.OriginalPath);
            return;
        }

        if (record.Kind == OperationKind.MoveDirectory)
        {
            if (string.IsNullOrWhiteSpace(record.DestinationPath) ||
                !Directory.Exists(record.DestinationPath))
            {
                if (Directory.Exists(record.OriginalPath))
                {
                    return;
                }

                throw new DirectoryNotFoundException(record.DestinationPath);
            }

            var destinationInstance = record.DestinationInstance ?? sourceInstance;
            if (!instances.IsPathAllowed(
                    destinationInstance,
                    record.DestinationPath,
                    allowUserData: true))
            {
                throw new InvalidOperationException(
                    $"Moved directory is outside allowed roots: {record.DestinationPath}");
            }

            if (Directory.Exists(record.OriginalPath) || File.Exists(record.OriginalPath))
            {
                throw new IOException(
                    $"Restore refuses to overwrite an existing path: {record.OriginalPath}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(record.OriginalPath)!);
            Directory.Move(record.DestinationPath, record.OriginalPath);
            return;
        }

        if (record.Kind == OperationKind.CreateJunction)
        {
            var junction = new DirectoryInfo(record.OriginalPath);
            if (!junction.Exists)
            {
                return;
            }

            if ((junction.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                throw new IOException(
                    $"路径已不是目录链接，拒绝删除真实目录：{record.OriginalPath}");
            }

            Directory.Delete(record.OriginalPath, false);
            return;
        }

        if (record.Kind is OperationKind.CopyFile or OperationKind.RestoreFile)
        {
            await DeleteCreatedDestinationAsync(
                    record,
                    effectiveSourceInstance,
                    instances,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (record.Kind is OperationKind.MoveFile or OperationKind.MoveToQuarantine)
        {
            if (string.IsNullOrWhiteSpace(record.DestinationPath) ||
                !File.Exists(record.DestinationPath))
            {
                if (File.Exists(record.OriginalPath))
                {
                    return;
                }

                throw new FileNotFoundException(
                    "Moved file is missing.",
                    record.DestinationPath);
            }

            var destinationInstance = record.DestinationInstance ?? sourceInstance;
            if (!instances.IsPathAllowed(
                    destinationInstance,
                    record.DestinationPath,
                    allowUserData: true))
            {
                throw new InvalidOperationException(
                    $"Moved file is outside allowed roots: {record.DestinationPath}");
            }

            await EnsureAfterHashAsync(
                    record.DestinationPath,
                    record.Sha256After,
                    cancellationToken)
                .ConfigureAwait(false);
            if (File.Exists(record.OriginalPath) || Directory.Exists(record.OriginalPath))
            {
                throw new IOException(
                    $"Restore refuses to overwrite an existing path: {record.OriginalPath}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(record.OriginalPath)!);
            File.Move(record.DestinationPath, record.OriginalPath);
            return;
        }

        if (!File.Exists(record.BackupPath))
        {
            throw new FileNotFoundException("Backup file is missing.", record.BackupPath);
        }

        var backupHash = await BackupService.HashAsync(
                record.BackupPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(
                backupHash,
                record.Sha256Before,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Backup SHA-256 does not match the operation manifest: {record.BackupPath}");
        }

        if (File.Exists(record.OriginalPath))
        {
            await EnsureAfterHashAsync(
                    record.OriginalPath,
                    record.Sha256After,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(record.OriginalPath)!);
        File.Copy(record.BackupPath, record.OriginalPath, true);
        var restoredHash = await BackupService.HashAsync(
                record.OriginalPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(
                restoredHash,
                record.Sha256Before,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                $"Restored file SHA-256 does not match the backup: {record.OriginalPath}");
        }
    }

    private static async Task DeleteCreatedDestinationAsync(
        BackupRecord record,
        GameInstanceId sourceInstance,
        IGameInstanceService instances,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.DestinationPath) ||
            !File.Exists(record.DestinationPath))
        {
            return;
        }

        var destinationInstance = record.DestinationInstance ?? sourceInstance;
        if (!instances.IsPathAllowed(
                destinationInstance,
                record.DestinationPath,
                allowUserData: true))
        {
            throw new InvalidOperationException(
                $"Created destination is outside allowed roots: {record.DestinationPath}");
        }

        await EnsureAfterHashAsync(
                record.DestinationPath,
                record.Sha256After,
                cancellationToken)
            .ConfigureAwait(false);
        File.Delete(record.DestinationPath);
    }

    private static async Task EnsureAfterHashAsync(
        string path,
        string? expectedHash,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            return;
        }

        var currentHash = await BackupService.HashAsync(path, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(currentHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Restore would overwrite or remove a changed file: {path}");
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(
                   fullRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }
}
