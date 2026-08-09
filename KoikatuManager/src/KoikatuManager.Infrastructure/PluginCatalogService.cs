using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class PluginCatalogService(
    IGameInstanceService instances,
    IEventBus events) : IPluginCatalogService
{
    private const int SchemaVersion = 2;
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly IReadOnlyDictionary<string, CuratedPluginInfo> Curated =
        CreateCuratedCatalog();
    private static readonly IReadOnlySet<string> FoundationFileNames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "KKAPI.dll",
            "ExtensibleSaveFormat.dll",
            "Sideloader.dll",
            "KoikatuManager.Bridge.dll",
            "CodexProductionBridge.dll"
        };
    private static readonly string[] OfficialRepositoryWhitelist =
    {
        "ManlyMarco/KK-HF_Patch",
        "BepInEx/BepInEx",
        "IllusionMods/KKManager",
        "IllusionMods/BepisPlugins",
        "IllusionMods/IllusionModdingAPI",
        "IllusionMods/KK_Plugins",
        "IllusionMods/IllusionFixes",
        "IllusionMods/HSPlugins"
    };
    private static readonly IReadOnlyList<ScriptPluginDefinition> ScriptPluginDefinitions =
        new[]
        {
            new ScriptPluginDefinition(
                "script.vnge.core",
                "vngameengine.py",
                "VN Game Engine (VNGE)",
                "工作室脚本",
                "IronPython 工作室脚本框架，提供可视小说、场景工具和其他 VNGE 组件共用的运行环境。",
                true,
                Array.Empty<string>()),
            new ScriptPluginDefinition(
                "script.vnge.scenesavestate",
                "scenesavestate.py",
                "VNGE Scene Save State",
                "场景与存档",
                "保存和恢复工作室对象、角色、相机与插件状态，是 VNGE 场景工作流的核心工具。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.scenesavestatebuilder",
                "scenesavestatebuilder.py",
                "VNGE Scene Save State Builder",
                "场景与存档",
                "为 Scene Save State 提供可视化构建和编辑辅助。",
                false,
                new[] { "script.vnge.core", "script.vnge.scenesavestate" }),
            new ScriptPluginDefinition(
                "script.vnge.posesavestate",
                "posesavestate.py",
                "VNGE Pose Save State",
                "角色与姿势",
                "保存、分类和恢复工作室角色姿势。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.mmddirector",
                "mmddirector.py",
                "VNGE MMDD Director",
                "动画与导演",
                "在工作室中编排 MMD 动作、相机、音频和角色动画。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.mmddplaylist",
                "mmddplaylist.py",
                "VNGE MMDD Playlist",
                "动画与导演",
                "为 MMDD Director 提供播放列表与批量播放工作流。",
                false,
                new[] { "script.vnge.core", "script.vnge.mmddirector" }),
            new ScriptPluginDefinition(
                "script.vnge.vnanime",
                "vnanime.py",
                "VNGE VNAnime / Clip Manager",
                "动画与导演",
                "管理角色动画片段、关键帧与场景内动画数据。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.vnframe",
                "vnframe.py",
                "VNGE VNFrame",
                "工作室脚本",
                "提供 VNGE 对话框、界面皮肤、镜头和视觉小说框架能力。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.vnphysics",
                "vnphysics.py",
                "VNGE VNPhysics",
                "角色与姿势",
                "管理工作室角色和物体的物理模拟、约束与状态。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.vnrig",
                "vnrig.py",
                "VNGE VNRig",
                "角色与姿势",
                "提供角色骨骼绑定、控制和姿势辅助。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.vnscenescript",
                "vnscenescript.py",
                "VNGE VNSceneScript",
                "场景与存档",
                "在场景中执行可复用的 VNGE 剧情和自动化脚本。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.vnsound",
                "vnsound.py",
                "VNGE VNSound",
                "音频",
                "把音频播放和相关状态接入 VNGE 场景与可视小说工作流。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.vntext",
                "vntext.py",
                "VNGE VNText",
                "文本与界面",
                "在工作室场景中管理 VNGE 文本、字幕和对话内容。",
                false,
                new[] { "script.vnge.core" }),
            new ScriptPluginDefinition(
                "script.vnge.sceneplayer",
                "sceneplayer.py",
                "VNGE Scene Player",
                "场景与存档",
                "按脚本或播放列表载入并播放工作室场景。",
                false,
                new[] { "script.vnge.core" })
        };
    private static readonly Regex VngeVersionPattern = new(
        @"(?im)^\s*vnge_version\s*=\s*[""'](?<version>[^""']+)[""']",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WebUrlPattern = new(
        @"https://[^\s)>\]]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<PluginCatalogSnapshot> ScanAsync(
        GameInstanceId instance,
        bool refreshOnline,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var descriptor = instances.Get(instance);
        var pluginRoot = descriptor.ContentPaths?.Plugins ??
                         Path.Combine(descriptor.BepInExPath, "plugins");
        progress?.Report(new ScanProgressEvent(instance, "正在枚举 BepInEx DLL 与脚本插件…", 2));

        var assemblies = await Task.Run(
                () => ScanLocalAssemblies(instance, pluginRoot, progress, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        var scriptPlugins = await Task.Run(
                () => ScanScriptPlugins(
                    instance,
                    descriptor,
                    pluginRoot,
                    progress,
                    cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);

        progress?.Report(new ScanProgressEvent(
            instance,
            refreshOnline ? "正在查询固定白名单官方仓库…" : "正在读取官方资料缓存…",
            78));
        var (repositories, onlineStatus) = await LoadRepositoryInfoAsync(
                refreshOnline,
                cancellationToken)
            .ConfigureAwait(false);

        var entries = BuildEntries(instance, assemblies, scriptPlugins, repositories);
        var snapshot = new PluginCatalogSnapshot(
            SchemaVersion,
            instance,
            DateTimeOffset.Now,
            entries,
            repositories,
            assemblies.Count(item => item.ParseFailed),
            repositories.Any(item => item.IsReachable),
            onlineStatus);

        progress?.Report(new ScanProgressEvent(instance, "正在保存插件清单快照…", 94));
        await SaveSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await events.PublishAsync(new PluginCatalogChangedEvent(instance, snapshot))
            .ConfigureAwait(false);
        progress?.Report(new ScanProgressEvent(instance, "插件清单已更新。", 100));
        return snapshot;
    }

    public async Task<PluginCatalogSnapshot?> GetLatestAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        var path = GetSnapshotPath(instance);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<PluginCatalogSnapshot>(
                    stream,
                    CreateJsonOptions(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public OperationPlan BuildQuarantinePlan(
        GameInstanceId instance,
        PluginCatalogEntry plugin)
    {
        if (plugin.Instance != instance || !plugin.CanQuarantine)
        {
            throw new InvalidOperationException(
                $"该插件不能安全隔离：{plugin.SafetyReason}");
        }

        var descriptor = instances.Get(instance);
        var pluginRoot = descriptor.ContentPaths?.Plugins ??
                         Path.Combine(descriptor.BepInExPath, "plugins");
        var defaultPluginRoot = Path.Combine(descriptor.BepInExPath, "plugins");
        var allowedRoots = new[] { pluginRoot, defaultPluginRoot }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Directory.Exists)
            .ToArray();
        var managedPaths = plugin.ManagedPaths is { Count: > 0 }
            ? plugin.ManagedPaths
            : new[] { plugin.Path };
        if (managedPaths.Count == 0 ||
            managedPaths.Any(path =>
                !File.Exists(path) ||
                !allowedRoots.Any(root => IsWithin(path, root))))
        {
            throw new InvalidOperationException(
                "插件文件不存在，或不在当前实例的受控插件目录内。");
        }

        var current = new FileInfo(plugin.Path);
        if (current.Length != plugin.SizeBytes ||
            new DateTimeOffset(current.LastWriteTime) != plugin.ModifiedAt ||
            !ComputeSha256(plugin.Path).Equals(plugin.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("插件在扫描后发生变化；请重新扫描再操作。");
        }

        var quarantineRoot = Path.Combine(
            ManagerPaths.GetQuarantineRoot(instance),
            plugin.ArtifactKind == PluginArtifactKind.ScriptPlugin
                ? "ScriptPlugins"
                : "Plugins",
            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        var steps = managedPaths
            .Select((path, index) =>
            {
                var sourceRoot = allowedRoots
                    .Where(root => IsWithin(path, root))
                    .OrderByDescending(root => root.Length)
                    .First();
                var relativePath = Path.GetRelativePath(sourceRoot, path);
                var destination = Path.Combine(quarantineRoot, relativePath);
                return new OperationStep(
                    $"quarantine-plugin-entry-{index + 1}",
                    OperationKind.MoveToQuarantine,
                    path,
                    destination,
                    plugin.ArtifactKind == PluginArtifactKind.ScriptPlugin
                        ? $"已隔离脚本入口 {Path.GetFileName(path)}；共享库、配置和数据未删除"
                        : $"已隔离 {Path.GetFileName(path)}；插件配置和数据未删除");
            })
            .ToArray();
        return new OperationPlan(
            $"plugin-quarantine-{Guid.NewGuid():N}",
            instance,
            "plugin-management",
            $"可恢复隔离插件：{plugin.Name}",
            RiskLevel.High,
            true,
            true,
            true,
            steps);
    }

    private static IReadOnlyList<RawAssembly> ScanLocalAssemblies(
        GameInstanceId instance,
        string pluginRoot,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(pluginRoot))
        {
            return Array.Empty<RawAssembly>();
        }

        var paths = Directory.EnumerateFiles(
                pluginRoot,
                "*.dll",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var result = new List<RawAssembly>(paths.Length);
        for (var index = 0; index < paths.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = paths[index];
            result.Add(ReadAssembly(instance, path));
            if (index % 8 == 0 || index == paths.Length - 1)
            {
                var percent = paths.Length == 0
                    ? 75
                    : 4 + (int)Math.Round((index + 1d) / paths.Length * 70d);
                progress?.Report(new ScanProgressEvent(
                    instance,
                    $"读取插件元数据 {index + 1:N0}/{paths.Length:N0}：{Path.GetFileName(path)}",
                    percent));
            }
        }

        return result;
    }

    private static IReadOnlyList<PluginCatalogEntry> ScanScriptPlugins(
        GameInstanceId instance,
        GameInstanceDescriptor descriptor,
        string pluginRoot,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var libraryRoot = FindScriptLibraryRoot(pluginRoot, cancellationToken);
        var defaultPluginRoot = Path.Combine(descriptor.BepInExPath, "plugins");
        if (libraryRoot is null &&
            !pluginRoot.Equals(
                defaultPluginRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            libraryRoot = FindScriptLibraryRoot(
                defaultPluginRoot,
                cancellationToken);
        }
        if (libraryRoot is null)
        {
            return Array.Empty<PluginCatalogEntry>();
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new ScanProgressEvent(
            instance,
            "正在识别 VNGE 与 Console/IronPython 脚本插件…",
            75));
        var bundleVersion = ReadVngeVersion(
            Path.Combine(libraryRoot, "vngameengine.py"));
        var homepage = ReadVngeHomepage(descriptor.RootPath);
        var installedDefinitions = ScriptPluginDefinitions
            .Where(definition =>
                File.Exists(Path.Combine(libraryRoot, definition.EntryFileName)))
            .ToArray();
        var dependentIds = installedDefinitions
            .SelectMany(definition => definition.Dependencies.Select(dependency =>
                (Dependency: dependency, Dependent: definition.Id)))
            .GroupBy(item => item.Dependency, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group
                    .Select(item => item.Dependent)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var entries = new List<PluginCatalogEntry>(installedDefinitions.Length);
        foreach (var definition in installedDefinitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(libraryRoot, definition.EntryFileName);
            var file = new FileInfo(path);
            string sha256;
            try
            {
                sha256 = ComputeSha256(path);
            }
            catch (IOException)
            {
                sha256 = string.Empty;
            }
            var dependents = dependentIds.GetValueOrDefault(
                definition.Id,
                Array.Empty<string>());
            var safetyClass = definition.IsFoundation
                ? PluginSafetyClass.Foundation
                : dependents.Count > 0
                    ? PluginSafetyClass.RequiredByOthers
                    : PluginSafetyClass.Leaf;
            var canQuarantine = !definition.IsFoundation &&
                                dependents.Count == 0 &&
                                !string.IsNullOrWhiteSpace(sha256);
            var safetyReason = definition.IsFoundation
                ? $"这是 {installedDefinitions.Length - 1:N0} 个已识别 VNGE 组件共用的脚本运行核心。"
                : dependents.Count > 0
                    ? $"有 {dependents.Count:N0} 个脚本组件依赖该入口：{string.Join(", ", dependents.Take(5))}"
                    : canQuarantine
                        ? "未发现已识别脚本组件依赖该入口；动态 import 仍无法完全证明。"
                        : "脚本入口哈希读取失败；请重新扫描后再操作。";
            entries.Add(new PluginCatalogEntry(
                $"{instance}:{definition.Id}:{path}",
                instance,
                definition.Id,
                definition.Name,
                bundleVersion,
                path,
                definition.EntryFileName,
                file.Length,
                new DateTimeOffset(file.LastWriteTime),
                sha256,
                false,
                Array.Empty<string>(),
                definition.Dependencies
                    .Select(id => new PluginDependencyDescriptor(
                        id,
                        bundleVersion,
                        PluginDependencyKind.Hard))
                    .ToArray(),
                dependents,
                definition.Category,
                definition.Summary,
                canQuarantine
                    ? "可恢复隔离该脚本入口；共享 VNGE 库、设置和场景数据会保留。恢复入口后即可重新启用。"
                    : "已纳入清单和 AI 错误分析，但为避免破坏 VNGE 组件链，当前禁止单独隔离。",
                null,
                homepage,
                null,
                false,
                definition.IsFoundation,
                canQuarantine,
                safetyClass,
                safetyReason,
                PluginArtifactKind.ScriptPlugin,
                "BepInEx/plugins/Console/Lib",
                new[] { path }));
        }

        return entries;
    }

    private static string? FindScriptLibraryRoot(
        string pluginRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(pluginRoot))
        {
            return null;
        }
        var directCandidates = new[]
        {
            Path.Combine(pluginRoot, "Console", "Lib"),
            pluginRoot
        };
        foreach (var candidate in directCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(Path.Combine(candidate, "vngameengine.py")))
            {
                return candidate;
            }
        }

        try
        {
            return Directory.EnumerateFiles(
                    pluginRoot,
                    "vngameengine.py",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    })
                .Select(Path.GetDirectoryName)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .OrderBy(path => path!.Length)
                .FirstOrDefault();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadVngeVersion(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var buffer = new char[64 * 1024];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            var match = VngeVersionPattern.Match(new string(buffer, 0, count));
            return match.Success
                ? match.Groups["version"].Value.Trim()
                : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadVngeHomepage(string gameRoot)
    {
        var marker = Path.Combine(gameRoot, "VNGE Patreon.txt");
        if (!File.Exists(marker))
        {
            return null;
        }
        try
        {
            var text = File.ReadAllText(marker);
            var match = WebUrlPattern.Match(text);
            return match.Success
                ? match.Value.TrimEnd('.', ',', ';')
                : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static RawAssembly ReadAssembly(GameInstanceId instance, string path)
    {
        var file = new FileInfo(path);
        var plugins = new List<RawPlugin>();
        var parseFailed = false;
        var parseError = string.Empty;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (peReader.HasMetadata)
            {
                var reader = peReader.GetMetadataReader();
                var provider = new AttributeTypeProvider();
                foreach (var typeHandle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(typeHandle);
                    var pluginAttributes = new List<BepInPluginMetadata>();
                    var dependencies = new List<PluginDependencyDescriptor>();
                    foreach (var attributeHandle in type.GetCustomAttributes())
                    {
                        var attribute = reader.GetCustomAttribute(attributeHandle);
                        var attributeName = GetAttributeTypeName(reader, attribute.Constructor);
                        try
                        {
                            if (IsPluginAttribute(attributeName))
                            {
                                var metadata = DecodePlugin(attribute, provider);
                                if (metadata is not null)
                                {
                                    pluginAttributes.Add(metadata);
                                }
                            }
                            else if (IsDependencyAttribute(attributeName))
                            {
                                var dependency = DecodeDependency(attribute, provider);
                                if (dependency is not null)
                                {
                                    dependencies.Add(dependency);
                                }
                            }
                        }
                        catch (Exception exception) when (
                            exception is BadImageFormatException or InvalidOperationException)
                        {
                            parseFailed = true;
                            parseError = exception.Message;
                        }
                    }

                    foreach (var metadata in pluginAttributes)
                    {
                        plugins.Add(new RawPlugin(
                            metadata.Guid,
                            metadata.Name,
                            metadata.Version,
                            dependencies
                                .GroupBy(item => item.Guid, StringComparer.OrdinalIgnoreCase)
                                .Select(group => group.First())
                                .ToArray()));
                    }
                }
            }
        }
        catch (Exception exception) when (
            exception is BadImageFormatException or IOException or
                InvalidOperationException or UnauthorizedAccessException)
        {
            parseFailed = true;
            parseError = exception.Message;
        }

        string sha256;
        try
        {
            sha256 = ComputeSha256(path);
        }
        catch (IOException exception)
        {
            parseFailed = true;
            parseError = exception.Message;
            sha256 = string.Empty;
        }

        var versionInfo = FileVersionInfo.GetVersionInfo(path);
        return new RawAssembly(
            instance,
            path,
            file.Name,
            file.Length,
            new DateTimeOffset(file.LastWriteTime),
            sha256,
            string.IsNullOrWhiteSpace(versionInfo.ProductName)
                ? Path.GetFileNameWithoutExtension(file.Name)
                : versionInfo.ProductName,
            versionInfo.FileVersion,
            plugins,
            parseFailed,
            parseError);
    }

    internal static PluginPackageAssemblyDescriptor InspectDownloadedAssembly(
        GameInstanceId instance,
        string path)
    {
        var assembly = ReadAssembly(instance, path);
        return new PluginPackageAssemblyDescriptor(
            assembly.Path,
            assembly.FileName,
            assembly.SizeBytes,
            assembly.Sha256,
            assembly.FileVersion,
            assembly.Plugins
                .Select(plugin => new PluginPackagePluginDescriptor(
                    plugin.Guid,
                    plugin.Name ?? assembly.ProductName,
                    plugin.Version ?? assembly.FileVersion,
                    plugin.Dependencies))
                .ToArray(),
            assembly.ParseFailed,
            assembly.ParseError);
    }

    private static IReadOnlyList<PluginCatalogEntry> BuildEntries(
        GameInstanceId instance,
        IReadOnlyList<RawAssembly> assemblies,
        IReadOnlyList<PluginCatalogEntry> scriptPlugins,
        IReadOnlyList<OfficialPluginRepositoryInfo> repositories)
    {
        var allPlugins = assemblies.SelectMany(assembly =>
                assembly.Plugins.Select(plugin => new PluginWithAssembly(assembly, plugin)))
            .ToArray();
        var duplicateGuids = allPlugins
            .GroupBy(item => item.Plugin.Guid, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(item => item.Assembly.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependentsByGuid = allPlugins
            .SelectMany(item => item.Plugin.Dependencies.Select(dependency =>
                (dependency.Guid, Dependent: item.Plugin.Guid)))
            .GroupBy(item => item.Guid, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group
                    .Select(item => item.Dependent)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                StringComparer.OrdinalIgnoreCase);
        var repositoryMap = repositories.ToDictionary(
            item => item.Repository,
            StringComparer.OrdinalIgnoreCase);
        var entries = new List<PluginCatalogEntry>(assemblies.Count + allPlugins.Length);

        foreach (var assembly in assemblies)
        {
            if (assembly.Plugins.Count == 0)
            {
                var repository = InferRepository(assembly.Path, string.Empty, assembly.ProductName);
                repositoryMap.TryGetValue(repository ?? string.Empty, out var online);
                entries.Add(new PluginCatalogEntry(
                    $"{instance}:support:{assembly.Path}",
                    instance,
                    string.Empty,
                    assembly.ProductName,
                    assembly.FileVersion,
                    assembly.Path,
                    assembly.FileName,
                    assembly.SizeBytes,
                    assembly.ModifiedAt,
                    assembly.Sha256,
                    false,
                    Array.Empty<string>(),
                    Array.Empty<PluginDependencyDescriptor>(),
                    Array.Empty<string>(),
                    "支持程序集",
                    "此 DLL 没有可识别的 BepInPlugin 声明，可能由其他插件直接引用。",
                    "仅纳入清单；无法证明依赖边界，因此禁止单独隔离。",
                    repository,
                    online?.WebUrl ?? RepositoryUrl(repository),
                    online?.LatestVersion,
                    online?.IsReachable == true,
                    false,
                    false,
                    PluginSafetyClass.SupportAssembly,
                    assembly.ParseFailed
                        ? $"元数据读取不完整：{assembly.ParseError}"
                        : "没有 BepInPlugin 声明，可能是其他插件所需的支持程序集。",
                    PluginArtifactKind.SupportAssembly,
                    "BepInEx/plugins",
                    new[] { assembly.Path }));
                continue;
            }

            var coHosted = assembly.Plugins
                .Select(item => item.Guid)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var plugin in assembly.Plugins)
            {
                var curated = GetCurated(plugin.Guid, plugin.Name ?? string.Empty, assembly.FileName);
                var repository = curated?.Repository ??
                                 InferRepository(
                                     assembly.Path,
                                     plugin.Guid,
                                     plugin.Name ?? string.Empty);
                repositoryMap.TryGetValue(repository ?? string.Empty, out var online);
                var dependents = dependentsByGuid.GetValueOrDefault(
                                     plugin.Guid,
                                     Array.Empty<string>())
                                 .Where(guid => !guid.Equals(
                                     plugin.Guid,
                                     StringComparison.OrdinalIgnoreCase))
                                 .ToArray();
                var isFoundation = curated?.IsFoundation == true ||
                                   FoundationFileNames.Contains(assembly.FileName);
                var safety = DetermineSafety(
                    plugin.Guid,
                    coHosted,
                    dependents,
                    duplicateGuids,
                    isFoundation,
                    assembly);
                var name = string.IsNullOrWhiteSpace(plugin.Name)
                    ? assembly.ProductName
                    : plugin.Name;
                var category = curated?.Category ?? InferCategory(name, assembly.Path);
                var summary = curated?.Summary ?? InferFunction(name, category);
                entries.Add(new PluginCatalogEntry(
                    $"{instance}:{plugin.Guid}:{assembly.Path}",
                    instance,
                    plugin.Guid,
                    name,
                    plugin.Version ?? assembly.FileVersion,
                    assembly.Path,
                    assembly.FileName,
                    assembly.SizeBytes,
                    assembly.ModifiedAt,
                    assembly.Sha256,
                    true,
                    coHosted,
                    plugin.Dependencies,
                    dependents,
                    category,
                    summary,
                    safety.CanQuarantine
                        ? "可执行可恢复隔离；只移动 DLL，配置与插件数据保留。隔离后建议启动工作室验证。"
                        : "当前禁止隔离；先处理依赖或使用整包更新/回滚流程。",
                    repository,
                    curated?.Homepage ?? online?.WebUrl ?? RepositoryUrl(repository),
                    online?.LatestVersion,
                    online?.IsReachable == true,
                    isFoundation,
                    safety.CanQuarantine,
                    safety.Class,
                    safety.Reason,
                    PluginArtifactKind.BepInExPlugin,
                    "BepInEx/plugins",
                    new[] { assembly.Path }));
            }
        }

        entries.AddRange(scriptPlugins);
        return entries
            .OrderBy(entry => entry.SafetyClass)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(entry => entry.Guid, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static SafetyDecision DetermineSafety(
        string guid,
        IReadOnlyList<string> coHosted,
        IReadOnlyList<string> dependents,
        IReadOnlySet<string> duplicateGuids,
        bool isFoundation,
        RawAssembly assembly)
    {
        if (assembly.ParseFailed || string.IsNullOrWhiteSpace(assembly.Sha256))
        {
            return new SafetyDecision(
                PluginSafetyClass.Unknown,
                false,
                $"DLL 元数据或哈希读取不完整：{assembly.ParseError}");
        }
        if (duplicateGuids.Contains(guid))
        {
            return new SafetyDecision(
                PluginSafetyClass.DuplicateGuid,
                false,
                "同一 GUID 出现在多个 DLL 中；请先在 MOD 与依赖页面处理冲突。");
        }
        if (isFoundation)
        {
            return new SafetyDecision(
                PluginSafetyClass.Foundation,
                false,
                "这是加载、存档扩展或管理器桥接所需的基础组件。");
        }
        if (coHosted.Count > 1)
        {
            return new SafetyDecision(
                PluginSafetyClass.SharedAssembly,
                false,
                $"同一 DLL 同时承载 {coHosted.Count} 个插件，不能只卸载其中一个。");
        }
        if (dependents.Count > 0)
        {
            return new SafetyDecision(
                PluginSafetyClass.RequiredByOthers,
                false,
                $"有 {dependents.Count} 个插件声明依赖它：{string.Join(", ", dependents.Take(5))}");
        }

        return new SafetyDecision(
            PluginSafetyClass.Leaf,
            true,
            "未发现其他插件的声明依赖。注意：反射或文件名形式的隐式依赖无法完全识别。");
    }

    private static async Task<(IReadOnlyList<OfficialPluginRepositoryInfo> Repositories, string Status)>
        LoadRepositoryInfoAsync(bool refreshOnline, CancellationToken cancellationToken)
    {
        var cached = await ReadRepositoryCacheAsync(cancellationToken).ConfigureAwait(false);
        if (!refreshOnline)
        {
            return cached.Count == 0
                ? (cached, "尚无联网资料缓存；点击“联网更新官方资料”。")
                : (cached, $"使用 {cached.Max(item => item.CheckedAt):yyyy-MM-dd HH:mm} 的官方资料缓存。");
        }

        var refreshed = new List<OfficialPluginRepositoryInfo>();
        var failures = 0;
        foreach (var repository in OfficialRepositoryWhitelist)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                refreshed.Add(await QueryRepositoryAsync(repository, cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (Exception exception) when (
                exception is HttpRequestException or JsonException or TaskCanceledException)
            {
                failures++;
                var previous = cached.FirstOrDefault(item =>
                    item.Repository.Equals(repository, StringComparison.OrdinalIgnoreCase));
                refreshed.Add(previous ?? new OfficialPluginRepositoryInfo(
                    repository,
                    repository.Split('/')[1],
                    null,
                    null,
                    $"https://github.com/{repository}",
                    DateTimeOffset.Now,
                    false));
            }
        }

        await SaveRepositoryCacheAsync(refreshed, cancellationToken).ConfigureAwait(false);
        return (
            refreshed,
            failures == 0
                ? $"已连接 {refreshed.Count} 个固定白名单官方仓库。"
                : $"已更新 {refreshed.Count - failures} 个官方仓库；{failures} 个暂时不可达，保留缓存。");
    }

    private static async Task<OfficialPluginRepositoryInfo> QueryRepositoryAsync(
        string repository,
        CancellationToken cancellationToken)
    {
        using var repositoryResponse = await Http.GetAsync(
                $"https://api.github.com/repos/{repository}",
                cancellationToken)
            .ConfigureAwait(false);
        repositoryResponse.EnsureSuccessStatusCode();
        await using var repositoryStream = await repositoryResponse.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var repositoryJson = await JsonDocument.ParseAsync(
                repositoryStream,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = repositoryJson.RootElement;
        var displayName = root.TryGetProperty("name", out var name)
            ? name.GetString() ?? repository
            : repository;
        var description = root.TryGetProperty("description", out var descriptionElement) &&
                          descriptionElement.ValueKind != JsonValueKind.Null
            ? descriptionElement.GetString()
            : null;
        var webUrl = root.TryGetProperty("html_url", out var webUrlElement)
            ? webUrlElement.GetString() ?? $"https://github.com/{repository}"
            : $"https://github.com/{repository}";

        string? latestVersion = null;
        try
        {
            using var releaseResponse = await Http.GetAsync(
                    $"https://api.github.com/repos/{repository}/releases/latest",
                    cancellationToken)
                .ConfigureAwait(false);
            if (releaseResponse.IsSuccessStatusCode)
            {
                await using var releaseStream = await releaseResponse.Content
                    .ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var releaseJson = await JsonDocument.ParseAsync(
                        releaseStream,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (releaseJson.RootElement.TryGetProperty("tag_name", out var tag))
                {
                    latestVersion = tag.GetString();
                }
            }
        }
        catch (HttpRequestException)
        {
            // Repository metadata is still useful when its release endpoint is unavailable.
        }

        return new OfficialPluginRepositoryInfo(
            repository,
            displayName,
            description,
            latestVersion,
            webUrl,
            DateTimeOffset.Now,
            true);
    }

    private static async Task<IReadOnlyList<OfficialPluginRepositoryInfo>>
        ReadRepositoryCacheAsync(CancellationToken cancellationToken)
    {
        var path = GetRepositoryCachePath();
        if (!File.Exists(path))
        {
            return Array.Empty<OfficialPluginRepositoryInfo>();
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                32 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<
                       IReadOnlyList<OfficialPluginRepositoryInfo>>(
                       stream,
                       CreateJsonOptions(),
                       cancellationToken)
                   .ConfigureAwait(false) ??
                   Array.Empty<OfficialPluginRepositoryInfo>();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Array.Empty<OfficialPluginRepositoryInfo>();
        }
    }

    private static async Task SaveRepositoryCacheAsync(
        IReadOnlyList<OfficialPluginRepositoryInfo> repositories,
        CancellationToken cancellationToken)
    {
        var path = GetRepositoryCachePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(repositories, CreateJsonOptions()),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporary, path, true);
    }

    private static async Task SaveSnapshotAsync(
        PluginCatalogSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var path = GetSnapshotPath(snapshot.Instance);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(snapshot, CreateJsonOptions()),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporary, path, true);
    }

    private static BepInPluginMetadata? DecodePlugin(
        CustomAttribute attribute,
        AttributeTypeProvider provider)
    {
        var value = attribute.DecodeValue(provider);
        if (value.FixedArguments.Length < 3)
        {
            return null;
        }

        var guid = value.FixedArguments[0].Value as string;
        if (string.IsNullOrWhiteSpace(guid))
        {
            return null;
        }

        return new BepInPluginMetadata(
            guid.Trim(),
            value.FixedArguments[1].Value as string,
            value.FixedArguments[2].Value as string);
    }

    private static PluginDependencyDescriptor? DecodeDependency(
        CustomAttribute attribute,
        AttributeTypeProvider provider)
    {
        var value = attribute.DecodeValue(provider);
        if (value.FixedArguments.Length == 0 ||
            value.FixedArguments[0].Value is not string guid ||
            string.IsNullOrWhiteSpace(guid))
        {
            return null;
        }

        string? minimumVersion = null;
        var kind = PluginDependencyKind.Hard;
        foreach (var argument in value.FixedArguments.Skip(1))
        {
            if (argument.Value is string text)
            {
                minimumVersion = text;
                continue;
            }

            try
            {
                var flag = Convert.ToInt32(argument.Value);
                kind = flag == 2
                    ? PluginDependencyKind.Soft
                    : flag == 1
                        ? PluginDependencyKind.Hard
                        : PluginDependencyKind.Unknown;
            }
            catch (Exception exception) when (
                exception is FormatException or InvalidCastException or OverflowException)
            {
                kind = PluginDependencyKind.Unknown;
            }
        }

        return new PluginDependencyDescriptor(guid.Trim(), minimumVersion, kind);
    }

    private static bool IsPluginAttribute(string name) =>
        name.Equals("BepInPlugin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BepInPluginAttribute", StringComparison.OrdinalIgnoreCase);

    private static bool IsDependencyAttribute(string name) =>
        name.Equals("BepInDependency", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("BepInDependencyAttribute", StringComparison.OrdinalIgnoreCase);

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

    private static CuratedPluginInfo? GetCurated(
        string guid,
        string name,
        string fileName)
    {
        if (Curated.TryGetValue(guid, out var exact))
        {
            return exact;
        }

        var fileStem = Path.GetFileNameWithoutExtension(fileName);
        return Curated.Values.FirstOrDefault(item =>
            item.MatchTokens.Any(token =>
                guid.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                fileStem.Equals(token, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? InferRepository(string path, string guid, string name)
    {
        var combined = $"{path} {guid} {name}";
        var fileStem = Path.GetFileNameWithoutExtension(path);
        if (combined.Contains("IllusionFixes", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("_Fix_", StringComparison.OrdinalIgnoreCase))
        {
            return "IllusionMods/IllusionFixes";
        }
        if (combined.Contains("KK_Plugins", StringComparison.OrdinalIgnoreCase))
        {
            return "IllusionMods/KK_Plugins";
        }
        if (combined.Contains("KK_BepisPlugins", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Sideloader", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("ExtensibleSaveFormat", StringComparison.OrdinalIgnoreCase))
        {
            return "IllusionMods/BepisPlugins";
        }
        if (combined.Contains("KKAPI", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("marco.kkapi", StringComparison.OrdinalIgnoreCase))
        {
            return "IllusionMods/IllusionModdingAPI";
        }
        if (new[]
            {
                "Timeline",
                "NodesConstraints",
                "VideoExport",
                "KKUS",
                "RendererEditor",
                "KKPE",
                "CollidersDebug.KK"
            }.Any(value =>
                fileStem.Equals(value, StringComparison.OrdinalIgnoreCase)))
        {
            return "IllusionMods/HSPlugins";
        }

        return null;
    }

    private static string InferCategory(string name, string path)
    {
        var combined = $"{name} {path}";
        if (ContainsAny(combined, "Studio", "Timeline", "NodesConstraints", "VideoExport",
                "RendererEditor", "Object", "Scene"))
        {
            return "工作室";
        }
        if (ContainsAny(combined, "Material", "Shader", "Graphics", "Color", "Light",
                "Render", "Texture"))
        {
            return "材质与渲染";
        }
        if (ContainsAny(combined, "Maker", "Character", "Chara", "Accessory", "Cloth",
                "Hair", "Body", "Bone"))
        {
            return "角色与制作";
        }
        if (ContainsAny(combined, "Save", "Sideloader", "API", "Fix", "Loader"))
        {
            return "基础与兼容";
        }
        if (ContainsAny(combined, "VR", "Gamepad", "Input", "Camera"))
        {
            return "输入与视角";
        }

        return "其他";
    }

    private static string InferFunction(string name, string category)
    {
        if (ContainsAny(name, "Autosave"))
        {
            return "在工作室运行期间按间隔保存场景副本，降低未保存进度丢失风险。";
        }
        if (ContainsAny(name, "Timeline"))
        {
            return "提供工作室时间轴、关键帧与动画编排能力。";
        }
        if (ContainsAny(name, "MaterialEditor"))
        {
            return "在角色或工作室中编辑材质、纹理和着色器参数，并将扩展数据写入卡片或场景。";
        }
        if (ContainsAny(name, "Sideloader"))
        {
            return "加载 zipmod 资源并解析其清单，是大量角色卡和场景 MOD 的基础。";
        }
        if (ContainsAny(name, "ExtensibleSave", "ExtendedSave"))
        {
            return "为角色卡、坐标卡和场景提供插件扩展数据存储接口。";
        }
        if (ContainsAny(name, "API"))
        {
            return "为其他 Koikatu 插件提供公共事件、界面和游戏数据接口。";
        }
        if (ContainsAny(name, "Fix"))
        {
            return "修复或规避游戏/工作室中的特定兼容性和稳定性问题。";
        }
        if (ContainsAny(name, "VideoExport"))
        {
            return "从工作室按帧导出视频或图像序列，并与动画工具协作。";
        }
        if (ContainsAny(name, "Node", "Constraint"))
        {
            return "在工作室对象之间建立位置、旋转或缩放约束。";
        }
        if (ContainsAny(name, "Renderer"))
        {
            return "检查或调整工作室对象的 Renderer 与材质渲染属性。";
        }
        if (ContainsAny(name, "Scene"))
        {
            return "扩展工作室场景的加载、保存、导航或对象管理流程。";
        }
        if (ContainsAny(name, "Chara", "Character", "Maker"))
        {
            return "扩展角色制作、角色数据或角色在游戏/工作室中的行为。";
        }

        return $"本地元数据显示它属于“{category}”类插件；固定白名单尚无更具体的功能说明。";
    }

    private static bool ContainsAny(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyDictionary<string, CuratedPluginInfo> CreateCuratedCatalog()
    {
        var items = new[]
        {
            new CuratedPluginInfo(
                "marco.kkapi", "基础与兼容",
                "Koikatu Modding API：向其他插件提供统一生命周期、Maker、Studio 与扩展保存接口。",
                "IllusionMods/IllusionModdingAPI", null, true, new[] { "KKAPI" }),
            new CuratedPluginInfo(
                "com.bepis.bepinex.sideloader", "基础与兼容",
                "加载 zipmod 资源、维护资源清单并把 MOD 内容接入游戏和工作室。",
                "IllusionMods/BepisPlugins", null, true, new[] { "Sideloader" }),
            new CuratedPluginInfo(
                "com.bepis.bepinex.extendedsave", "基础与兼容",
                "为角色卡、坐标卡和工作室场景保存其他插件的扩展数据。",
                "IllusionMods/BepisPlugins", null, true,
                new[] { "ExtensibleSaveFormat", "ExtendedSave" }),
            new CuratedPluginInfo(
                "com.deathweasel.bepinex.materialeditor", "材质与渲染",
                "编辑材质、纹理、Renderer 和 Shader 参数，并把改动写入卡片或场景扩展数据。",
                "IllusionMods/KK_Plugins", null, false, new[] { "MaterialEditor" }),
            new CuratedPluginInfo(
                "com.joan6694.illusionplugins.timeline", "工作室",
                "为工作室提供时间轴、关键帧、补间和可扩展动画轨道。",
                "IllusionMods/HSPlugins", null, false, new[] { "Timeline" }),
            new CuratedPluginInfo(
                "com.joan6694.illusionplugins.nodesconstraints", "工作室",
                "建立工作室对象之间的位置、旋转与缩放约束。",
                "IllusionMods/HSPlugins", null, false, new[] { "NodesConstraints" }),
            new CuratedPluginInfo(
                "com.joan6694.illusionplugins.kkus", "工作室",
                "提供工作室对象与角色状态编辑辅助功能。",
                "IllusionMods/HSPlugins", null, false, new[] { "KKUS" }),
            new CuratedPluginInfo(
                "com.joan6694.illusionplugins.videoexport", "工作室",
                "从工作室逐帧导出视频或图像序列，并可配合 Timeline 使用。",
                "IllusionMods/HSPlugins", null, false, new[] { "VideoExport" }),
            new CuratedPluginInfo(
                "com.deathweasel.bepinex.abmx", "角色与制作",
                "扩展角色骨骼缩放参数，并将骨骼数据保存到角色卡。",
                "IllusionMods/KK_Plugins", null, false, new[] { "KKABMX", "ABMX" }),
            new CuratedPluginInfo(
                "com.deathweasel.bepinex.moreaccessories", "角色与制作",
                "扩展角色饰品槽位；相关角色卡可能依赖它保存额外饰品。",
                "IllusionMods/KK_Plugins", null, false, new[] { "MoreAccessories" }),
            new CuratedPluginInfo(
                "com.deathweasel.bepinex.uncensorselector", "角色与制作",
                "选择身体模型与去码资源，角色卡可能记录对应资源 GUID。",
                "IllusionMods/KK_Plugins", null, false, new[] { "UncensorSelector" }),
            new CuratedPluginInfo(
                "com.deathweasel.bepinex.autosave", "工作室",
                "按间隔自动保存工作室场景副本，是未保存进度急救链路的重要组成。",
                "IllusionMods/KK_Plugins", null, false, new[] { "Autosave" }),
            new CuratedPluginInfo(
                "codex.koikatumanager.bridge", "管理器桥接",
                "向一站式管理器提供实时场景、角色、Renderer、材质、内存和急救心跳数据。",
                null, null, true, new[] { "KoikatuManager.Bridge", "CodexProductionBridge" })
        };
        return items.ToDictionary(item => item.Guid, StringComparer.OrdinalIgnoreCase);
    }

    private static string? RepositoryUrl(string? repository) =>
        string.IsNullOrWhiteSpace(repository) ? null : $"https://github.com/{repository}";

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool IsWithin(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(
            fullRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string GetSnapshotPath(GameInstanceId instance) =>
        Path.Combine(
            ManagerPaths.GetLibraryRoot(instance),
            "plugin-catalog-v2.json");

    private static string GetRepositoryCachePath() =>
        Path.Combine(
            ManagerPaths.ProfileRoot,
            "PluginCatalog",
            "official-repositories-v1.json");

    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "KoikatuManager/3.8.0 (+local fixed-whitelist catalog)");
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "application/vnd.github+json");
        return client;
    }

    private sealed record RawAssembly(
        GameInstanceId Instance,
        string Path,
        string FileName,
        long SizeBytes,
        DateTimeOffset ModifiedAt,
        string Sha256,
        string ProductName,
        string? FileVersion,
        IReadOnlyList<RawPlugin> Plugins,
        bool ParseFailed,
        string ParseError);

    private sealed record RawPlugin(
        string Guid,
        string? Name,
        string? Version,
        IReadOnlyList<PluginDependencyDescriptor> Dependencies);

    private sealed record PluginWithAssembly(
        RawAssembly Assembly,
        RawPlugin Plugin);

    private sealed record BepInPluginMetadata(
        string Guid,
        string? Name,
        string? Version);

    private sealed record SafetyDecision(
        PluginSafetyClass Class,
        bool CanQuarantine,
        string Reason);

    private sealed record CuratedPluginInfo(
        string Guid,
        string Category,
        string Summary,
        string? Repository,
        string? Homepage,
        bool IsFoundation,
        IReadOnlyList<string> MatchTokens);

    private sealed record ScriptPluginDefinition(
        string Id,
        string EntryFileName,
        string Name,
        string Category,
        string Summary,
        bool IsFoundation,
        IReadOnlyList<string> Dependencies);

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
}
