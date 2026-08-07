using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class BepInExService(
    IGameInstanceService instances,
    string? kitRoot = null) : IBepInExService
{
    private const int SchemaVersion = 1;
    private readonly string _kitRoot = kitRoot ??
                                       ManagerPaths.GetBepInExKitRoot();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly string[] RequiredCoreFiles =
    {
        "BepInEx/core/BepInEx.Preloader.dll",
        "BepInEx/core/BepInEx.dll",
        "BepInEx/core/0Harmony.dll",
        "BepInEx/core/Mono.Cecil.dll",
        "BepInEx/core/MonoMod.Utils.dll"
    };

    public async Task<BepInExEnvironmentStatus> InspectAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        var status = await Task.Run(
                () => InspectCore(instance, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        return status;
    }

    public async Task<BepInExKitStatus> GetKitStatusAsync(
        CancellationToken cancellationToken)
    {
        return await Task.Run(
                () => GetKitStatusCore(cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public OperationPlan BuildInstallPlan(GameInstanceId instance)
    {
        var kitStatus = GetKitStatusCore(CancellationToken.None);
        if (!kitStatus.Complete)
        {
            var details = kitStatus.MissingFiles
                .Concat(kitStatus.CorruptFiles)
                .Select(path => "  - " + path);
            throw new InvalidOperationException(
                "BepInEx 内置套件不完整，拒绝安装：" +
                Environment.NewLine +
                string.Join(Environment.NewLine, details));
        }

        var descriptor = instances.Get(instance);
        var kitRoot = kitStatus.KitRoot;
        var manifest = LoadKitManifest(kitRoot);
        if (manifest is null)
        {
            throw new InvalidOperationException(
                $"无法读取 BepInEx 套件清单：{Path.Combine(kitRoot, "kit.json")}");
        }

        var steps = new List<OperationStep>();
        var newFiles = 0;
        var updatedFiles = 0;
        var unchangedFiles = 0;
        foreach (var file in manifest.Files)
        {
            var relativePath = NormalizeRelativePath(file.Path);
            var kitFile = Path.Combine(kitRoot, relativePath);
            var target = Path.Combine(descriptor.RootPath, relativePath);
            if (File.Exists(target))
            {
                var targetHash = HashFile(target);
                if (string.Equals(
                        targetHash,
                        file.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    unchangedFiles++;
                    continue;
                }

                steps.Add(new OperationStep(
                    $"update-{newFiles + updatedFiles + 1:D3}",
                    OperationKind.ReplaceFile,
                    target,
                    kitFile,
                    $"更新 {relativePath}"));
                updatedFiles++;
            }
            else
            {
                steps.Add(new OperationStep(
                    $"install-{newFiles + updatedFiles + 1:D3}",
                    OperationKind.CopyFile,
                    kitFile,
                    target,
                    $"安装 {relativePath}"));
                newFiles++;
            }
        }

        if (steps.Count == 0)
        {
            steps.Add(new OperationStep(
                "already-current",
                OperationKind.ReadOnly,
                descriptor.RootPath,
                null,
                $"BepInEx {manifest.BepInExVersion} 已是最新完整环境，无需改动。"));
        }

        return new OperationPlan(
            $"bepinex-install-{Guid.NewGuid():N}",
            instance,
            "bepinex-management",
            $"安装/修复 BepInEx {manifest.BepInExVersion}（Koikatu 完整环境）",
            RiskLevel.Medium,
            true,
            true,
            true,
            steps);
    }

    private BepInExEnvironmentStatus InspectCore(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = instances.Get(instance);
        var root = descriptor.RootPath;
        var bepinex = descriptor.BepInExPath;
        var hasFolder = Directory.Exists(bepinex);
        var issues = new List<string>();

        var coreComplete = hasFolder &&
                           RequiredCoreFiles.All(relative =>
                               File.Exists(Path.Combine(root, relative)));
        var hasDoorstop = File.Exists(Path.Combine(root, "winhttp.dll")) ||
                          File.Exists(Path.Combine(root, "version.dll"));
        var hasDoorstopConfig = File.Exists(Path.Combine(root, "doorstop_config.ini"));
        var hasIpaLoader = hasFolder &&
                           File.Exists(Path.Combine(
                               bepinex,
                               "plugins",
                               "BepInEx.IPALoader.dll"));
        var hasHarmonyShimmer = hasFolder &&
                                File.Exists(Path.Combine(
                                    bepinex,
                                    "patchers",
                                    "BepInEx.IPAHarmonyShimmer.dll"));
        var hasVirtualizer = hasFolder &&
                             File.Exists(Path.Combine(
                                 bepinex,
                                 "patchers",
                                 "BepInEx.IPAVirtualizer.dll"));
        var hasExtensibleSavePatcher = hasFolder &&
                                       File.Exists(Path.Combine(
                                           bepinex,
                                           "patchers",
                                           "KK_ExtensibleSaveFormat_Patcher.dll"));
        var hasMainGameVrPatcher = hasFolder &&
                                   File.Exists(Path.Combine(
                                       bepinex,
                                       "patchers",
                                       "KK_MainGameVR_Patcher",
                                       "native_patcher.dll")) &&
                                   File.Exists(Path.Combine(
                                       bepinex,
                                       "patchers",
                                       "KK_MainGameVR_Patcher",
                                       "PatcherLoader.dll"));
        var hasNestedBepInEx = hasFolder &&
                               Directory.Exists(Path.Combine(bepinex, "BepInEx"));

        var version = ReadBepInExVersion(bepinex);
        if (!hasFolder)
        {
            issues.Add("游戏根目录下没有 BepInEx 文件夹。");
        }
        else
        {
            if (!coreComplete)
            {
                issues.Add("BepInEx 核心文件不完整（core 目录缺失或损坏）。");
            }

            if (hasNestedBepInEx)
            {
                issues.Add(
                    "检测到 BepInEx\\BepInEx 嵌套目录：压缩包可能被解压到了 BepInEx 内部，" +
                    "请解压到游戏根目录（与 CharaStudio.exe 同级）。");
            }
        }

        if (!hasDoorstop)
        {
            issues.Add("未检测到 winhttp.dll / version.dll，BepInEx 无法随游戏启动。");
        }
        else if (!hasDoorstopConfig)
        {
            issues.Add("缺少 doorstop_config.ini，Doorstop 可能无法加载预加载器。");
        }

        if (!hasIpaLoader)
        {
            issues.Add("缺少 BepInEx.IPALoader.dll（IPA 插件兼容层）。");
        }

        if (!hasHarmonyShimmer || !hasVirtualizer)
        {
            issues.Add("缺少 IPAHarmonyShimmer / IPAVirtualizer patcher（IPA 插件兼容层）。");
        }

        if (!hasExtensibleSavePatcher)
        {
            issues.Add("缺少 KK_ExtensibleSaveFormat_Patcher（Extended Save 数据补丁）。");
        }

        if (!hasMainGameVrPatcher)
        {
            issues.Add("可选：缺少 KK_MainGameVR_Patcher（仅 VR 需要）。");
        }

        var healthy = hasFolder &&
                      coreComplete &&
                      hasDoorstop &&
                      hasDoorstopConfig &&
                      hasIpaLoader &&
                      hasHarmonyShimmer &&
                      hasVirtualizer &&
                      hasExtensibleSavePatcher &&
                      !hasNestedBepInEx;

        var components = new List<BepInExComponentStatus>
        {
            new(
                "BepInEx 核心",
                coreComplete,
                coreComplete
                    ? $"BepInEx {version ?? "版本未知"}"
                    : "core 文件缺失"),
            new(
                "Doorstop 启动器",
                hasDoorstop && hasDoorstopConfig,
                (hasDoorstop && hasDoorstopConfig)
                    ? "winhttp.dll + doorstop_config.ini"
                    : "缺少启动注入文件"),
            new(
                "IPA 插件兼容层",
                hasIpaLoader && hasHarmonyShimmer && hasVirtualizer,
                hasIpaLoader && hasHarmonyShimmer && hasVirtualizer
                    ? "IPALoader + HarmonyShimmer + Virtualizer"
                    : "IPA 兼容文件缺失"),
            new(
                "Extended Save 补丁",
                hasExtensibleSavePatcher,
                hasExtensibleSavePatcher
                    ? "KK_ExtensibleSaveFormat_Patcher"
                    : "缺少 patcher"),
            new(
                "KK 主游戏 VR 补丁",
                hasMainGameVrPatcher,
                hasMainGameVrPatcher
                    ? "KK_MainGameVR_Patcher"
                    : "可选组件缺失"),
            new(
                "目录结构",
                !hasNestedBepInEx,
                hasNestedBepInEx
                    ? "存在 BepInEx\\BepInEx 嵌套目录"
                    : "结构正常")
        };

        return new BepInExEnvironmentStatus(
            SchemaVersion,
            instance,
            DateTimeOffset.Now,
            hasFolder,
            version,
            coreComplete,
            hasDoorstop,
            hasIpaLoader,
            hasHarmonyShimmer,
            hasVirtualizer,
            hasExtensibleSavePatcher,
            hasMainGameVrPatcher,
            hasNestedBepInEx,
            healthy,
            issues,
            components);
    }

    private BepInExKitStatus GetKitStatusCore(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var kitRoot = _kitRoot;
        if (!Directory.Exists(kitRoot))
        {
            return new BepInExKitStatus(
                SchemaVersion,
                string.Empty,
                string.Empty,
                kitRoot,
                false,
                new[] { "BepInExKit 目录不存在：" + kitRoot },
                Array.Empty<string>());
        }

        var manifest = LoadKitManifest(kitRoot);
        if (manifest is null)
        {
            return new BepInExKitStatus(
                SchemaVersion,
                string.Empty,
                string.Empty,
                kitRoot,
                false,
                new[] { "kit.json 缺失或无法解析" },
                Array.Empty<string>());
        }

        if (manifest.Files.Count == 0)
        {
            return new BepInExKitStatus(
                SchemaVersion,
                manifest.KitVersion,
                manifest.BepInExVersion,
                kitRoot,
                false,
                new[] { "kit.json 没有登记任何文件" },
                Array.Empty<string>());
        }

        var missing = new List<string>();
        var corrupt = new List<string>();
        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(kitRoot, NormalizeRelativePath(file.Path));
            if (!File.Exists(path))
            {
                missing.Add(file.Path);
                continue;
            }

            var hash = HashFile(path);
            if (!string.Equals(
                    hash,
                    file.Sha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                corrupt.Add(file.Path);
            }
        }

        return new BepInExKitStatus(
            SchemaVersion,
            manifest.KitVersion,
            manifest.BepInExVersion,
            kitRoot,
            missing.Count == 0 && corrupt.Count == 0,
            missing,
            corrupt);
    }

    private static KitManifest? LoadKitManifest(string kitRoot)
    {
        var manifestPath = Path.Combine(kitRoot, "kit.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<KitManifest>(
                File.ReadAllText(manifestPath),
                JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadBepInExVersion(string bepinexPath)
    {
        var core = Path.Combine(bepinexPath, "core", "BepInEx.dll");
        if (!File.Exists(core))
        {
            return null;
        }

        try
        {
            var version = FileVersionInfo.GetVersionInfo(core).FileVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            BadImageFormatException)
        {
            return null;
        }
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        var normalized = relativePath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.IsPathRooted(normalized) ||
            normalized.Split(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar)
                .Any(segment =>
                    segment == ".." ||
                    string.IsNullOrWhiteSpace(segment)))
        {
            throw new InvalidDataException(
                $"BepInEx 套件清单包含非法相对路径：{relativePath}");
        }

        return normalized;
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private sealed record KitManifest(
        int SchemaVersion,
        string KitVersion,
        string BepInExVersion,
        IReadOnlyList<KitComponent> Components,
        IReadOnlyList<KitFile> Files);

    private sealed record KitComponent(
        string Name,
        string Version,
        string Source);

    private sealed record KitFile(
        string Path,
        long Size,
        string Sha256,
        bool Required,
        string Purpose);
}
