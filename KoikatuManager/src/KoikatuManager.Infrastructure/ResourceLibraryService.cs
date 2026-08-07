using System.Security.Cryptography;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class ResourceLibraryService(IGameInstanceService instances) : IResourceLibraryService
{
    private const int MaximumDuplicateCandidates = 32;

    public Task<IReadOnlyList<ResourceFolderDescriptor>> GetFoldersAsync(
        GameInstanceId instance,
        ManagedResourceKind kind,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => BuildFolderTree(instance, kind, cancellationToken),
            cancellationToken);

    public Task<ManagedResourcePage> QueryAsync(
        ManagedResourceQuery query,
        CancellationToken cancellationToken) =>
        Task.Run(() => Query(query, cancellationToken), cancellationToken);

    public async Task<ResourceHashAnalysis> AnalyzeAsync(
        ManagedResourceEntry entry,
        CancellationToken cancellationToken)
    {
        EnsureEntryPath(entry);
        var selectedHash = await HashAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
        var all = EnumerateEntries(entry.Instance, entry.Kind, null, true, cancellationToken);
        var candidates = all
            .Where(candidate =>
                candidate.SizeBytes == entry.SizeBytes &&
                !candidate.FullPath.Equals(entry.FullPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var duplicates = new List<string>();
        foreach (var candidate in candidates.Take(MaximumDuplicateCandidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = await HashAsync(candidate.FullPath, cancellationToken).ConfigureAwait(false);
            if (hash.Equals(selectedHash, StringComparison.OrdinalIgnoreCase))
            {
                duplicates.Add(candidate.FullPath);
            }
        }

        return new ResourceHashAnalysis(
            entry.FullPath,
            selectedHash,
            duplicates,
            candidates.Length,
            candidates.Length > MaximumDuplicateCandidates);
    }

    public OperationPlan BuildCreateFolderPlan(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string parentRelativePath,
        string folderName)
    {
        ValidateLeafName(folderName, nameof(folderName));
        var root = GetRoot(instance, kind);
        var parent = ResolveRelativeFolder(root, parentRelativePath);
        var destination = Path.Combine(parent, folderName.Trim());
        return new OperationPlan(
            $"library-create-folder-{Guid.NewGuid():N}",
            instance,
            "resource-library",
            $"新建文件夹：{folderName.Trim()}",
            RiskLevel.Low,
            true,
            false,
            true,
            new[]
            {
                new OperationStep(
                    "create-folder",
                    OperationKind.CreateDirectory,
                    destination,
                    null,
                    $"已新建 {destination}",
                    AllowUserData: true)
            });
    }

    public OperationPlan BuildRenamePlan(
        ManagedResourceEntry entry,
        string newFileName)
    {
        EnsureEntryPath(entry);
        ValidateLeafName(newFileName, nameof(newFileName));
        var extension = Path.GetExtension(entry.FullPath);
        var requestedExtension = Path.GetExtension(newFileName);
        var finalName = string.IsNullOrWhiteSpace(requestedExtension)
            ? newFileName.Trim() + extension
            : newFileName.Trim();
        if (!Path.GetExtension(finalName).Equals(extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"资源扩展名必须保持为 {extension}。");
        }

        var destination = Path.Combine(Path.GetDirectoryName(entry.FullPath)!, finalName);
        return BuildMoveFilePlan(
            entry.Instance,
            $"重命名：{entry.Name}",
            new[] { (entry.FullPath, destination, $"已重命名为 {finalName}") },
            requiresGameStopped: true);
    }

    public OperationPlan BuildRenameFolderPlan(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string relativePath,
        string newFolderName)
    {
        ValidateLeafName(newFolderName, nameof(newFolderName));
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException("资源根目录不能重命名。");
        }

        var root = GetRoot(instance, kind);
        var source = ResolveRelativeFolder(root, relativePath);
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException(source);
        }

        var destination = Path.Combine(
            Path.GetDirectoryName(source)!,
            newFolderName.Trim());
        return new OperationPlan(
            $"library-rename-folder-{Guid.NewGuid():N}",
            instance,
            "resource-library",
            $"重命名文件夹：{Path.GetFileName(source)}",
            RiskLevel.Medium,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "rename-folder",
                    OperationKind.MoveDirectory,
                    source,
                    destination,
                    $"已重命名为 {newFolderName.Trim()}",
                    AllowUserData: true)
            });
    }

    public OperationPlan BuildMovePlan(
        IReadOnlyList<ManagedResourceEntry> entries,
        string destinationRelativeFolder)
    {
        var validated = ValidateBatch(entries);
        var root = GetRoot(validated.Instance, validated.Kind);
        var destinationFolder = ResolveRelativeFolder(root, destinationRelativeFolder);
        var moves = entries
            .Select(entry =>
            {
                var destination = Path.Combine(destinationFolder, Path.GetFileName(entry.FullPath));
                return (entry.FullPath, destination, $"已移动 {entry.Name}");
            })
            .ToArray();
        return BuildMoveFilePlan(
            validated.Instance,
            $"移动 {entries.Count} 个资源",
            moves,
            requiresGameStopped: true);
    }

    public OperationPlan BuildCopyToInstancePlan(
        IReadOnlyList<ManagedResourceEntry> entries,
        GameInstanceId destinationInstance,
        string destinationRelativeFolder)
    {
        var validated = ValidateBatch(entries);
        if (destinationInstance == validated.Instance)
        {
            throw new InvalidOperationException("跨实例复制的目标必须是另一套游戏实例。");
        }

        var destinationRoot = GetRoot(destinationInstance, validated.Kind);
        var destinationFolder = ResolveRelativeFolder(destinationRoot, destinationRelativeFolder);
        var steps = entries.Select((entry, index) =>
            new OperationStep(
                $"copy-{index + 1}",
                OperationKind.CopyFile,
                entry.FullPath,
                Path.Combine(destinationFolder, Path.GetFileName(entry.FullPath)),
                $"已复制 {entry.Name} 到 {destinationInstance}",
                AllowUserData: true,
                DestinationInstance: destinationInstance)).ToArray();
        return new OperationPlan(
            $"library-cross-copy-{Guid.NewGuid():N}",
            validated.Instance,
            "resource-library",
            $"复制 {entries.Count} 个资源到 {destinationInstance}",
            RiskLevel.Medium,
            true,
            false,
            true,
            steps);
    }

    public OperationPlan BuildQuarantinePlan(IReadOnlyList<ManagedResourceEntry> entries)
    {
        var validated = ValidateBatch(entries);
        var sourceRoot = GetRoot(validated.Instance, validated.Kind);
        var batchRoot = Path.Combine(
            ManagerPaths.GetQuarantineRoot(validated.Instance),
            "Resources",
            validated.Kind.ToString(),
            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        var steps = entries.Select((entry, index) =>
        {
            var relative = Path.GetRelativePath(sourceRoot, entry.FullPath);
            return new OperationStep(
                $"quarantine-{index + 1}",
                OperationKind.MoveToQuarantine,
                entry.FullPath,
                Path.Combine(batchRoot, relative),
                $"已隔离 {entry.Name}",
                AllowUserData: true);
        }).ToArray();
        return new OperationPlan(
            $"library-quarantine-{Guid.NewGuid():N}",
            validated.Instance,
            "resource-library",
            $"隔离 {entries.Count} 个资源",
            RiskLevel.High,
            true,
            true,
            true,
            steps);
    }

    private IReadOnlyList<ResourceFolderDescriptor> BuildFolderTree(
        GameInstanceId instance,
        ManagedResourceKind kind,
        CancellationToken cancellationToken)
    {
        var root = GetRoot(instance, kind);
        if (!Directory.Exists(root))
        {
            return Array.Empty<ResourceFolderDescriptor>();
        }

        return new[] { BuildFolder(instance, kind, root, root, cancellationToken) };
    }

    private ResourceFolderDescriptor BuildFolder(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string root,
        string current,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var children = new List<ResourceFolderDescriptor>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(current)
                         .OrderBy(path => Path.GetFileName(path), StringComparer.CurrentCultureIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                children.Add(BuildFolder(instance, kind, root, directory, cancellationToken));
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Keep the accessible part of the tree.
        }

        var directCount = 0;
        try
        {
            directCount = Directory.EnumerateFiles(current, "*.png").Count();
        }
        catch (UnauthorizedAccessException)
        {
            // Keep the folder visible even if direct file enumeration is denied.
        }

        var relative = Path.GetRelativePath(root, current);
        if (relative == ".")
        {
            relative = string.Empty;
        }

        return new ResourceFolderDescriptor(
            instance,
            kind,
            current.Equals(root, StringComparison.OrdinalIgnoreCase)
                ? GetKindLabel(kind)
                : Path.GetFileName(current),
            current,
            relative,
            directCount,
            children);
    }

    private ManagedResourcePage Query(
        ManagedResourceQuery query,
        CancellationToken cancellationToken)
    {
        if (query.Offset < 0 || query.Limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "分页范围无效。");
        }

        var items = EnumerateEntries(
                query.Instance,
                query.Kind,
                query.RelativeFolder,
                query.IncludeSubfolders,
                cancellationToken)
            .Where(entry =>
                string.IsNullOrWhiteSpace(query.SearchText) ||
                entry.Name.Contains(query.SearchText.Trim(), StringComparison.OrdinalIgnoreCase) ||
                entry.RelativePath.Contains(query.SearchText.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.ModifiedAt)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var page = items.Skip(query.Offset).Take(query.Limit).ToArray();
        return new ManagedResourcePage(
            page,
            query.Offset,
            items.Length,
            query.Offset + page.Length < items.Length);
    }

    private IReadOnlyList<ManagedResourceEntry> EnumerateEntries(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string? relativeFolder,
        bool recursive,
        CancellationToken cancellationToken)
    {
        var root = GetRoot(instance, kind);
        var folder = ResolveRelativeFolder(root, relativeFolder ?? string.Empty);
        if (!Directory.Exists(folder))
        {
            return Array.Empty<ManagedResourceEntry>();
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var entries = new List<ManagedResourceEntry>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*.png", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileInfo(path);
                    var relative = Path.GetRelativePath(root, file.FullName);
                    entries.Add(new ManagedResourceEntry(
                        $"{instance}:{kind}:{relative}",
                        instance,
                        kind,
                        Path.GetFileNameWithoutExtension(file.Name),
                        file.FullName,
                        relative,
                        Path.GetDirectoryName(relative) ?? string.Empty,
                        file.Length,
                        new DateTimeOffset(file.LastWriteTime)));
                }
                catch (IOException)
                {
                    // The game may be replacing a card while it is enumerated.
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Return the accessible subset.
        }

        return entries;
    }

    private OperationPlan BuildMoveFilePlan(
        GameInstanceId instance,
        string title,
        IReadOnlyList<(string Source, string Destination, string Description)> moves,
        bool requiresGameStopped)
    {
        var steps = moves.Select((move, index) =>
            new OperationStep(
                $"move-{index + 1}",
                OperationKind.MoveFile,
                move.Source,
                move.Destination,
                move.Description,
                AllowUserData: true)).ToArray();
        return new OperationPlan(
            $"library-move-{Guid.NewGuid():N}",
            instance,
            "resource-library",
            title,
            RiskLevel.Medium,
            true,
            requiresGameStopped,
            true,
            steps);
    }

    private (GameInstanceId Instance, ManagedResourceKind Kind) ValidateBatch(
        IReadOnlyList<ManagedResourceEntry> entries)
    {
        if (entries.Count == 0)
        {
            throw new InvalidOperationException("请至少选择一个资源。");
        }

        var first = entries[0];
        foreach (var entry in entries)
        {
            EnsureEntryPath(entry);
            if (entry.Instance != first.Instance || entry.Kind != first.Kind)
            {
                throw new InvalidOperationException("批量操作只能包含同一实例、同一类型的资源。");
            }
        }

        return (first.Instance, first.Kind);
    }

    private void EnsureEntryPath(ManagedResourceEntry entry)
    {
        var root = GetRoot(entry.Instance, entry.Kind);
        var fullPath = Path.GetFullPath(entry.FullPath);
        if (!IsWithin(fullPath, root) ||
            !Path.GetExtension(fullPath).Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullPath))
        {
            throw new InvalidOperationException("资源路径不属于所选实例或文件已经不存在。");
        }
    }

    private string GetRoot(GameInstanceId instance, ManagedResourceKind kind)
    {
        var descriptor = instances.Get(instance);
        var paths = descriptor.ContentPaths ??
                    InstanceContentPaths.CreateDefault(
                        descriptor.RootPath,
                        descriptor.BepInExPath,
                        descriptor.ModRoots);
        return kind switch
        {
            ManagedResourceKind.FemaleCharacter => paths.FemaleCharacters,
            ManagedResourceKind.MaleCharacter => paths.MaleCharacters,
            ManagedResourceKind.StudioScene => paths.StudioScenes,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static string ResolveRelativeFolder(string root, string relative)
    {
        if (Path.IsPathRooted(relative))
        {
            throw new InvalidOperationException("文件夹必须使用资源根目录下的相对路径。");
        }

        var fullRoot = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!IsWithin(candidate, fullRoot))
        {
            throw new InvalidOperationException("文件夹路径越过了资源根目录边界。");
        }

        return candidate;
    }

    private static void ValidateLeafName(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value is "." or ".." ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            value.Contains(Path.DirectorySeparatorChar) ||
            value.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("名称为空或包含 Windows 不允许的字符。", parameterName);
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

    private static string GetKindLabel(ManagedResourceKind kind) => kind switch
    {
        ManagedResourceKind.FemaleCharacter => "女性角色",
        ManagedResourceKind.MaleCharacter => "男性角色",
        ManagedResourceKind.StudioScene => "Studio 场景",
        _ => kind.ToString()
    };

    private static async Task<string> HashAsync(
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
}
