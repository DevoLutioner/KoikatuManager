using System.Diagnostics;
using System.Text;
using System.Text.Json;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class InstanceLinkService : IInstanceLinkService
{
    private readonly IGameInstanceService instances;
    private readonly IOperationService operations;
    private readonly IRestoreService restore;
    private static readonly string[] BuiltInLinkNames =
    {
        "chara",
        "coordinate",
        @"studio\scene",
        @"studio\pose"
    };
    private const int CustomConfigurationSchemaVersion = 1;
    private const int MaximumDiscoveryDepth = 4;
    private const int MaximumDiscoveredDirectories = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public InstanceLinkService(
        IGameInstanceService instances,
        IOperationService operations,
        IRestoreService restore)
    {
        this.instances = instances;
        this.operations = operations;
        this.restore = restore;
    }

    public Task<InstanceDataLinkInspection> InspectAsync(
        GameInstanceId instance,
        IReadOnlyList<string>? additionalDirectories,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => InspectCore(instance, additionalDirectories, cancellationToken),
            cancellationToken);

    public string NormalizeRelativeDirectory(string relativeDirectory) =>
        NormalizeRelativeDirectoryCore(relativeDirectory);

    public async Task SetCustomDirectoriesAsync(
        GameInstanceId instance,
        IReadOnlyList<string> relativeDirectories,
        CancellationToken cancellationToken)
    {
        _ = instances.Get(instance);
        var normalized = NormalizeDirectories(relativeDirectories);
        var manifestRoot = GetManifestRoot(instance);
        Directory.CreateDirectory(manifestRoot);
        var path = GetCustomConfigurationPath(manifestRoot);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        var document = new CustomLinkConfiguration(
            CustomConfigurationSchemaVersion,
            normalized,
            DateTimeOffset.Now);
        try
        {
            await File.WriteAllTextAsync(
                    temporary,
                    JsonSerializer.Serialize(document, JsonOptions),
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

    public async Task<InstanceLinkSyncResult> SyncAsync(
        GameInstanceId instance,
        GameInstanceId sharedInstance,
        IReadOnlyList<string> relativeDirectories,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        if (!confirmed)
        {
            throw new InvalidOperationException(
                "实例数据同步需要明确确认。");
        }

        if (instance == sharedInstance)
        {
            throw new InvalidOperationException(
                "共享源与目标实例不能相同。");
        }

        var selectedDirectories = NormalizeDirectories(relativeDirectories);
        if (selectedDirectories.Count == 0)
        {
            throw new InvalidOperationException(
                "请至少选择一个要共享的 UserData 目录。");
        }
        ValidateNoOverlappingDirectories(selectedDirectories);

        var descriptor = instances.Get(instance);
        var sharedDescriptor = instances.Get(sharedInstance);
        if (instances.IsGameRunning(instance) ||
            instances.IsGameRunning(sharedInstance))
        {
            throw new InvalidOperationException(
                "请先关闭目标实例与共享源实例，再同步 UserData。");
        }

        var manifestRoot = GetManifestRoot(instance);
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var backupRoot = Path.Combine(
            ManagerPaths.GetQuarantineRoot(instance),
            "InstanceLinks",
            timestamp);
        var before = InspectCore(instance, selectedDirectories, cancellationToken);
        var steps = new List<OperationStep>();
        var manifestLinks = new List<ManifestLink>();
        foreach (var name in selectedDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var link = before.Links.Single(item =>
                item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var targetPath = Path.Combine(sharedDescriptor.RootPath, "UserData", name);
            if (!Directory.Exists(targetPath))
            {
                throw new DirectoryNotFoundException(targetPath);
            }

            if (link.IsLinked)
            {
                if (PathsEqual(link.TargetPath, targetPath))
                {
                    manifestLinks.Add(new ManifestLink(name, link.PreservedPath));
                    continue;
                }

                throw new InvalidOperationException(
                    $"目录已经链接到其他位置，请先恢复后再同步：{link.LinkPath}");
            }

            string? preservedPath = null;
            if (link.HasPhysicalData)
            {
                preservedPath = Path.Combine(backupRoot, name);
                steps.Add(new OperationStep(
                    $"instance-link-preserve-{Sanitize(name)}",
                    OperationKind.MoveDirectory,
                    link.LinkPath,
                    preservedPath,
                    $"保留原目录：{name}",
                    AllowUserData: true,
                    DestinationInstance: instance,
                    SourceInstance: instance));
            }

            steps.Add(new OperationStep(
                $"instance-link-create-{Sanitize(name)}",
                OperationKind.CreateJunction,
                link.LinkPath,
                targetPath,
                $"创建共享目录链接：{name}",
                AllowUserData: true,
                DestinationInstance: sharedInstance,
                SourceInstance: instance));
            manifestLinks.Add(new ManifestLink(name, preservedPath));
        }

        if (steps.Count == 0)
        {
            var unchanged = before.Links
                .Where(link => selectedDirectories.Contains(
                    link.Name,
                    StringComparer.OrdinalIgnoreCase))
                .Select(link => link.LinkPath)
                .ToArray();
            return new InstanceLinkSyncResult(
                instance,
                sharedInstance,
                DateTimeOffset.Now,
                string.Empty,
                Path.Combine(manifestRoot, "profile-links-manifest.json"),
                unchanged,
                Array.Empty<string>(),
                $"所选 {unchanged.Length} 个目录已经链接到 {sharedDescriptor.DisplayName}，无需修改。");
        }

        var plan = new OperationPlan(
            $"instance-links-{Guid.NewGuid():N}",
            instance,
            "instance-links",
            $"共享 UserData 到 {sharedDescriptor.DisplayName}",
            RiskLevel.High,
            true,
            true,
            true,
            steps);
        var operationResult = await operations.ExecuteAsync(
                plan,
                confirmed: true,
                cancellationToken)
            .ConfigureAwait(false);
        var existingManifest = ReadManifest(manifestRoot);
        var activeRunIds = GetActiveRunIds(existingManifest)
            .Append(operationResult.RunId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var mergedLinks = MergeManifestLinks(
            existingManifest?.Links,
            manifestLinks);
        var manifest = new ManifestDocument(
            "Applied",
            operationResult.RunId,
            activeRunIds,
            backupRoot,
            mergedLinks);
        try
        {
            await WriteManifestAsync(manifestRoot, manifest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await restore.RestoreRunAsync(
                    instance,
                    operationResult.RunId,
                    confirmed: true,
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        var created = steps
            .Where(step => step.Kind == OperationKind.CreateJunction)
            .Select(step => step.SourcePath)
            .ToArray();
        var preserved = manifestLinks
            .Select(link => link.PreservedPath)
            .Where(path => !string.IsNullOrWhiteSpace(path) &&
                           Directory.Exists(path))
            .Cast<string>()
            .ToArray();
        return new InstanceLinkSyncResult(
            instance,
            sharedInstance,
            DateTimeOffset.Now,
            backupRoot,
            Path.Combine(manifestRoot, "profile-links-manifest.json"),
            created,
            preserved,
            $"已备份 {preserved.Length} 个目录并创建 {created.Length} 条链接，指向 {sharedDescriptor.DisplayName}。");
    }

    public async Task<InstanceLinkSyncResult> RestoreAsync(
        GameInstanceId instance,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        if (!confirmed)
        {
            throw new InvalidOperationException(
                "恢复原数据需要明确确认。");
        }

        if (instances.IsGameRunning(instance))
        {
            throw new InvalidOperationException(
                "请先关闭该实例，再恢复原 UserData。");
        }

        var manifestRoot = GetManifestRoot(instance);
        var manifest = ReadManifest(manifestRoot);
        var activeRunIds = GetActiveRunIds(manifest).ToList();
        if (activeRunIds.Count > 0)
        {
            foreach (var runId in activeRunIds.AsEnumerable().Reverse().ToArray())
            {
                await restore.RestoreRunAsync(
                        instance,
                        runId,
                        confirmed: true,
                        cancellationToken)
                    .ConfigureAwait(false);
                activeRunIds.RemoveAll(item =>
                    item.Equals(runId, StringComparison.OrdinalIgnoreCase));
                await WriteManifestAsync(
                        manifestRoot,
                        manifest! with
                        {
                            Status = activeRunIds.Count == 0
                                ? "Restored"
                                : "Applied",
                            ManagerRunId = activeRunIds.LastOrDefault(),
                            ManagerRunIds = activeRunIds.ToArray()
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var managedInspection = InspectCore(
                instance,
                null,
                CancellationToken.None);
            var managedRestored = managedInspection.Links
                .Where(link => !link.IsLinked &&
                               (Directory.Exists(link.LinkPath) ||
                                link.PreservedExists))
                .Select(link => link.LinkPath)
                .ToArray();
            return new InstanceLinkSyncResult(
                instance,
                instance,
                DateTimeOffset.Now,
                manifest!.BackupRoot ?? string.Empty,
                Path.Combine(manifestRoot, "profile-links-manifest.json"),
                Array.Empty<string>(),
                managedRestored,
                $"已通过统一操作清单恢复 {managedRestored.Length} 个原目录。");
        }

        // Compatibility path for profiles linked by 3.1.0 and earlier.
        var descriptor = instances.Get(instance);
        var scriptPath = GetSyncScriptPath();
        await RunPowerShellAsync(
                scriptPath,
                new[]
                {
                    "-Restore",
                    "-InstanceRoot",
                    descriptor.RootPath,
                    "-ManifestRoot",
                    manifestRoot,
                    "-Force"
                },
                cancellationToken)
            .ConfigureAwait(false);

        var inspection = InspectCore(instance, null, CancellationToken.None);
        var restored = inspection.Links
            .Where(link => !link.IsLinked &&
                           (Directory.Exists(link.LinkPath) ||
                            link.PreservedExists))
            .Select(link => link.LinkPath)
            .ToArray();
        return new InstanceLinkSyncResult(
            instance,
            instance,
            DateTimeOffset.Now,
            string.Empty,
            Path.Combine(manifestRoot, "profile-links-manifest.json"),
            Array.Empty<string>(),
            restored,
            $"已移除 {inspection.Links.Count(link => !link.IsLinked)} 处链接并恢复原目录。");
    }

    private InstanceDataLinkInspection InspectCore(
        GameInstanceId instance,
        IReadOnlyList<string>? additionalDirectories,
        CancellationToken cancellationToken)
    {
        var descriptor = instances.Get(instance);
        var root = descriptor.RootPath;
        var manifestRoot = GetManifestRoot(instance);
        var manifest = ReadManifest(manifestRoot);
        var customDirectories = ReadCustomDirectories(manifestRoot);
        var discoveredDirectories = DiscoverLinkedDirectories(
            Path.Combine(root, "UserData"),
            cancellationToken);
        var names = NormalizeDirectories(
            BuiltInLinkNames
                .Concat(customDirectories)
                .Concat(manifest?.Links?
                    .Select(link => link.Name)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Cast<string>() ?? Array.Empty<string>())
                .Concat(discoveredDirectories)
                .Concat(additionalDirectories ?? Array.Empty<string>()));
        var links = new List<InstanceDataLinkDescriptor>();
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var linkPath = Path.Combine(root, "UserData", name);
            var directory = new DirectoryInfo(linkPath);
            var isReparse = TryGetLinkTarget(directory, root, out var target);

            var targetExists = !string.IsNullOrWhiteSpace(target) &&
                               Directory.Exists(target);
            var hasPhysicalData = directory.Exists && !isReparse;
            var preserved = manifest?.Links?
                                .FirstOrDefault(item =>
                                    string.Equals(
                                        item.Name,
                                        name,
                                        StringComparison.OrdinalIgnoreCase))
                                ?.PreservedPath
                            ?? FindNewestPreserved(root, name, instance);
            var stateText = isReparse
                ? string.IsNullOrWhiteSpace(target)
                    ? "已链接（无法读取目标）"
                    : targetExists
                        ? $"已链接 → {target}"
                        : $"链接目标缺失 → {target}"
                : hasPhysicalData
                    ? "真实目录（尚未链接）"
                    : "缺失";
            links.Add(new InstanceDataLinkDescriptor(
                name,
                linkPath,
                target,
                isReparse,
                targetExists,
                preserved,
                preserved is not null && Directory.Exists(preserved),
                hasPhysicalData,
                stateText,
                BuiltInLinkNames.Contains(
                    name,
                    StringComparer.OrdinalIgnoreCase),
                customDirectories.Contains(
                    name,
                    StringComparer.OrdinalIgnoreCase),
                discoveredDirectories.Contains(
                    name,
                    StringComparer.OrdinalIgnoreCase)));
        }

        var femaleCount = CountPngs(Path.Combine(root, "UserData", "chara", "female"), cancellationToken);
        var maleCount = CountPngs(Path.Combine(root, "UserData", "chara", "male"), cancellationToken);
        var sceneCount = CountPngs(Path.Combine(root, "UserData", "studio", "scene"), cancellationToken);
        var linkedCount = links.Count(link => link.IsLinked);
        var preservedAny = links.Any(link => link.PreservedExists);
        var summary =
            $"{linkedCount}/{links.Count} 处已链接；" +
            $"女性 {femaleCount:N0}、男性 {maleCount:N0}、场景 {sceneCount:N0}；" +
            (preservedAny ? "原数据备份存在。" : "没有找到原数据备份。");
        return new InstanceDataLinkInspection(
            instance,
            root,
            links,
            linkedCount,
            femaleCount,
            maleCount,
            sceneCount,
            summary);
    }

    private static IReadOnlyList<string> NormalizeDirectories(
        IEnumerable<string> directories)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            var normalized = NormalizeRelativeDirectoryCore(directory);
            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static string NormalizeRelativeDirectoryCore(string value)
    {
        var normalized = value.Trim().Replace('/', '\\').Trim('\\');
        if (normalized.StartsWith(
                "UserData\\",
                StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["UserData\\".Length..];
        }

        if (string.IsNullOrWhiteSpace(normalized) ||
            Path.IsPathRooted(value) ||
            value.Contains(':') ||
            normalized.Length > 220)
        {
            throw new ArgumentException(
                "请输入 UserData 下的相对目录，例如 Overlays 或 studio\\scene。",
                nameof(value));
        }

        var invalid = Path.GetInvalidFileNameChars();
        var reserved = new HashSet<string>(
            new[]
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            },
            StringComparer.OrdinalIgnoreCase);
        var segments = normalized.Split(
            '\\',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 ||
            segments.Any(segment =>
                segment is "." or ".." ||
                segment.EndsWith(' ') ||
                segment.EndsWith('.') ||
                segment.IndexOfAny(invalid) >= 0 ||
                reserved.Contains(Path.GetFileNameWithoutExtension(segment))))
        {
            throw new ArgumentException(
                "自定义目录包含无效、保留或越界路径片段。",
                nameof(value));
        }

        return string.Join('\\', segments);
    }

    private static void ValidateNoOverlappingDirectories(
        IReadOnlyList<string> directories)
    {
        for (var left = 0; left < directories.Count; left++)
        {
            for (var right = left + 1; right < directories.Count; right++)
            {
                if (IsParentDirectory(directories[left], directories[right]) ||
                    IsParentDirectory(directories[right], directories[left]))
                {
                    throw new InvalidOperationException(
                        $"不能同时链接父目录和子目录：{directories[left]} / {directories[right]}");
                }
            }
        }
    }

    private static bool IsParentDirectory(string parent, string child) =>
        child.StartsWith(
            parent.TrimEnd('\\') + '\\',
            StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> DiscoverLinkedDirectories(
        string userDataRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(userDataRoot))
        {
            return Array.Empty<string>();
        }

        var root = Path.GetFullPath(userDataRoot).TrimEnd('\\');
        var result = new List<string>();
        var queue = new Queue<(DirectoryInfo Directory, int Depth)>();
        queue.Enqueue((new DirectoryInfo(root), 0));
        var inspected = 0;
        while (queue.Count > 0 && inspected < MaximumDiscoveredDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (parent, depth) = queue.Dequeue();
            DirectoryInfo[] children;
            try
            {
                children = parent.EnumerateDirectories().ToArray();
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++inspected > MaximumDiscoveredDirectories)
                {
                    break;
                }

                try
                {
                    var relative = child.FullName.Substring(root.Length)
                        .TrimStart('\\');
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        result.Add(NormalizeRelativeDirectoryCore(relative));
                    }
                    else if (depth + 1 < MaximumDiscoveryDepth)
                    {
                        queue.Enqueue((child, depth + 1));
                    }
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or
                        ArgumentException)
                {
                    // Continue with the rest of UserData when one entry is unreadable.
                }
            }
        }

        return result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool TryGetLinkTarget(
        DirectoryInfo directory,
        string fallbackRoot,
        out string? target)
    {
        target = null;
        try
        {
            directory.Refresh();
            if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                return false;
            }

            target = directory.LinkTarget;
            if (target?.StartsWith(@"\??\", StringComparison.Ordinal) == true ||
                target?.StartsWith(@"\\?\", StringComparison.Ordinal) == true)
            {
                target = target[4..];
            }
            if (!string.IsNullOrWhiteSpace(target) &&
                !Path.IsPathRooted(target))
            {
                target = Path.GetFullPath(
                    Path.Combine(
                        directory.Parent?.FullName ?? fallbackRoot,
                        target));
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string GetManifestRoot(GameInstanceId instance) =>
        Path.Combine(ManagerPaths.ProfileRoot, instance.ToString());

    private static string GetCustomConfigurationPath(string manifestRoot) =>
        Path.Combine(manifestRoot, "instance-links-settings-v1.json");

    private static IReadOnlyList<string> ReadCustomDirectories(
        string manifestRoot)
    {
        var path = GetCustomConfigurationPath(manifestRoot);
        if (!File.Exists(path))
        {
            return Array.Empty<string>();
        }

        try
        {
            var document = JsonSerializer.Deserialize<CustomLinkConfiguration>(
                File.ReadAllText(path),
                JsonOptions);
            return document is null ||
                   document.SchemaVersion > CustomConfigurationSchemaVersion
                ? Array.Empty<string>()
                : NormalizeDirectories(
                    document.Directories ?? Array.Empty<string>());
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or ArgumentException)
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> GetActiveRunIds(
        ManifestDocument? manifest)
    {
        if (manifest is null ||
            manifest.Status?.Equals(
                "Restored",
                StringComparison.OrdinalIgnoreCase) == true)
        {
            return Array.Empty<string>();
        }

        return (manifest.ManagerRunIds ?? Array.Empty<string>())
            .Append(manifest.ManagerRunId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<ManifestLink> MergeManifestLinks(
        IReadOnlyList<ManifestLink>? existing,
        IReadOnlyList<ManifestLink> current)
    {
        var merged = new Dictionary<string, ManifestLink>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var link in existing ?? Array.Empty<ManifestLink>())
        {
            if (!string.IsNullOrWhiteSpace(link.Name))
            {
                merged[NormalizeRelativeDirectoryCore(link.Name)] = link;
            }
        }
        foreach (var link in current)
        {
            if (string.IsNullOrWhiteSpace(link.Name))
            {
                continue;
            }

            var name = NormalizeRelativeDirectoryCore(link.Name);
            merged.TryGetValue(name, out var previous);
            merged[name] = new ManifestLink(
                name,
                link.PreservedPath ?? previous?.PreservedPath);
        }

        return merged.Values
            .OrderBy(link => link.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? FindNewestPreserved(
        string instanceRoot,
        string linkName,
        GameInstanceId instance)
    {
        var candidates = new List<string>();
        candidates.Add(Path.Combine(
            instanceRoot,
            "Backup",
            "PreservedUserData"));
        candidates.Add(Path.Combine(
            ManagerPaths.ProfileRoot,
            instance.ToString(),
            "PreservedUserData"));
        string? newest = null;
        foreach (var candidateRoot in candidates
                     .Where(Directory.Exists)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var match = new DirectoryInfo(candidateRoot)
                    .EnumerateDirectories()
                    .Where(directory =>
                        (directory.Attributes &
                         FileAttributes.ReparsePoint) == 0)
                    .OrderByDescending(directory => directory.Name,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(directory => Path.Combine(
                        directory.FullName,
                        linkName))
                    .FirstOrDefault(Directory.Exists);
                if (match is not null &&
                    (newest is null ||
                     string.Compare(match, newest, StringComparison.OrdinalIgnoreCase) > 0))
                {
                    newest = match;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // Another backup candidate may still be readable.
            }
        }

        return newest;
    }

    private static int CountPngs(
        string path,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path))
        {
            return 0;
        }

        try
        {
            return Directory.EnumerateFiles(
                    path,
                    "*.png",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    })
                .Take(1_000_000)
                .Count();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string GetSyncScriptPath()
    {
        var path = Path.Combine(
            ManagerPaths.GetMaintenanceRoot(),
            "Sync-KoikatuSharedUserData.ps1");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "未找到内置实例数据同步脚本。",
                path);
        }

        return path;
    }

    private static async Task RunPowerShellAsync(
        string scriptPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = WindowsPowerShellLocator.GetExecutablePath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException(
                "无法启动 Windows PowerShell 执行实例数据同步。");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException(
                "实例数据同步超过 10 分钟，已终止。");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"实例数据同步失败（退出码 {process.ExitCode}）：" +
                Tail(stderr, 1500) +
                (string.IsNullOrWhiteSpace(stdout)
                    ? string.Empty
                    : Environment.NewLine + Tail(stdout, 800)));
        }
    }

    private static ManifestDocument? ReadManifest(string manifestRoot)
    {
        var path = Path.Combine(manifestRoot, "profile-links-manifest.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ManifestDocument>(
                File.ReadAllText(path),
                JsonOptions);
        }
        catch (Exception exception) when (
            exception is IOException or JsonException)
        {
            return null;
        }
    }

    private static async Task WriteManifestAsync(
        string manifestRoot,
        ManifestDocument manifest,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(manifestRoot);
        var path = Path.Combine(manifestRoot, "profile-links-manifest.json");
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(
                    temporary,
                    JsonSerializer.Serialize(manifest, JsonOptions),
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

    private static bool PathsEqual(string? first, string second) =>
        !string.IsNullOrWhiteSpace(first) &&
        Path.GetFullPath(first)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Equals(
                Path.GetFullPath(second)
                    .TrimEnd(
                        Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

    private static string Sanitize(string value) =>
        string.Concat(value.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ||
            character is '\\' or '/'
                ? '_'
                : character));

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or
                System.ComponentModel.Win32Exception)
        {
            // Process may have exited after the cancellation check.
        }
    }

    private static string Tail(string value, int maximumLength) =>
        value.Length <= maximumLength
            ? value
            : value[^maximumLength..];

    private sealed record ManifestDocument(
        string? Status,
        string? ManagerRunId,
        IReadOnlyList<string>? ManagerRunIds,
        string? BackupRoot,
        IReadOnlyList<ManifestLink>? Links);

    private sealed record ManifestLink(
        string? Name,
        string? PreservedPath);

    private sealed record CustomLinkConfiguration(
        int SchemaVersion,
        IReadOnlyList<string>? Directories,
        DateTimeOffset UpdatedAt);
}
