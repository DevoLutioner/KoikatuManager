using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed partial class ModIndexService(
    IGameInstanceService instances,
    IEventBus events) : IModIndexService
{
    private const int IndexSchemaVersion = 1;
    private const int SceneTailLimitBytes = 64 * 1024 * 1024;
    private const int CharacterCardTailLimitBytes = 512 * 1024;
    private static readonly IReadOnlySet<string> XmpNamespaceTokens =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com.adobe.xmp",
            "www.w3.org",
            "purl.org",
            "ns.adobe.com",
            "adobe:ns:meta",
            "xmp.iid",
            "xmp.did",
            "vnd.adobe.photoshop",
            "xmpmeta",
            "xap"
        };
    private static readonly IReadOnlySet<string> GenericMaterialTokens =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cloth", "cloth_a", "cloth_b", "cloth1", "cloth2",
            "body", "body1", "body2", "body_T", "bodytights",
            "hair", "hair2", "hairpin", "tail", "sleeve",
            "sleeve1", "sleeve2", "gloves", "shoes", "pants",
            "panst", "panst_bt", "socks", "alpha", "spike",
            "acc", "acc1", "acc2", "acc3", "tights", "face",
            "tongue", "eyeline", "eyebrow", "hitomi", "mayuge",
            "tooth", "namida", "canine", "m_thsocks01",
            "leg", "cloth_m", "hair", "hairpin"
        };
    private static readonly IReadOnlyList<string> BaseItemPrefixes =
        new[]
        {
            "cf_m_", "cf_O_", "cf_j_", "cf_s_", "cf_n_",
            "p_cf_", "a_n_", "ca_slot", "base_hair", "Base_Hair_",
            "n_eyebase", "N_", "ct_head", "o_tang", "o_bra_",
            "o_shoes_", "o_gloves_", "o_panst_", "o_cf_", "n_move"
        };
    private readonly object _gate = new();
    private readonly Dictionary<GameInstanceId, ModIndexSnapshot> _latest = new();

    public async Task<ModIndexSnapshot> ScanAsync(
        GameInstanceId instance,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var descriptor = instances.Get(instance);
        var paths = descriptor.ModRoots
            .Where(Directory.Exists)
            .SelectMany(root => EnumerateFilesSafe(root, "*.zipmod"))
            .Concat(EnumerateFilesSafe(
                descriptor.ContentPaths?.Plugins ??
                Path.Combine(descriptor.BepInExPath, "plugins"),
                "*.dll"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var packages = new ConcurrentBag<ModPackageDescriptor>();
        var processed = 0;
        await Parallel.ForEachAsync(
            paths,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 8))
            },
            (path, token) =>
            {
                token.ThrowIfCancellationRequested();
                packages.Add(Path.GetExtension(path).Equals(
                        ".zipmod",
                        StringComparison.OrdinalIgnoreCase)
                    ? ReadZipmod(instance, path)
                    : ReadPlugin(instance, path));
                var current = Interlocked.Increment(ref processed);
                if (current == paths.Length || current % 50 == 0)
                {
                    var percent = paths.Length == 0 ? 100 : current * 100 / paths.Length;
                    progress?.Report(new ScanProgressEvent(
                        instance,
                        $"正在索引 MOD：{current:N0}/{paths.Length:N0}",
                        percent));
                }

                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        var ordered = packages
            .OrderBy(package => package.Kind)
            .ThenBy(package => package.Name ?? package.FileName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var conflicts = ordered
            .Where(package => !string.IsNullOrWhiteSpace(package.Guid))
            .GroupBy(package => package.Guid!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => new ModConflictDescriptor(
                group.Key,
                group.OrderByDescending(package => ParseVersion(package.Version)).ToArray(),
                $"GUID {group.Key} 同时存在 {group.Count()} 个包；建议保留最新且来源明确的版本。"))
            .ToArray();
        var snapshot = new ModIndexSnapshot(
            IndexSchemaVersion,
            instance,
            DateTimeOffset.Now,
            ordered,
            conflicts,
            ordered.Count(package => package.IsCorrupt));
        lock (_gate)
        {
            _latest[instance] = snapshot;
        }

        await SaveSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await events.PublishAsync(new ModIndexChangedEvent(instance, snapshot)).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<ModIndexSnapshot?> GetLatestAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_latest.TryGetValue(instance, out var snapshot))
            {
                return snapshot;
            }
        }

        var path = GetIndexPath(instance);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var options = CreateJsonOptions();
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var snapshot = await JsonSerializer.DeserializeAsync<ModIndexSnapshot>(
                    stream,
                    options,
                    cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not null)
            {
                lock (_gate)
                {
                    _latest[instance] = snapshot;
                }
            }

            return snapshot;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<SceneDependencyAnalysis> AnalyzeSceneAsync(
        GameInstanceId instance,
        string scenePath,
        CancellationToken cancellationToken)
    {
        var instanceDescriptor = instances.Get(instance);
        if (!Path.GetExtension(scenePath).Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(scenePath))
        {
            throw new InvalidOperationException(
                "场景卡不是有效的 PNG 文件或已经不存在。");
        }

        var current = await GetLatestAsync(instance, cancellationToken).ConfigureAwait(false) ??
                      await ScanAsync(instance, null, cancellationToken).ConfigureAwait(false);
        var otherDescriptor = instances.GetAlternative(instance);
        ModIndexSnapshot? other = null;
        if (otherDescriptor is not null)
        {
            other = await GetLatestAsync(otherDescriptor.Id, cancellationToken)
                        .ConfigureAwait(false) ??
                    await ScanAsync(otherDescriptor.Id, null, cancellationToken)
                        .ConfigureAwait(false);
        }

        var tokens = await ExtractPrintableTokensAsync(scenePath, cancellationToken)
            .ConfigureAwait(false);
        var logGuids = ExtractMissingGuids(ReadRecentLogs(instances.Get(instance)));
        var currentByGuid = current.Packages
            .Where(package => !string.IsNullOrWhiteSpace(package.Guid))
            .GroupBy(package => package.Guid!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var otherByGuid = (other?.Packages ?? Array.Empty<ModPackageDescriptor>())
            .Where(package => !string.IsNullOrWhiteSpace(package.Guid))
            .GroupBy(package => package.Guid!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        var candidateGuids = new HashSet<string>(logGuids, StringComparer.OrdinalIgnoreCase);
        foreach (var token in tokens)
        {
            if (currentByGuid.ContainsKey(token) || otherByGuid.ContainsKey(token))
            {
                candidateGuids.Add(token);
            }
        }

        var dependencies = new List<SceneDependencyDescriptor>();
        foreach (var guid in candidateGuids.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            var fromLog = logGuids.Contains(guid);
            if (currentByGuid.TryGetValue(guid, out var installed))
            {
                var conflict = installed.Length > 1;
                dependencies.Add(new SceneDependencyDescriptor(
                    guid,
                    conflict ? DependencyState.Conflict : DependencyState.Installed,
                    installed[0].Path,
                    null,
                    fromLog ? "运行日志曾报告此 GUID；本地索引当前已找到。" : "场景数据与本地 manifest 匹配。",
                    conflict ? "隔离重复版本并重新加载场景" : "无需处理"));
            }
            else if (otherByGuid.TryGetValue(guid, out var available))
            {
                dependencies.Add(new SceneDependencyDescriptor(
                    guid,
                    DependencyState.AvailableInOtherInstance,
                    null,
                    available[0].Path,
                    fromLog ? "运行日志报告缺失；另一实例存在同 GUID。" : "场景数据引用；另一实例存在同 GUID。",
                    $"从 {otherDescriptor?.DisplayName ?? "其他实例"} 复制到当前实例"));
            }
            else
            {
                dependencies.Add(new SceneDependencyDescriptor(
                    guid,
                    DependencyState.Missing,
                    null,
                    null,
                    fromLog ? "Sideloader/BepInEx 运行日志报告缺失。" : "场景扩展数据包含该标识。",
                    "在白名单来源和 KKManager 中搜索"));
            }
        }

        return new SceneDependencyAnalysis(
            instance,
            Path.GetFullPath(scenePath),
            DateTimeOffset.Now,
            dependencies,
            tokens.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).Take(500).ToArray(),
            logGuids.Count > 0);
    }

    public async Task<CharacterCardDependencyAnalysis> AnalyzeCharacterCardAsync(
        GameInstanceId instance,
        ManagedResourceKind kind,
        string cardPath,
        CancellationToken cancellationToken)
    {
        var instanceDescriptor = instances.Get(instance);
        if (!Path.GetExtension(cardPath).Equals(
                ".png",
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(cardPath))
        {
            throw new InvalidOperationException(
                "人物卡不是有效的 PNG 文件或已经不存在。");
        }

        var fullCardPath = Path.GetFullPath(cardPath);
        var current = await GetLatestAsync(instance, cancellationToken)
                          .ConfigureAwait(false) ??
                      await ScanAsync(instance, null, cancellationToken)
                          .ConfigureAwait(false);
        var otherDescriptor = instances.GetAlternative(instance);
        ModIndexSnapshot? other = null;
        if (otherDescriptor is not null)
        {
            other = await GetLatestAsync(otherDescriptor.Id, cancellationToken)
                        .ConfigureAwait(false) ??
                    await ScanAsync(otherDescriptor.Id, null, cancellationToken)
                        .ConfigureAwait(false);
        }

        var tokens = await ExtractCardTokensAsync(
                fullCardPath,
                cancellationToken)
            .ConfigureAwait(false);
        var logGuids = ExtractMissingGuids(ReadRecentLogs(instanceDescriptor));
        var currentByGuid = current.Packages
            .Where(package => !string.IsNullOrWhiteSpace(package.Guid))
            .GroupBy(package => package.Guid!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var currentWords = BuildWordIndex(current);
        var otherByGuid = (other?.Packages ?? Array.Empty<ModPackageDescriptor>())
            .Where(package => !string.IsNullOrWhiteSpace(package.Guid))
            .GroupBy(package => package.Guid!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var otherWords = other is null
            ? new Dictionary<string, ModPackageDescriptor>(
                StringComparer.OrdinalIgnoreCase)
            : BuildWordIndex(other);

        var candidateGuids = new SortedSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var guid in logGuids)
        {
            candidateGuids.Add(guid);
        }
        foreach (var token in tokens)
        {
            candidateGuids.Add(token);
        }

        var dependencies = new List<CharacterCardDependencyDescriptor>();
        foreach (var guid in candidateGuids)
        {
            var likelyBase = LooksLikeBaseGameToken(guid);
            if (currentByGuid.TryGetValue(guid, out var installed))
            {
                var conflict = installed.Length > 1;
                dependencies.Add(new CharacterCardDependencyDescriptor(
                    guid,
                    conflict ? DependencyState.Conflict : DependencyState.Installed,
                    likelyBase,
                    installed[0].Path,
                    null,
                    "卡片引用了该标识；本地 MOD 索引当前已找到。",
                    conflict ? "隔离重复版本并重新加载人物卡" : "无需处理"));
            }
            else if (otherByGuid.TryGetValue(guid, out var available))
            {
                dependencies.Add(new CharacterCardDependencyDescriptor(
                    guid,
                    DependencyState.AvailableInOtherInstance,
                    likelyBase,
                    null,
                    available[0].Path,
                    "卡片引用了该标识；另一实例存在同 GUID。",
                    $"从 {otherDescriptor?.DisplayName ?? "其他实例"} 复制到当前实例"));
            }
            else if (!LooksLikePluginGuid(guid) &&
                     FindFamilyPackage(guid, currentWords) is { } familyCurrent)
            {
                dependencies.Add(new CharacterCardDependencyDescriptor(
                    guid,
                    DependencyState.Installed,
                    likelyBase,
                    familyCurrent.Path,
                    null,
                    $"部件名 {guid} 与本地 MOD 包“{familyCurrent.Name}”的名称/清单前缀匹配。",
                    "无需处理"));
            }
            else if (!LooksLikePluginGuid(guid) &&
                     FindFamilyPackage(guid, otherWords) is { } familyOther)
            {
                dependencies.Add(new CharacterCardDependencyDescriptor(
                    guid,
                    DependencyState.AvailableInOtherInstance,
                    likelyBase,
                    null,
                    familyOther.Path,
                    $"部件名 {guid} 与另一实例的“{familyOther.Name}”名称/清单前缀匹配。",
                    $"从 {otherDescriptor?.DisplayName ?? "其他实例"} 复制到当前实例"));
            }
            else
            {
                dependencies.Add(new CharacterCardDependencyDescriptor(
                    guid,
                    DependencyState.Missing,
                    likelyBase,
                    null,
                    null,
                    logGuids.Contains(guid)
                        ? "Sideloader/BepInEx 运行日志报告缺失。"
                        : "卡片直接引用了该部件或插件标识；本地 MOD 索引未找到对应包（基础游戏部件可能同样列出）。",
                    "在白名单来源和 KKManager 中搜索"));
            }
        }

        return new CharacterCardDependencyAnalysis(
            instance,
            kind,
            fullCardPath,
            DateTimeOffset.Now,
            dependencies,
            tokens.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .Take(1000)
                .ToArray(),
            logGuids.Count > 0);
    }

    public OperationPlan BuildCopyDependencyPlan(
        GameInstanceId destinationInstance,
        SceneDependencyDescriptor dependency)
    {
        if (dependency.State != DependencyState.AvailableInOtherInstance ||
            string.IsNullOrWhiteSpace(dependency.OtherInstancePath) ||
            !File.Exists(dependency.OtherInstancePath))
        {
            throw new InvalidOperationException("该依赖没有可复制的另一实例来源。");
        }

        var sourceInstance = instances.GetAll()
            .FirstOrDefault(item =>
                item.Id != destinationInstance &&
                instances.IsPathAllowed(item.Id, dependency.OtherInstancePath))
            ?.Id ?? throw new InvalidOperationException(
                "无法确定缺失依赖的来源实例；请重新分析场景依赖。");
        var destinationRoot = instances.Get(destinationInstance).ModRoots.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            throw new DirectoryNotFoundException("目标实例没有可用的 MOD 根目录。");
        }

        var destinationFolder = Path.Combine(destinationRoot, "KoikatuManager Imported");
        var destination = Path.Combine(
            destinationFolder,
            Path.GetFileName(dependency.OtherInstancePath));
        return new OperationPlan(
            $"dependency-copy-{Guid.NewGuid():N}",
            sourceInstance,
            "mod-dependency",
            $"复制缺失依赖：{dependency.Guid}",
            RiskLevel.Medium,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "copy-dependency",
                    OperationKind.CopyFile,
                    dependency.OtherInstancePath,
                    destination,
                    $"已复制 {dependency.Guid} 到 {destinationInstance}",
                    DestinationInstance: destinationInstance)
            });
    }

    public OperationPlan BuildQuarantineConflictPlan(
        GameInstanceId instance,
        ModPackageDescriptor package)
    {
        if (package.Instance != instance ||
            !File.Exists(package.Path) ||
            !instances.IsPathAllowed(instance, package.Path))
        {
            throw new InvalidOperationException("冲突包不属于所选实例。");
        }

        var destination = Path.Combine(
            ManagerPaths.GetQuarantineRoot(instance),
            "Mods",
            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"),
            package.FileName);
        return new OperationPlan(
            $"mod-conflict-quarantine-{Guid.NewGuid():N}",
            instance,
            "mod-dependency",
            $"隔离冲突 MOD：{package.FileName}",
            RiskLevel.High,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "quarantine-conflict",
                    OperationKind.MoveToQuarantine,
                    package.Path,
                    destination,
                    $"已隔离 {package.FileName}")
            });
    }

    private static ModPackageDescriptor ReadZipmod(GameInstanceId instance, string path)
    {
        var file = new FileInfo(path);
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var manifestEntry = archive.Entries.FirstOrDefault(entry =>
                entry.FullName.EndsWith("manifest.xml", StringComparison.OrdinalIgnoreCase));
            if (manifestEntry is null)
            {
                return CreatePackage(
                    instance,
                    ModPackageKind.Zipmod,
                    file,
                    null,
                    null,
                    null,
                    null,
                    null,
                    true,
                    "压缩包中没有 manifest.xml。");
            }

            using var stream = manifestEntry.Open();
            var document = XDocument.Load(stream, LoadOptions.None);
            string? Value(string name) => document
                .Descendants()
                .FirstOrDefault(element =>
                    element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?.Value.Trim();
            var guid = Value("guid");
            return CreatePackage(
                instance,
                ModPackageKind.Zipmod,
                file,
                guid,
                Value("name"),
                Value("version"),
                Value("author"),
                Value("website"),
                string.IsNullOrWhiteSpace(guid),
                string.IsNullOrWhiteSpace(guid) ? "manifest.xml 缺少 GUID。" : null);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException or
                System.Xml.XmlException)
        {
            return CreatePackage(
                instance,
                ModPackageKind.Zipmod,
                file,
                null,
                null,
                null,
                null,
                null,
                true,
                exception.Message);
        }
    }

    private static ModPackageDescriptor ReadPlugin(GameInstanceId instance, string path)
    {
        var file = new FileInfo(path);
        var versionInfo = FileVersionInfo.GetVersionInfo(path);
        var pluginMetadata = TryReadBepInPluginMetadata(path);
        var version = pluginMetadata?.Version ?? versionInfo.FileVersion;
        var name = pluginMetadata?.Name ?? versionInfo.ProductName;
        return CreatePackage(
            instance,
            ModPackageKind.Plugin,
            file,
            pluginMetadata?.Guid,
            string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file.Name) : name,
            version,
            versionInfo.CompanyName,
            null,
            false,
            null);
    }

    private static BepInPluginMetadata? TryReadBepInPluginMetadata(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!peReader.HasMetadata)
            {
                return null;
            }

            var reader = peReader.GetMetadataReader();
            var provider = new AttributeTypeProvider();
            foreach (var handle in reader.CustomAttributes)
            {
                var attribute = reader.GetCustomAttribute(handle);
                var attributeName = GetAttributeTypeName(reader, attribute.Constructor);
                if (!attributeName.Equals("BepInPlugin", StringComparison.OrdinalIgnoreCase) &&
                    !attributeName.Equals(
                        "BepInPluginAttribute",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = attribute.DecodeValue(provider);
                if (value.FixedArguments.Length < 3)
                {
                    continue;
                }

                var guid = value.FixedArguments[0].Value as string;
                var name = value.FixedArguments[1].Value as string;
                var version = value.FixedArguments[2].Value as string;
                if (!string.IsNullOrWhiteSpace(guid))
                {
                    return new BepInPluginMetadata(guid, name, version);
                }
            }
        }
        catch (Exception exception) when (
            exception is BadImageFormatException or IOException or InvalidOperationException)
        {
            // Native DLLs and malformed metadata remain indexed by file information.
        }

        return null;
    }

    private static string GetAttributeTypeName(
        MetadataReader reader,
        EntityHandle constructor)
    {
        EntityHandle typeHandle;
        if (constructor.Kind == HandleKind.MemberReference)
        {
            typeHandle = reader.GetMemberReference(
                (MemberReferenceHandle)constructor).Parent;
        }
        else if (constructor.Kind == HandleKind.MethodDefinition)
        {
            typeHandle = reader.GetMethodDefinition(
                (MethodDefinitionHandle)constructor).GetDeclaringType();
        }
        else
        {
            return string.Empty;
        }

        return typeHandle.Kind switch
        {
            HandleKind.TypeReference => reader.GetString(
                reader.GetTypeReference((TypeReferenceHandle)typeHandle).Name),
            HandleKind.TypeDefinition => reader.GetString(
                reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle).Name),
            _ => string.Empty
        };
    }

    private static ModPackageDescriptor CreatePackage(
        GameInstanceId instance,
        ModPackageKind kind,
        FileInfo file,
        string? guid,
        string? name,
        string? version,
        string? author,
        string? website,
        bool corrupt,
        string? error) =>
        new(
            $"{instance}:{kind}:{file.FullName}",
            instance,
            kind,
            file.FullName,
            file.Name,
            guid,
            name,
            version,
            author,
            website,
            file.Exists ? file.Length : 0,
            file.Exists ? new DateTimeOffset(file.LastWriteTime) : DateTimeOffset.MinValue,
            corrupt,
            error);

    private static IEnumerable<string> EnumerateFilesSafe(string root, string pattern)
    {
        if (!Directory.Exists(root))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory.EnumerateFiles(
                    root,
                    pattern,
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    })
                .ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
    }

    private static async Task<HashSet<string>> ExtractPrintableTokensAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > SceneTailLimitBytes)
        {
            stream.Seek(-SceneTailLimitBytes, SeekOrigin.End);
        }

        var buffer = new byte[1024 * 1024];
        var printable = new StringBuilder(256);
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            for (var index = 0; index < read; index++)
            {
                var value = buffer[index];
                if (value is >= 0x20 and <= 0x7E)
                {
                    if (printable.Length < 512)
                    {
                        printable.Append((char)value);
                    }
                }
                else
                {
                    AddTokens(printable, tokens);
                    printable.Clear();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        AddTokens(printable, tokens);
        return tokens;
    }

    private static void AddTokens(StringBuilder printable, ISet<string> destination)
    {
        if (printable.Length is < 4 or > 512)
        {
            return;
        }

        foreach (Match match in GuidLikeTokenRegex().Matches(printable.ToString()))
        {
            var value = match.Value.Trim('.', '-', '_');
            if (value.Length is >= 5 and <= 128 &&
                value.Any(char.IsLetter) &&
                !value.All(char.IsDigit))
            {
                destination.Add(value);
            }
        }
    }

    private static async Task<HashSet<string>> ExtractCardTokensAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var tailLength = (int)Math.Min(
            stream.Length,
            CharacterCardTailLimitBytes);
        if (tailLength <= 0)
        {
            return result;
        }

        stream.Seek(-tailLength, SeekOrigin.End);
        var buffer = new byte[tailLength];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(
                    buffer.AsMemory(read, buffer.Length - read),
                    cancellationToken)
                .ConfigureAwait(false);
            if (count <= 0)
            {
                break;
            }

            read += count;
        }

        var text = Encoding.ASCII.GetString(buffer, 0, read);
        foreach (Match match in RendererNameTokenRegex().Matches(text))
        {
            var token = NormalizeToken(match.Groups["token"].Value);
            if (token.Length >= 3)
            {
                result.Add(token);
            }
        }
        foreach (Match match in MaterialNameTokenRegex().Matches(text))
        {
            var token = NormalizeToken(match.Groups["token"].Value);
            if (token.Length >= 3)
            {
                result.Add(token);
            }
        }
        foreach (Match match in GuidLikeTokenRegex().Matches(text))
        {
            var token = NormalizeToken(match.Value);
            if (LooksLikePluginGuid(token))
            {
                result.Add(token);
            }
        }

        return result;
    }

    private static string NormalizeToken(string value) =>
        value.Trim('.', '-', '_');

    private static bool LooksLikePluginGuid(string token)
    {
        if (token.Length is < 8 or > 128 ||
            !token.Contains('.') ||
            !token.Any(character =>
                character is 'a' or 'e' or 'i' or 'o' or 'u' or
                    'A' or 'E' or 'I' or 'O' or 'U') ||
            XmpNamespaceTokens.Contains(token))
        {
            return false;
        }

        var segments = token.Split('.');
        if (segments.Length < 2 ||
            segments.Any(segment =>
                segment.Length == 0 || !segment.Any(char.IsLetter)))
        {
            return false;
        }

        return !segments.All(segment =>
            segment.Any(char.IsDigit));
    }

    private static IReadOnlyDictionary<string, ModPackageDescriptor>
        BuildWordIndex(ModIndexSnapshot snapshot)
    {
        var result = new Dictionary<string, ModPackageDescriptor>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var package in snapshot.Packages)
        {
            foreach (var source in new[]
                     {
                         package.Guid,
                         package.Name,
                         package.FileName
                     })
            {
                if (string.IsNullOrWhiteSpace(source))
                {
                    continue;
                }

                foreach (var word in WordTokens(source))
                {
                    if (word.Length < 4 ||
                        GenericMaterialTokens.Contains(word))
                    {
                        continue;
                    }

                    result.TryAdd(word, package);
                }
            }
        }

        return result;
    }

    private static ModPackageDescriptor? FindFamilyPackage(
        string token,
        IReadOnlyDictionary<string, ModPackageDescriptor> words)
    {
        foreach (var word in WordTokens(token))
        {
            if (word.Length < 4 ||
                GenericMaterialTokens.Contains(word))
            {
                continue;
            }

            if (words.TryGetValue(word, out var package))
            {
                return package;
            }
        }

        return null;
    }

    private static IEnumerable<string> WordTokens(string value) =>
        NonWordSeparatorRegex().Split(value)
            .Where(word => word.Length > 0);

    private static bool LooksLikeBaseGameToken(string token)
    {
        if (GenericMaterialTokens.Contains(token))
        {
            return true;
        }

        return BaseItemPrefixes.Any(prefix =>
            token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> ExtractMissingGuids(string logText)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in logText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("missing", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("could not find", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (Match match in ExplicitGuidRegex().Matches(line))
            {
                var value = match.Groups["guid"].Value.Trim('.', '-', '_');
                if (value.Length >= 5)
                {
                    result.Add(value);
                }
            }
        }

        return result;
    }

    private static string ReadRecentLogs(GameInstanceDescriptor descriptor)
    {
        var builder = new StringBuilder();
        foreach (var path in descriptor.LogPaths.Where(File.Exists))
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var length = (int)Math.Min(stream.Length, 8 * 1024 * 1024);
                stream.Seek(-length, SeekOrigin.End);
                var buffer = new byte[length];
                var read = stream.Read(buffer, 0, length);
                builder.AppendLine(Encoding.UTF8.GetString(buffer, 0, read));
            }
            catch (IOException)
            {
                // Log rotation is expected while the game is running.
            }
        }

        return builder.ToString();
    }

    private async Task SaveSnapshotAsync(
        ModIndexSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var path = GetIndexPath(snapshot.Instance);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(
            temporary,
            JsonSerializer.Serialize(snapshot, CreateJsonOptions()),
            cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, true);
    }

    private static string GetIndexPath(GameInstanceId instance) =>
        Path.Combine(ManagerPaths.GetLibraryRoot(instance), "mod-index.json");

    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static Version ParseVersion(string? value) =>
        Version.TryParse(value, out var version) ? version : new Version(0, 0);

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

    private sealed record BepInPluginMetadata(
        string Guid,
        string? Name,
        string? Version);

    private sealed class AttributeTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(
            MetadataReader reader,
            TypeDefinitionHandle handle,
            byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromReference(
            MetadataReader reader,
            TypeReferenceHandle handle,
            byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) =>
            PrimitiveTypeCode.Int32;

        public bool IsSystemType(string type) => type == "System.Type";
    }

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9._-]{3,127}", RegexOptions.CultureInvariant)]
    private static partial Regex GuidLikeTokenRegex();

    [GeneratedRegex(
        @"RendererName\x3F(?<token>[A-Za-z0-9][A-Za-z0-9._-]{2,127})",
        RegexOptions.CultureInvariant)]
    private static partial Regex RendererNameTokenRegex();

    [GeneratedRegex(
        @"MaterialName\x3F(?<token>[A-Za-z0-9][A-Za-z0-9._-]{2,127})",
        RegexOptions.CultureInvariant)]
    private static partial Regex MaterialNameTokenRegex();

    [GeneratedRegex(@"[^A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonWordSeparatorRegex();

    [GeneratedRegex(
        @"(?ix)(?:guid\s*[:=]\s*|missing\s+(?:mod\s+)?|not\s+found\s*[:=]?\s*)(?<guid>[a-z0-9][a-z0-9._-]{4,127})",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitGuidRegex();
}
