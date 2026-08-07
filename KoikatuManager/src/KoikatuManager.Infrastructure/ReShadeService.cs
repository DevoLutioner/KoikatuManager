using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class ReShadeService(
    IGameInstanceService instances,
    IEventBus events) : IReShadeService
{
    private const int SchemaVersion = 1;
    private static readonly string[] LoaderNames =
    {
        "dxgi.dll",
        "ReShade64.dll",
        "d3d11.dll",
        "d3d9.dll",
        "opengl32.dll"
    };
    private static readonly string[] ImageExtensions =
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".bmp"
    };
    private static readonly string[] AddonExtensions =
    {
        ".addon",
        ".addon32",
        ".addon64"
    };
    private static readonly Regex RegisteredAddonPattern = new(
        "Registered add-on\\s+\"(?<name>[^\"]+)\"\\s+v(?<version>\\S+)\\s+using ReShade API version\\s+(?<api>\\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LoadingAddonPattern = new(
        "Loading add-on from\\s+[\"'](?<path>[^\"']+)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<ReShadeCatalogSnapshot> InspectAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        var snapshot = await Task.Run(
                () => InspectCore(instance, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        await events.PublishAsync(new ReShadeCatalogChangedEvent(instance, snapshot))
            .ConfigureAwait(false);
        return snapshot;
    }

    public OperationPlan BuildActivatePresetPlan(
        GameInstanceId instance,
        ReShadePresetDescriptor preset)
    {
        var descriptor = instances.Get(instance);
        var reshadeRoot = descriptor.ContentPaths?.ReShade ??
                          descriptor.RootPath;
        if (preset.Instance != instance ||
            !File.Exists(preset.Path) ||
            !instances.IsPathAllowed(instance, preset.Path))
        {
            throw new InvalidOperationException("预设不属于所选实例。");
        }

        var config = Path.Combine(reshadeRoot, "ReShade.ini");
        if (!File.Exists(config))
        {
            throw new FileNotFoundException("没有找到 ReShade.ini。", config);
        }

        var configuredPath = IsWithin(preset.Path, reshadeRoot)
            ? @".\" + Path.GetRelativePath(reshadeRoot, preset.Path)
            : preset.Path;
        return new OperationPlan(
            $"reshade-activate-{Guid.NewGuid():N}",
            instance,
            "reshade-management",
            $"启用 ReShade 预设：{preset.Name}",
            RiskLevel.Low,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "activate-preset",
                    OperationKind.UpdateIniValue,
                    config,
                    null,
                    $"将 [GENERAL] / PresetPath 设置为 {configuredPath}",
                    SourceInstance: instance,
                    IniSection: "GENERAL",
                    IniKey: "PresetPath",
                    IniValue: configuredPath)
            });
    }

    public OperationPlan BuildPortablePathPlan(
        GameInstanceId instance,
        ReShadeCatalogSnapshot snapshot)
    {
        var descriptor = instances.Get(instance);
        var reshadeRoot = descriptor.ContentPaths?.ReShade ??
                          descriptor.RootPath;
        var config = snapshot.ConfigurationPath;
        if (snapshot.Instance != instance ||
            string.IsNullOrWhiteSpace(config) ||
            !File.Exists(config))
        {
            throw new InvalidOperationException("当前实例没有可修改的 ReShade.ini。");
        }

        var steps = new List<OperationStep>();
        if (!string.IsNullOrWhiteSpace(snapshot.ActivePresetPath) &&
            IsWithin(snapshot.ActivePresetPath, reshadeRoot))
        {
            var relative = @".\" + Path.GetRelativePath(
                reshadeRoot,
                snapshot.ActivePresetPath);
            steps.Add(new OperationStep(
                "portable-preset-path",
                OperationKind.UpdateIniValue,
                config,
                null,
                $"把当前预设路径改为相对路径 {relative}",
                SourceInstance: instance,
                IniSection: "GENERAL",
                IniKey: "PresetPath",
                IniValue: relative));
        }

        var screenshotRoot = snapshot.ScreenshotRoot;
        string portableScreenshotPath;
        if (!string.IsNullOrWhiteSpace(screenshotRoot) &&
            IsWithin(screenshotRoot, reshadeRoot))
        {
            portableScreenshotPath = @".\" + Path.GetRelativePath(
                reshadeRoot,
                screenshotRoot);
        }
        else
        {
            var target = Path.Combine(
                reshadeRoot,
                "ReShade",
                "Screenshots");
            if (!Directory.Exists(target))
            {
                steps.Add(new OperationStep(
                    "create-portable-screenshot-folder",
                    OperationKind.CreateDirectory,
                    target,
                    null,
                    "创建游戏内 ReShade 截图目录"));
            }
            portableScreenshotPath = @".\ReShade\Screenshots";
        }

        steps.Add(new OperationStep(
            "portable-screenshot-path",
            OperationKind.UpdateIniValue,
            config,
            null,
            $"把截图目录改为相对路径 {portableScreenshotPath}",
            SourceInstance: instance,
            IniSection: "SCREENSHOT",
            IniKey: "SavePath",
            IniValue: portableScreenshotPath));

        if (steps.Count == 0)
        {
            throw new InvalidOperationException("当前 ReShade 路径已经便携化。");
        }

        return new OperationPlan(
            $"reshade-portable-{Guid.NewGuid():N}",
            instance,
            "reshade-management",
            "便携化 ReShade 路径",
            RiskLevel.Low,
            true,
            true,
            true,
            steps);
    }

    public OperationPlan BuildEffectLoadingModePlan(
        GameInstanceId instance,
        ReShadeCatalogSnapshot snapshot,
        bool loadOnlyEnabledEffects)
    {
        var config = snapshot.ConfigurationPath;
        if (snapshot.Instance != instance ||
            string.IsNullOrWhiteSpace(config) ||
            !File.Exists(config) ||
            !instances.IsPathAllowed(instance, config))
        {
            throw new InvalidOperationException(
                "当前实例没有可安全修改的 ReShade.ini。");
        }

        var title = loadOnlyEnabledEffects
            ? "启用 ReShade 安全启动"
            : "下次启动加载全部 ReShade 效果";
        var value = loadOnlyEnabledEffects ? "1" : "0";
        var description = loadOnlyEnabledEffects
            ? "启动时只预加载当前预设启用的效果；其他效果仍可在 ReShade 内按需强制加载"
            : "启动时编译效果目录中的全部效果；大型效果库会显著增加启动负载";
        return new OperationPlan(
            $"reshade-effect-loading-{Guid.NewGuid():N}",
            instance,
            "reshade-management",
            title,
            RiskLevel.Low,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "set-effect-loading-mode",
                    OperationKind.UpdateIniValue,
                    config,
                    null,
                    description,
                    SourceInstance: instance,
                    IniSection: "GENERAL",
                    IniKey: "SkipLoadingDisabledEffects",
                    IniValue: value)
            });
    }

    public OperationPlan BuildCopyPresetPlan(
        ReShadePresetDescriptor preset,
        GameInstanceId destinationInstance)
    {
        if (preset.Instance == destinationInstance)
        {
            throw new InvalidOperationException("源实例和目标实例相同。");
        }
        if (!File.Exists(preset.Path) ||
            !instances.IsPathAllowed(preset.Instance, preset.Path))
        {
            throw new InvalidOperationException("预设源文件不属于源实例。");
        }

        var destinationDescriptor = instances.Get(destinationInstance);
        var destinationRoot = destinationDescriptor.ContentPaths?.ReShade ??
                              destinationDescriptor.RootPath;
        var destination = Path.Combine(
            destinationRoot,
            "ReShade",
            "Imported Presets",
            Path.GetFileName(preset.Path));
        return new OperationPlan(
            $"reshade-copy-{Guid.NewGuid():N}",
            preset.Instance,
            "reshade-management",
            $"复制 ReShade 预设到 {destinationInstance}",
            RiskLevel.Low,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "copy-reshade-preset",
                    OperationKind.CopyFile,
                    preset.Path,
                    destination,
                    $"复制预设 {preset.Name}",
                    DestinationInstance: destinationInstance,
                    SourceInstance: preset.Instance)
            });
    }

    public OperationPlan BuildQuarantineAddonPlan(
        GameInstanceId instance,
        ReShadeAddonDescriptor addon)
    {
        var descriptor = instances.Get(instance);
        var root = descriptor.ContentPaths?.ReShade ??
                   descriptor.RootPath;
        var extension = Path.GetExtension(addon.Path);
        if (addon.Instance != instance ||
            !AddonExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
            !File.Exists(addon.Path) ||
            !IsWithin(addon.Path, root) ||
            !instances.IsPathAllowed(instance, addon.Path))
        {
            throw new InvalidOperationException(
                "所选文件不是当前实例 ReShade 目录内的 Add-on。");
        }

        var current = new FileInfo(addon.Path);
        if (current.Length != addon.SizeBytes ||
            new DateTimeOffset(current.LastWriteTime) != addon.ModifiedAt ||
            !ComputeSha256(addon.Path).Equals(
                addon.Sha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Add-on 在检查后发生了变化，请刷新后再操作。");
        }

        var destination = Path.Combine(
            ManagerPaths.GetQuarantineRoot(instance),
            "ReShadeAddons",
            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"),
            Path.GetFileName(addon.Path));
        return new OperationPlan(
            $"reshade-addon-quarantine-{Guid.NewGuid():N}",
            instance,
            "reshade-management",
            $"可恢复停用 ReShade Add-on：{addon.Name}",
            RiskLevel.High,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "quarantine-reshade-addon",
                    OperationKind.MoveToQuarantine,
                    addon.Path,
                    destination,
                    $"隔离 {addon.FileName}；不删除配置，可从“备份与回滚”恢复",
                    SourceInstance: instance)
            });
    }

    private ReShadeCatalogSnapshot InspectCore(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        var descriptor = instances.Get(instance);
        var root = descriptor.ContentPaths?.ReShade ??
                   descriptor.RootPath;
        var configPath = Path.Combine(root, "ReShade.ini");
        var loaderPath = LoaderNames
            .Select(name => Path.Combine(root, name))
            .FirstOrDefault(File.Exists);
        var installed = loaderPath is not null || File.Exists(configPath);
        if (!File.Exists(configPath))
        {
            var unconfiguredAddons = DiscoverAddons(
                instance,
                root,
                new Dictionary<string, Dictionary<string, string>>(
                    StringComparer.OrdinalIgnoreCase),
                cancellationToken);
            var findings = new[]
            {
                new ReShadeFinding(
                    "reshade.config.missing",
                    installed
                        ? ReShadeFindingSeverity.Warning
                        : ReShadeFindingSeverity.Info,
                    installed ? "检测到加载器但没有 ReShade.ini" : "未检测到 ReShade",
                    installed
                        ? "加载器 DLL 存在，但配置文件缺失或尚未生成。"
                        : "当前实例没有找到 ReShade 加载器或配置。",
                    installed
                        ? "启动一次游戏确认配置，或从可信备份恢复 ReShade.ini。"
                        : "无需处理；需要时再通过官方安装器安装。")
            };
            return new ReShadeCatalogSnapshot(
                SchemaVersion,
                instance,
                DateTimeOffset.Now,
                installed,
                loaderPath,
                null,
                null,
                null,
                false,
                Array.Empty<string>(),
                Array.Empty<ReShadePresetDescriptor>(),
                Array.Empty<ReShadeScreenshotDescriptor>(),
                findings,
                null,
                unconfiguredAddons);
        }

        var ini = ReadIni(configPath);
        var general = GetSection(ini, "GENERAL");
        var screenshot = GetSection(ini, "SCREENSHOT");
        general.TryGetValue("PresetPath", out var rawPresetPath);
        general.TryGetValue("PerformanceMode", out var performance);
        general.TryGetValue("EffectSearchPaths", out var effectSearchPaths);
        screenshot.TryGetValue("SavePath", out var rawScreenshotPath);
        var activePreset = ResolveConfiguredPath(root, rawPresetPath);
        var iniScreenshotRoot = ResolveConfiguredPath(root, rawScreenshotPath);
        var configuredScreenshotRoot = descriptor.ContentPaths?.ReShadeScreenshots;
        var screenshotRoot =
            !string.IsNullOrWhiteSpace(configuredScreenshotRoot) &&
            Directory.Exists(configuredScreenshotRoot)
                ? configuredScreenshotRoot
                : iniScreenshotRoot ?? Path.Combine(root, "ReShade");
        var effectRoots = ResolveSearchRoots(
            root,
            effectSearchPaths,
            Path.Combine(root, "reshade-shaders", "Shaders"));
        var effectFiles = BuildEffectFileIndex(effectRoots, cancellationToken);
        var presetPaths = DiscoverPresetPaths(
            root,
            activePreset,
            screenshotRoot,
            general,
            cancellationToken);
        var presets = presetPaths
            .Select(path => ReadPreset(
                instance,
                root,
                path,
                activePreset,
                effectFiles))
            .Where(item => item is not null)
            .Cast<ReShadePresetDescriptor>()
            .OrderByDescending(item => item.IsActive)
            .ThenByDescending(item => item.ModifiedAt)
            .ToArray();
        var screenshots = DiscoverScreenshots(
            instance,
            screenshotRoot,
            presets,
            cancellationToken);
        var configuration = BuildConfigurationSummary(
            loaderPath,
            ini,
            screenshot,
            general,
            presets.FirstOrDefault(item => item.IsActive));
        var addons = DiscoverAddons(
            instance,
            root,
            ini,
            cancellationToken);
        var findingsList = BuildFindings(
            root,
            installed,
            loaderPath,
            configPath,
            activePreset,
            screenshotRoot,
            performance == "1",
            presets,
            addons);
        return new ReShadeCatalogSnapshot(
            SchemaVersion,
            instance,
            DateTimeOffset.Now,
            installed,
            loaderPath,
            configPath,
            activePreset,
            screenshotRoot,
            performance == "1",
            effectRoots,
            presets,
            screenshots,
            findingsList,
            configuration,
            addons);
    }

    private static IReadOnlyList<ReShadeFinding> BuildFindings(
        string root,
        bool installed,
        string? loaderPath,
        string configPath,
        string? activePreset,
        string screenshotRoot,
        bool performanceMode,
        IReadOnlyList<ReShadePresetDescriptor> presets,
        IReadOnlyList<ReShadeAddonDescriptor> addons)
    {
        var result = new List<ReShadeFinding>();
        if (installed && loaderPath is null)
        {
            result.Add(new ReShadeFinding(
                "reshade.loader.missing",
                ReShadeFindingSeverity.Warning,
                "配置存在但没有识别到加载器 DLL",
                configPath,
                "检查 dxgi.dll、ReShade64.dll 或实际图形 API 对应的加载器。"));
        }
        if (string.IsNullOrWhiteSpace(activePreset) || !File.Exists(activePreset))
        {
            result.Add(new ReShadeFinding(
                "reshade.preset.missing",
                ReShadeFindingSeverity.Critical,
                "当前预设路径无效",
                activePreset ?? "ReShade.ini 未指定 PresetPath。",
                "从预设列表选择一个有效预设并应用。"));
        }
        var active = presets.FirstOrDefault(item => item.IsActive);
        if (active is not null && active.MissingEffectFiles.Count > 0)
        {
            result.Add(new ReShadeFinding(
                "reshade.effects.missing",
                ReShadeFindingSeverity.Warning,
                $"当前预设缺少 {active.MissingEffectFiles.Count} 个效果文件",
                string.Join(", ", active.MissingEffectFiles.Take(12)),
                "核对 reshade-shaders，不自动联网下载 Shader。"));
        }
        if (!performanceMode)
        {
            result.Add(new ReShadeFinding(
                "reshade.performance.mode",
                ReShadeFindingSeverity.Info,
                "性能模式未启用",
                "编辑模式便于调参，但会保留更多编译与变量开销。",
                "制作预设时保持关闭；最终拍摄稳定后可在 ReShade 内开启。"));
        }
        if (!string.IsNullOrWhiteSpace(activePreset) && !IsWithin(activePreset, root))
        {
            result.Add(new ReShadeFinding(
                "reshade.preset.absolute",
                ReShadeFindingSeverity.Warning,
                "当前预设位于游戏目录之外",
                activePreset,
                "复制进游戏的 ReShade 目录后再启用，便于整包迁移。"));
        }
        if (!IsWithin(screenshotRoot, root) ||
            Path.IsPathRooted(ReadRawScreenshotPath(configPath)))
        {
            result.Add(new ReShadeFinding(
                "reshade.screenshot.absolute",
                ReShadeFindingSeverity.Warning,
                "截图路径不便携",
                screenshotRoot,
                "使用“便携化路径”转换为游戏根目录相对路径。"));
        }
        if (presets.Count == 0)
        {
            result.Add(new ReShadeFinding(
                "reshade.presets.none",
                ReShadeFindingSeverity.Warning,
                "没有发现有效 ReShade 预设",
                "已检查当前路径、ReShade 目录、截图目录和快捷预设目录。",
                "确认预设包含 Techniques= 或效果参数段。"));
        }
        foreach (var addon in addons.Where(item => !item.IsLoaded))
        {
            result.Add(new ReShadeFinding(
                $"reshade.addon.not-loaded.{addon.Id}",
                addon.IsDisabled
                    ? ReShadeFindingSeverity.Info
                    : ReShadeFindingSeverity.Warning,
                addon.IsDisabled
                    ? $"Add-on 已在配置中停用：{addon.Name}"
                    : $"Add-on 未在最近日志确认加载：{addon.Name}",
                addon.Path,
                addon.IsDisabled
                    ? "如需恢复，请先确认兼容性，再从 ReShade 配置中重新启用。"
                    : "启动一次 Studio 后刷新；若仍未加载，检查位数、ReShade API 版本与日志。"));
        }
        if (result.Count == 0)
        {
            result.Add(new ReShadeFinding(
                "reshade.healthy",
                ReShadeFindingSeverity.Info,
                "ReShade 配置状态正常",
                "当前预设、效果文件和截图目录均可访问。",
                "无需修复。"));
        }
        return result;
    }

    private static ReShadeConfigurationSummary BuildConfigurationSummary(
        string? loaderPath,
        IReadOnlyDictionary<string, Dictionary<string, string>> ini,
        IReadOnlyDictionary<string, string> screenshot,
        IReadOnlyDictionary<string, string> general,
        ReShadePresetDescriptor? activePreset)
    {
        FileVersionInfo? version = null;
        if (!string.IsNullOrWhiteSpace(loaderPath))
        {
            try
            {
                version = FileVersionInfo.GetVersionInfo(loaderPath);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                version = null;
            }
        }

        var definitions = SplitPathList(
                general.GetValueOrDefault("PreprocessorDefinitions"))
            .ToArray();
        return new ReShadeConfigurationSummary(
            version?.FileVersion,
            version?.ProductVersion,
            IsEnabled(general.GetValueOrDefault("PerformanceMode")),
            IsEnabled(screenshot.GetValueOrDefault("SaveBeforeShot")),
            IsEnabled(screenshot.GetValueOrDefault("SavePresetFile")),
            IsEnabled(screenshot.GetValueOrDefault("SaveOverlayShot")),
            IsEnabled(
                FindIniValue(ini, "RESHADE_DEPTH_INPUT_IS_REVERSED") ??
                FindDefinitionValue(definitions, "RESHADE_DEPTH_INPUT_IS_REVERSED")),
            IsEnabled(
                FindIniValue(ini, "RESHADE_DEPTH_INPUT_IS_UPSIDE_DOWN") ??
                FindDefinitionValue(definitions, "RESHADE_DEPTH_INPUT_IS_UPSIDE_DOWN")),
            definitions,
            SplitPathList(general.GetValueOrDefault("TextureSearchPaths")).ToArray(),
            general.GetValueOrDefault("IntermediateCachePath"),
            IsEnabled(general.GetValueOrDefault("SkipLoadingDisabledEffects")),
            activePreset?.Techniques.Count ?? 0);
    }

    private static IReadOnlyList<ReShadeAddonDescriptor> DiscoverAddons(
        GameInstanceId instance,
        string root,
        IReadOnlyDictionary<string, Dictionary<string, string>> ini,
        CancellationToken cancellationToken)
    {
        var disabled = SplitPathList(
                GetSection(ini, "ADDON").GetValueOrDefault("DisabledAddons"))
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var logRecords = ReadAddonLog(Path.Combine(root, "ReShade.log"));
        var candidates = EnumerateFilesSafe(root, "*.*", recurse: false)
            .Where(path => AddonExtensions.Contains(
                Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var result = new List<ReShadeAddonDescriptor>(candidates.Length);
        foreach (var path in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                var fileName = info.Name;
                var logRecord = logRecords.FirstOrDefault(record =>
                    record.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(record.Path).Equals(
                        fileName,
                        StringComparison.OrdinalIgnoreCase));
                var isDisabled = disabled.Contains(fileName) ||
                                 disabled.Contains(Path.GetFileNameWithoutExtension(fileName));
                var loaded = logRecord is not null;
                result.Add(new ReShadeAddonDescriptor(
                    $"{instance}:{path}",
                    instance,
                    logRecord?.Name ?? Path.GetFileNameWithoutExtension(fileName),
                    path,
                    fileName,
                    info.Length,
                    new DateTimeOffset(info.LastWriteTime),
                    ComputeSha256(path),
                    logRecord?.Version,
                    logRecord?.ApiVersion,
                    loaded,
                    isDisabled,
                    isDisabled
                        ? "配置中已停用"
                        : loaded
                            ? "最近日志已加载"
                            : "未确认加载",
                    loaded ? "ReShade.log + 本地文件" : "本地文件"));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // The next refresh can retry a file that changed during inspection.
            }
        }
        return result;
    }

    private static IReadOnlyList<AddonLogRecord> ReadAddonLog(string path)
    {
        if (!File.Exists(path))
        {
            return Array.Empty<AddonLogRecord>();
        }

        var result = new List<AddonLogRecord>();
        string? loadingPath = null;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var loadingMatch = LoadingAddonPattern.Match(line);
                if (loadingMatch.Success)
                {
                    loadingPath = loadingMatch.Groups["path"].Value;
                    continue;
                }

                var registeredMatch = RegisteredAddonPattern.Match(line);
                if (!registeredMatch.Success || string.IsNullOrWhiteSpace(loadingPath))
                {
                    continue;
                }

                int.TryParse(
                    registeredMatch.Groups["api"].Value,
                    out var apiVersion);
                result.Add(new AddonLogRecord(
                    loadingPath,
                    registeredMatch.Groups["name"].Value,
                    registeredMatch.Groups["version"].Value,
                    apiVersion));
                loadingPath = null;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<AddonLogRecord>();
        }
        return result;
    }

    private static string? FindIniValue(
        IReadOnlyDictionary<string, Dictionary<string, string>> ini,
        string key)
    {
        foreach (var section in ini.Values)
        {
            if (section.TryGetValue(key, out var value))
            {
                return value;
            }
        }
        return null;
    }

    private static string? FindDefinitionValue(
        IReadOnlyList<string> definitions,
        string key)
    {
        var match = definitions.FirstOrDefault(item =>
            item.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
        var separator = match?.IndexOf('=') ?? -1;
        return separator >= 0 ? match![(separator + 1)..] : null;
    }

    private static bool IsEnabled(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string ReadRawScreenshotPath(string configPath)
    {
        var ini = ReadIni(configPath);
        var section = GetSection(ini, "SCREENSHOT");
        return section.GetValueOrDefault("SavePath", string.Empty);
    }

    private static IReadOnlyList<string> DiscoverPresetPaths(
        string root,
        string? activePreset,
        string screenshotRoot,
        IReadOnlyDictionary<string, string> general,
        CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(activePreset) && File.Exists(activePreset))
        {
            paths.Add(activePreset);
        }

        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            root,
            Path.Combine(root, "ReShade"),
            Path.Combine(root, "reshade-presets"),
            Path.Combine(root, "reshade-shaders", "Presets"),
            screenshotRoot
        };
        if (!string.IsNullOrWhiteSpace(activePreset))
        {
            directories.Add(Path.GetDirectoryName(activePreset)!);
        }
        if (general.TryGetValue("PresetShortcutPaths", out var shortcutPaths))
        {
            foreach (var value in SplitPathList(shortcutPaths))
            {
                var resolved = ResolveConfiguredPath(root, value);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    directories.Add(resolved);
                }
            }
        }

        foreach (var directory in directories.Where(Directory.Exists))
        {
            foreach (var path in EnumerateFilesSafe(directory, "*.ini", recurse: false)
                         .Take(2000))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Path.GetFileName(path).Equals(
                        "ReShade.ini",
                        StringComparison.OrdinalIgnoreCase))
                {
                    paths.Add(Path.GetFullPath(path));
                }
            }
        }
        return paths.ToArray();
    }

    private static ReShadePresetDescriptor? ReadPreset(
        GameInstanceId instance,
        string root,
        string path,
        string? activePreset,
        IReadOnlySet<string> effectFiles)
    {
        try
        {
            string? techniquesLine = null;
            var hasEffectSection = false;
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (techniquesLine is null &&
                    line.StartsWith("Techniques=", StringComparison.OrdinalIgnoreCase))
                {
                    techniquesLine = line[(line.IndexOf('=') + 1)..];
                }
                if (line.StartsWith('[') &&
                    line.EndsWith(']') &&
                    line.Contains(".fx", StringComparison.OrdinalIgnoreCase))
                {
                    hasEffectSection = true;
                }
            }
            if (techniquesLine is null && !hasEffectSection)
            {
                return null;
            }

            var techniques = (techniquesLine ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries |
                            StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var requiredEffects = techniques
                .Select(item =>
                {
                    var separator = item.LastIndexOf('@');
                    return separator >= 0 ? item[(separator + 1)..].Trim() : string.Empty;
                })
                .Where(item => item.EndsWith(".fx", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var missing = requiredEffects
                .Where(effect => !effectFiles.Contains(effect))
                .ToArray();
            var info = new FileInfo(path);
            var directory = Path.GetDirectoryName(path)!;
            var stem = Path.GetFileNameWithoutExtension(path);
            var after = FindImageWithStem(directory, stem + " After") ??
                        FindImageWithStem(directory, stem);
            var beforeStem = stem.Contains(
                " After",
                StringComparison.OrdinalIgnoreCase)
                ? stem.Replace(
                    " After",
                    " Before",
                    StringComparison.OrdinalIgnoreCase)
                : stem + " Before";
            var before = FindImageWithStem(directory, beforeStem);
            return new ReShadePresetDescriptor(
                $"{instance}:{path}",
                instance,
                Path.GetFileNameWithoutExtension(path),
                path,
                info.Length,
                new DateTimeOffset(info.LastWriteTime),
                !string.IsNullOrWhiteSpace(activePreset) &&
                path.Equals(activePreset, StringComparison.OrdinalIgnoreCase),
                techniques,
                missing,
                after,
                before,
                IsWithin(path, root));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IReadOnlyList<ReShadeScreenshotDescriptor> DiscoverScreenshots(
        GameInstanceId instance,
        string screenshotRoot,
        IReadOnlyList<ReShadePresetDescriptor> presets,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(screenshotRoot))
        {
            return Array.Empty<ReShadeScreenshotDescriptor>();
        }

        var presetMap = presets
            .GroupBy(
                item => Path.GetFileNameWithoutExtension(item.Path),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        var images = EnumerateFilesSafe(screenshotRoot, "*.*", recurse: false)
            .Where(path => ImageExtensions.Contains(
                Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase))
            .Select(path => new FileInfo(path))
            .OrderByDescending(item => item.LastWriteTime)
            .Take(300)
            .ToArray();
        var result = new List<ReShadeScreenshotDescriptor>(images.Length);
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stem = Path.GetFileNameWithoutExtension(image.Name);
            var kind = stem.EndsWith(" Before", StringComparison.OrdinalIgnoreCase)
                ? "Before"
                : stem.EndsWith(" After", StringComparison.OrdinalIgnoreCase)
                    ? "After"
                    : "截图";
            var pairedStem = kind switch
            {
                "Before" => stem[..^" Before".Length] + " After",
                "After" => stem[..^" After".Length] + " Before",
                _ => string.Empty
            };
            var paired = string.IsNullOrWhiteSpace(pairedStem)
                ? null
                : FindImageWithStem(screenshotRoot, pairedStem);
            presetMap.TryGetValue(
                kind == "Before"
                    ? stem[..^" Before".Length] + " After"
                    : stem,
                out var preset);
            result.Add(new ReShadeScreenshotDescriptor(
                $"{instance}:{image.FullName}",
                instance,
                image.FullName,
                image.Name,
                image.Length,
                new DateTimeOffset(image.LastWriteTime),
                kind,
                paired,
                preset?.Path));
        }
        return result;
    }

    private static IReadOnlySet<string> BuildEffectFileIndex(
        IReadOnlyList<string> roots,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var path in EnumerateFilesSafe(root, "*.fx", recurse: true)
                         .Take(10000))
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(Path.GetFileName(path));
            }
        }
        return result;
    }

    private static IReadOnlyList<string> ResolveSearchRoots(
        string root,
        string? configured,
        string fallback)
    {
        var result = SplitPathList(configured)
            .Select(value => value
                .Replace("**", string.Empty)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Select(value => ResolveConfiguredPath(root, value))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToList();
        if (result.Count == 0)
        {
            result.Add(fallback);
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<string> SplitPathList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(
                new[] { ';', ',' },
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries);

    private static string? ResolveConfiguredPath(string root, string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var normalized = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'))
            .Replace('/', Path.DirectorySeparatorChar);
        try
        {
            return Path.GetFullPath(
                Path.IsPathRooted(normalized)
                    ? normalized
                    : Path.Combine(root, normalized));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static Dictionary<string, Dictionary<string, string>> ReadIni(string path)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(
            StringComparer.OrdinalIgnoreCase);
        var section = string.Empty;
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                if (!result.ContainsKey(section))
                {
                    result[section] = new Dictionary<string, string>(
                        StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }
            if (section.Length == 0 ||
                line.Length == 0 ||
                line.StartsWith(';') ||
                line.StartsWith('#'))
            {
                continue;
            }
            var separator = line.IndexOf('=');
            if (separator > 0)
            {
                result[section][line[..separator].Trim()] =
                    line[(separator + 1)..].Trim();
            }
        }
        return result;
    }

    private static IReadOnlyDictionary<string, string> GetSection(
        IReadOnlyDictionary<string, Dictionary<string, string>> ini,
        string section) =>
        ini.TryGetValue(section, out var values)
            ? values
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static string? FindImageWithStem(string directory, string stem)
    {
        foreach (var extension in ImageExtensions)
        {
            var path = Path.Combine(directory, stem + extension);
            if (File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    private static IEnumerable<string> EnumerateFilesSafe(
        string root,
        string pattern,
        bool recurse)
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
                        RecurseSubdirectories = recurse,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    })
                .ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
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

    private sealed record AddonLogRecord(
        string Path,
        string Name,
        string Version,
        int ApiVersion);
}
