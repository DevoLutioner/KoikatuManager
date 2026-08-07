using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class InstanceDataToolsService(
    IGameInstanceService instances) : IInstanceDataToolsService
{
    private const string MmddIniRelativePath =
        @"BepInEx\plugins\Console\Lib\mmddirector.ini";
    private const string StilettoRelativePath =
        @"BepInEx\config\Stiletto";

    public Task<MmdPlaylistInspection> InspectMmdPlaylistAsync(
        GameInstanceId source,
        GameInstanceId destination,
        CancellationToken cancellationToken) =>
        Task.Run(() => InspectMmdPlaylistCore(source, destination, cancellationToken),
            cancellationToken);

    public Task<UserDataLinkInspection> InspectUserDataLinkAsync(
        GameInstanceId destination,
        GameInstanceId source,
        string folderName,
        CancellationToken cancellationToken) =>
        Task.Run(() => InspectUserDataLinkCore(destination, source, folderName, cancellationToken),
            cancellationToken);

    public Task<StilettoSyncInspection> InspectStilettoAsync(
        GameInstanceId source,
        GameInstanceId destination,
        CancellationToken cancellationToken) =>
        Task.Run(() => InspectStilettoCore(source, destination, cancellationToken),
            cancellationToken);

    public Task<ReShadeDedupeInspection> InspectReShadeDedupeAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken) =>
        Task.Run(() => InspectReShadeDedupeCore(instance, cancellationToken),
            cancellationToken);

    public OperationPlan BuildMmdPlaylistPlan(
        GameInstanceId source,
        GameInstanceId destination,
        MmdPlaylistInspection inspection)
    {
        if (inspection.SourceInstance != source ||
            inspection.DestinationInstance != destination)
        {
            throw new InvalidOperationException("检查结果与所选实例不匹配。");
        }

        var steps = new List<OperationStep>();
        if (inspection.SourcePlaylistExists)
        {
            if (inspection.DestinationPlaylistExists)
            {
                var same = FileHashesEqual(
                    inspection.SourcePlaylistPath,
                    inspection.DestinationPlaylistPath);
                if (!same)
                {
                    steps.Add(new OperationStep(
                        "mmd-playlist-replace",
                        OperationKind.ReplaceFile,
                        inspection.DestinationPlaylistPath,
                        inspection.SourcePlaylistPath,
                        "用源实例版本覆盖目标播放列表",
                        AllowUserData: true,
                        SourceInstance: destination,
                        DestinationInstance: source));
                }
            }
            else
            {
                steps.Add(new OperationStep(
                    "mmd-playlist-copy",
                    OperationKind.CopyFile,
                    inspection.SourcePlaylistPath,
                    inspection.DestinationPlaylistPath,
                    "复制 MMD 播放列表到目标实例",
                    AllowUserData: true,
                    SourceInstance: source,
                    DestinationInstance: destination));
            }
        }

        if (!string.Equals(
                inspection.DestinationConfiguredDefaultList,
                inspection.DestinationPlaylistPath,
                StringComparison.OrdinalIgnoreCase))
        {
            steps.Add(new OperationStep(
                "mmd-playlist-default",
                OperationKind.UpdateIniValue,
                inspection.DestinationIniPath,
                null,
                "把目标实例 MMD Director 默认播放列表指向新文件",
                SourceInstance: destination,
                IniSection: "Playlist",
                IniKey: "DefaultList",
                IniValue: inspection.DestinationPlaylistPath));
        }

        if (steps.Count == 0)
        {
            throw new InvalidOperationException("MMD 播放列表已经就绪，无需操作。");
        }

        return new OperationPlan(
            $"data-mmd-{Guid.NewGuid():N}",
            destination,
            "data-tools",
            "迁移 MMD 播放列表",
            RiskLevel.Low,
            true,
            true,
            true,
            steps);
    }

    public OperationPlan BuildUserDataLinkPlan(
        GameInstanceId destination,
        GameInstanceId source,
        UserDataLinkInspection inspection)
    {
        if (inspection.SourceInstance != source ||
            inspection.DestinationInstance != destination)
        {
            throw new InvalidOperationException("检查结果与所选实例不匹配。");
        }

        if (inspection.DestinationIsLink)
        {
            throw new InvalidOperationException("目标目录已经是链接，无需重复操作。");
        }

        if (!inspection.SourceExists)
        {
            throw new InvalidOperationException("源实例不存在该目录："
                + inspection.SourceFolderPath);
        }

        var steps = new List<OperationStep>();
        if (inspection.DestinationExists)
        {
            var preserved = Path.Combine(
                ManagerPaths.GetQuarantineRoot(destination),
                "UserDataLinks",
                DateTime.Now.ToString("yyyyMMdd_HHmmss"),
                inspection.FolderName);
            steps.Add(new OperationStep(
                "userdata-link-preserve",
                OperationKind.MoveDirectory,
                inspection.DestinationFolderPath,
                preserved,
                "把目标实例原目录移入隔离区保留",
                AllowUserData: true,
                SourceInstance: destination));
        }

        steps.Add(new OperationStep(
            "userdata-link-create",
            OperationKind.CreateJunction,
            inspection.DestinationFolderPath,
            inspection.SourceFolderPath,
            $"创建目录链接：{inspection.FolderName} → 源实例目录",
            AllowUserData: true,
            SourceInstance: destination,
            DestinationInstance: source));

        return new OperationPlan(
            $"data-link-{Guid.NewGuid():N}",
            destination,
            "data-tools",
            $"链接 {inspection.FolderName} 到源实例",
            RiskLevel.Medium,
            true,
            true,
            true,
            steps);
    }

    public OperationPlan BuildStilettoSyncPlan(
        GameInstanceId source,
        GameInstanceId destination,
        StilettoSyncInspection inspection)
    {
        if (inspection.SourceInstance != source ||
            inspection.DestinationInstance != destination)
        {
            throw new InvalidOperationException("检查结果与所选实例不匹配。");
        }

        var steps = new List<OperationStep>();
        foreach (var relative in inspection.FilesToCopy)
        {
            var src = Path.Combine(inspection.SourceDirectory, relative);
            var dst = Path.Combine(inspection.DestinationDirectory, relative);
            steps.Add(new OperationStep(
                "stiletto-copy-" + Sanitize(relative),
                OperationKind.CopyFile,
                src,
                dst,
                $"复制高跟数据：{relative}",
                SourceInstance: source,
                DestinationInstance: destination));
        }

        foreach (var relative in inspection.FilesToReplace)
        {
            var src = Path.Combine(inspection.SourceDirectory, relative);
            var dst = Path.Combine(inspection.DestinationDirectory, relative);
            steps.Add(new OperationStep(
                "stiletto-replace-" + Sanitize(relative),
                OperationKind.ReplaceFile,
                dst,
                src,
                $"用源实例版本覆盖高跟数据：{relative}",
                SourceInstance: destination,
                DestinationInstance: source));
        }

        if (steps.Count == 0)
        {
            throw new InvalidOperationException("Stiletto 高跟数据已经一致，无需操作。");
        }

        return new OperationPlan(
            $"data-stiletto-{Guid.NewGuid():N}",
            destination,
            "data-tools",
            "同步 Stiletto 高跟数据",
            RiskLevel.Low,
            true,
            true,
            true,
            steps);
    }

    public OperationPlan BuildReShadeDedupePlan(
        GameInstanceId instance,
        ReShadeDedupeInspection inspection)
    {
        if (inspection.Instance != instance)
        {
            throw new InvalidOperationException("检查结果与所选实例不匹配。");
        }

        if (inspection.Groups.Count == 0)
        {
            throw new InvalidOperationException("没有发现重复效果，无需清理。");
        }

        var quarantineRoot = Path.Combine(
            ManagerPaths.GetQuarantineRoot(instance),
            "ReShadeDedupe",
            DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        var steps = new List<OperationStep>();
        foreach (var group in inspection.Groups)
        {
            foreach (var removed in group.Removed)
            {
                var destinationPath = Path.Combine(quarantineRoot, removed.RelativePath);
                steps.Add(new OperationStep(
                    "reshade-dedupe-" + Sanitize(removed.RelativePath),
                    OperationKind.MoveToQuarantine,
                    Path.Combine(inspection.ShaderRoot, removed.RelativePath),
                    destinationPath,
                    $"移除重复效果 {group.EffectName}：{removed.RelativePath}"));
            }
        }

        return new OperationPlan(
            $"data-reshade-dedupe-{Guid.NewGuid():N}",
            instance,
            "data-tools",
            $"ReShade 效果查重（保留 {inspection.Groups.Count} 组新版）",
            RiskLevel.Low,
            true,
            true,
            true,
            steps);
    }

    private MmdPlaylistInspection InspectMmdPlaylistCore(
        GameInstanceId source,
        GameInstanceId destination,
        CancellationToken cancellationToken)
    {
        var sourceRoot = instances.Get(source).RootPath;
        var destinationRoot = instances.Get(destination).RootPath;
        var sourceIni = Path.Combine(sourceRoot, MmddIniRelativePath);
        var destinationIni = Path.Combine(destinationRoot, MmddIniRelativePath);
        var sourceConfigured = ReadIniValue(
            sourceIni,
            "Playlist",
            "DefaultList");
        string? sourcePlaylist = null;
        if (!string.IsNullOrWhiteSpace(sourceConfigured))
        {
            var full = Path.IsPathRooted(sourceConfigured)
                ? Path.GetFullPath(sourceConfigured)
                : Path.GetFullPath(Path.Combine(sourceRoot, sourceConfigured));
            if (IsWithin(full, sourceRoot))
            {
                sourcePlaylist = full;
            }
        }

        sourcePlaylist ??= Path.Combine(
            sourceRoot,
            "UserData",
            "MaterialEditor",
            "20.txt");
        var relative = Path.GetRelativePath(sourceRoot, sourcePlaylist);
        var destinationPlaylist = Path.Combine(destinationRoot, relative);
        var danceCount = File.Exists(sourcePlaylist)
            ? File.ReadLines(sourcePlaylist)
                .Count(line => line.TrimStart().StartsWith("["))
            : 0;
        var destinationConfigured = ReadIniValue(
            destinationIni,
            "Playlist",
            "DefaultList");
        cancellationToken.ThrowIfCancellationRequested();
        return new MmdPlaylistInspection(
            source,
            destination,
            sourcePlaylist,
            destinationPlaylist,
            sourceIni,
            destinationIni,
            File.Exists(sourcePlaylist),
            File.Exists(destinationPlaylist),
            sourceConfigured,
            destinationConfigured,
            danceCount);
    }

    private UserDataLinkInspection InspectUserDataLinkCore(
        GameInstanceId destination,
        GameInstanceId source,
        string folderName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderName) ||
            folderName is "." or ".." ||
            folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("无效的目录名。", nameof(folderName));
        }

        var destinationPath = Path.Combine(
            instances.Get(destination).RootPath,
            "UserData",
            folderName);
        var sourcePath = Path.Combine(
            instances.Get(source).RootPath,
            "UserData",
            folderName);
        var directory = new DirectoryInfo(destinationPath);
        var isLink = directory.Exists &&
                     (directory.Attributes & FileAttributes.ReparsePoint) != 0;
        string? target = null;
        if (isLink)
        {
            target = directory.LinkTarget;
            if (!string.IsNullOrWhiteSpace(target) &&
                !Path.IsPathRooted(target))
            {
                    target = Path.GetFullPath(
                        Path.Combine(
                            directory.Parent?.FullName ??
                            instances.Get(destination).RootPath,
                            target));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new UserDataLinkInspection(
            source,
            destination,
            folderName,
            sourcePath,
            destinationPath,
            Directory.Exists(sourcePath),
            directory.Exists,
            isLink,
            target);
    }

    private StilettoSyncInspection InspectStilettoCore(
        GameInstanceId source,
        GameInstanceId destination,
        CancellationToken cancellationToken)
    {
        var sourceDirectory = Path.Combine(
            instances.Get(source).RootPath,
            StilettoRelativePath);
        var destinationDirectory = Path.Combine(
            instances.Get(destination).RootPath,
            StilettoRelativePath);
        if (!Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException(sourceDirectory);
        }

        var filesToCopy = new List<string>();
        var filesToReplace = new List<string>();
        var flagsIdentical = false;
        var sourceFlags = Path.Combine(sourceDirectory, "_flags.txt");
        var destinationFlags = Path.Combine(destinationDirectory, "_flags.txt");
        if (File.Exists(sourceFlags) && File.Exists(destinationFlags))
        {
            flagsIdentical = FileHashesEqual(sourceFlags, destinationFlags);
        }

        foreach (var file in Directory.EnumerateFiles(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceDirectory, file);
            var destinationFile = Path.Combine(destinationDirectory, relative);
            if (!File.Exists(destinationFile))
            {
                filesToCopy.Add(relative);
            }
            else if (!FileHashesEqual(file, destinationFile))
            {
                filesToReplace.Add(relative);
            }
        }

        return new StilettoSyncInspection(
            source,
            destination,
            sourceDirectory,
            destinationDirectory,
            flagsIdentical,
            filesToCopy,
            filesToReplace);
    }

    private ReShadeDedupeInspection InspectReShadeDedupeCore(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        var descriptor = instances.Get(instance);
        var reshadeRoot = descriptor.ContentPaths?.ReShade ??
                          descriptor.RootPath;
        var shaderRoot = Path.Combine(
            reshadeRoot,
            "reshade-shaders",
            "Shaders");
        if (!Directory.Exists(shaderRoot))
        {
            throw new DirectoryNotFoundException(shaderRoot);
        }

        var groups = new Dictionary<string, List<ReShadeDedupeEntry>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(
                     shaderRoot,
                     "*.fx",
                     SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(shaderRoot, file);
            var name = Path.GetFileNameWithoutExtension(file)
                .ToLowerInvariant();
            if (!groups.TryGetValue(name, out var list))
            {
                list = new List<ReShadeDedupeEntry>();
                groups[name] = list;
            }

            var info = new FileInfo(file);
            list.Add(new ReShadeDedupeEntry(
                relative,
                BackupService.HashAsync(file, cancellationToken)
                    .GetAwaiter()
                    .GetResult(),
                info.LastWriteTimeUtc,
                info.Length));
        }

        var dedupeGroups = new List<ReShadeDedupeGroup>();
        foreach (var pair in groups
                     .Where(pair => pair.Value.Count > 1)
                     .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = pair.Value;
            var kept = SelectKept(items);
            dedupeGroups.Add(new ReShadeDedupeGroup(
                pair.Key,
                kept,
                items.Where(item => item.RelativePath != kept.RelativePath)
                    .OrderBy(item => item.RelativePath)
                    .ToArray()));
        }

        return new ReShadeDedupeInspection(
            instance,
            shaderRoot,
            groups.Sum(pair => pair.Value.Count),
            dedupeGroups.Count,
            dedupeGroups);
    }

    private static ReShadeDedupeEntry SelectKept(
        IReadOnlyList<ReShadeDedupeEntry> items)
    {
        var newestHash = items
            .OrderByDescending(item => item.ModifiedAt)
            .First()
            .Sha256;
        return items
            .Where(item => string.Equals(
                item.Sha256,
                newestHash,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.RelativePath.Count(character => character == '\\'))
            .ThenByDescending(item => item.ModifiedAt)
            .ThenBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static string? ReadIniValue(
        string path,
        string section,
        string key)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var currentSection = string.Empty;
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#"))
            {
                continue;
            }

            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                currentSection = line[1..^1].Trim();
                continue;
            }

            if (!string.Equals(
                    currentSection,
                    section,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var index = line.IndexOf('=');
            if (index <= 0)
            {
                continue;
            }

            var name = line[..index].Trim();
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return line[(index + 1)..].Trim();
            }
        }

        return null;
    }

    private static bool FileHashesEqual(string first, string second) =>
        string.Equals(
            BackupService.HashAsync(first, CancellationToken.None)
                .GetAwaiter()
                .GetResult(),
            BackupService.HashAsync(second, CancellationToken.None)
                .GetAwaiter()
                .GetResult(),
            StringComparison.OrdinalIgnoreCase);

    private static string Sanitize(string value) =>
        string.Concat(value.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ||
            character is '\\' or '/'
                ? '_'
                : character));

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
