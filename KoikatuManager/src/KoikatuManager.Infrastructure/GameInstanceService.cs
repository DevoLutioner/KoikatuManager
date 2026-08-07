using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class GameInstanceService : IGameInstanceService
{
    private const int ConfigurationSchemaVersion = 2;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly IReadOnlySet<string> DiscoverySkipDirectories =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$Recycle.Bin",
            "System Volume Information",
            "Windows",
            "Program Files",
            "Program Files (x86)",
            "ProgramData",
            "AppData",
            "BepInEx",
            "mods",
            "UserData",
            "Koikatu_Data",
            "CharaStudio_Data",
            ".git",
            "node_modules"
        };
    private readonly object _gate = new();
    private readonly Dictionary<GameInstanceId, GameInstanceDescriptor> _cache = new();
    private readonly Dictionary<GameInstanceId, GameInstanceConfiguration> _configurations = new();
    private readonly string _configurationPath;

    public GameInstanceService(string? configurationPath = null)
    {
        _configurationPath = configurationPath ?? ManagerPaths.GetInstanceConfigurationPath();
        if (!File.Exists(_configurationPath))
        {
            if (ManagerPaths.TryGetInstanceRoot(
                    GameInstanceId.Legacy,
                    out var legacyRoot) &&
                Directory.Exists(legacyRoot))
            {
                AddDefaultConfiguration(
                    GameInstanceId.Legacy,
                    "Legacy",
                    legacyRoot);
            }
            if (ManagerPaths.TryGetInstanceRoot(
                    GameInstanceId.HF4,
                    out var hf4Root) &&
                Directory.Exists(hf4Root))
            {
                AddDefaultConfiguration(
                    GameInstanceId.HF4,
                    "HF4",
                    hf4Root);
            }
        }
        LoadConfiguration();
        if (_configurations.Count == 0)
        {
            AddDefaultConfiguration(
                GameInstanceId.Legacy,
                "未配置实例",
                AppContext.BaseDirectory);
        }
        ApplyFastLocalDiscovery();
        foreach (var id in _configurations.Keys)
        {
            _cache[id] = BuildDescriptor(id);
        }
    }

    public string ConfigurationPath => _configurationPath;
    public string ProfileRoot => ManagerPaths.ProfileRoot;

    public GameInstanceDescriptor Get(GameInstanceId id)
    {
        lock (_gate)
        {
            return _cache.TryGetValue(id, out var descriptor)
                ? descriptor
                : throw new KeyNotFoundException(
                    $"Game instance '{id}' is not configured.");
        }
    }

    public IReadOnlyList<GameInstanceDescriptor> GetAll()
    {
        lock (_gate)
        {
            return _cache.Values.OrderBy(item => item.Id).ToArray();
        }
    }

    public Task<GameInstanceDescriptor> RefreshAsync(GameInstanceId id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = BuildDescriptor(id);
        lock (_gate)
        {
            _cache[id] = descriptor;
        }

        return Task.FromResult(descriptor);
    }

    public Task<IReadOnlyList<GamePackCandidate>> DiscoverAsync(
        IReadOnlyList<string>? additionalSearchRoots,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => DiscoverCore(additionalSearchRoots, progress, cancellationToken),
            cancellationToken);

    public async Task<GameInstanceDescriptor> ConfigureAsync(
        GameInstanceId id,
        string rootPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = AnalyzeCandidate(rootPath);
        if (candidate is null || candidate.ConfidenceScore < 7)
        {
            throw new InvalidOperationException(
                "所选目录不像有效的 Koikatu 整合包根目录；至少需要 CharaStudio.exe 或 Koikatu.exe 以及游戏数据目录。");
        }

        ManagerPaths.ConfigureInstanceRoot(id, candidate.RootPath);
        lock (_gate)
        {
            if (!_configurations.TryGetValue(id, out var current))
            {
                throw new KeyNotFoundException(
                    $"Game instance '{id}' is not configured.");
            }

            _configurations[id] = current with { RootPath = candidate.RootPath };
        }
        var descriptor = BuildDescriptor(id);
        lock (_gate)
        {
            _cache[id] = descriptor;
        }
        await SaveConfigurationAsync(cancellationToken).ConfigureAwait(false);
        return descriptor;
    }

    public async Task<GameInstanceDescriptor> AddAsync(
        string rootPath,
        string? displayName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = AnalyzeCandidate(rootPath);
        if (candidate is null || candidate.ConfidenceScore < 7)
        {
            throw new InvalidOperationException(
                "所选目录不是有效的 Koikatu 整合包根目录；至少需要 CharaStudio.exe 或 Koikatu.exe 以及游戏数据目录。");
        }

        lock (_gate)
        {
            var existing = _configurations.Values.FirstOrDefault(item =>
                item.RootPath.Equals(
                    candidate.RootPath,
                    StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return _cache[existing.Id];
            }
        }

        GameInstanceId id;
        lock (_gate)
        {
            id = _configurations.Count == 1 &&
                 AnalyzeCandidate(_configurations.Values.Single().RootPath) is null
                ? _configurations.Keys.Single()
                : GameInstanceId.CreateCustom();
        }
        var configuration = new GameInstanceConfiguration(
            id,
            string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
            candidate.RootPath,
            new InstanceContentPathOverrides());
        ManagerPaths.ConfigureInstanceRoot(id, candidate.RootPath);
        var descriptor = BuildDescriptor(id, configuration);
        lock (_gate)
        {
            _configurations[id] = configuration;
            _cache[id] = descriptor;
        }

        await SaveConfigurationAsync(cancellationToken).ConfigureAwait(false);
        return descriptor;
    }

    public async Task RemoveAsync(
        GameInstanceId id,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_configurations.Count <= 1)
            {
                throw new InvalidOperationException("管理器至少需要保留一个游戏实例。");
            }

            if (!_configurations.Remove(id))
            {
                return;
            }

            _cache.Remove(id);
            ManagerPaths.RemoveInstanceRoot(id);
        }

        await SaveConfigurationAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameInstanceDescriptor> ConfigureContentPathAsync(
        GameInstanceId id,
        InstanceContentPathKind kind,
        string? path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            normalized = Path.GetFullPath(path)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(normalized))
            {
                throw new DirectoryNotFoundException(
                    $"所选分析目录不存在：{normalized}");
            }
        }

        lock (_gate)
        {
            if (!_configurations.TryGetValue(id, out var current))
            {
                throw new KeyNotFoundException(
                    $"Game instance '{id}' is not configured.");
            }

            var paths = kind switch
            {
                InstanceContentPathKind.FemaleCharacters =>
                    current.Paths with { FemaleCharacters = normalized },
                InstanceContentPathKind.MaleCharacters =>
                    current.Paths with { MaleCharacters = normalized },
                InstanceContentPathKind.StudioScenes =>
                    current.Paths with { StudioScenes = normalized },
                InstanceContentPathKind.Plugins =>
                    current.Paths with { Plugins = normalized },
                InstanceContentPathKind.Mods =>
                    current.Paths with { Mods = normalized },
                InstanceContentPathKind.ReShade =>
                    current.Paths with { ReShade = normalized },
                InstanceContentPathKind.ReShadeScreenshots =>
                    current.Paths with { ReShadeScreenshots = normalized },
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            _configurations[id] = current with { Paths = paths };
        }

        var descriptor = BuildDescriptor(id);
        lock (_gate)
        {
            _cache[id] = descriptor;
        }
        await SaveConfigurationAsync(cancellationToken).ConfigureAwait(false);
        return descriptor;
    }

    public GameInstanceDescriptor? GetAlternative(GameInstanceId id)
    {
        lock (_gate)
        {
            return _cache.Values
                .Where(item => item.Id != id && item.IsAvailable)
                .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
    }

    public bool IsPathAllowed(GameInstanceId id, string path, bool allowUserData = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(path);
        var descriptor = Get(id);
        var allowedRoots = new List<string>
        {
            descriptor.RootPath,
            ManagerPaths.GetAutoRepairRoot(id),
            ManagerPaths.GetQuarantineRoot(id),
            ManagerPaths.GetLibraryRoot(id),
            ManagerPaths.GetDownloadRoot(id),
            ManagerPaths.GetBridgeRoot(id),
            ManagerPaths.GetRescueRoot(id),
            ManagerPaths.ToolRoot
        };
        try
        {
            allowedRoots.Add(ManagerPaths.GetMaintenanceRoot());
        }
        catch (DirectoryNotFoundException)
        {
            // A copied package can still inspect an instance before optional tools are restored.
        }
        allowedRoots.AddRange(descriptor.ModRoots);
        if (descriptor.ContentPaths is not null)
        {
            allowedRoots.AddRange(new[]
            {
                descriptor.ContentPaths.FemaleCharacters,
                descriptor.ContentPaths.MaleCharacters,
                descriptor.ContentPaths.StudioScenes,
                descriptor.ContentPaths.Plugins,
                descriptor.ContentPaths.ReShade,
                descriptor.ContentPaths.ReShadeScreenshots
            });
        }

        if (!allowedRoots.Any(root => IsWithin(fullPath, root)))
        {
            return false;
        }

        var userDataRoots = new[]
        {
            Path.Combine(descriptor.RootPath, "UserData"),
            descriptor.ContentPaths?.FemaleCharacters,
            descriptor.ContentPaths?.MaleCharacters,
            descriptor.ContentPaths?.StudioScenes
        }.Where(item => !string.IsNullOrWhiteSpace(item)).Cast<string>();
        return allowUserData ||
               !userDataRoots.Any(root => IsWithin(fullPath, root));
    }

    public bool IsGameRunning(GameInstanceId id)
    {
        var descriptor = Get(id);
        var root = Path.GetFullPath(descriptor.RootPath).TrimEnd(Path.DirectorySeparatorChar) +
                   Path.DirectorySeparatorChar;
        foreach (var processName in new[] { "Koikatu", "KoikatuVR", "CharaStudio", "InitSetting", "InitSettingCN" })
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    var processPath = TryGetProcessPath(process);
                    if (!string.IsNullOrWhiteSpace(processPath) &&
                        Path.GetFullPath(processPath).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (string.IsNullOrWhiteSpace(processPath) &&
                        HasRecentLogActivity(descriptor, process))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string? TryGetProcessPath(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(path))
            {
                return path;
            }
        }
        catch
        {
            // A higher-integrity game may reject MainModule; use the limited query API.
        }

        const uint processQueryLimitedInformation = 0x1000;
        var handle = OpenProcess(processQueryLimitedInformation, false, process.Id);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var capacity = 32768;
            var buffer = new StringBuilder(capacity);
            return QueryFullProcessImageName(handle, 0, buffer, ref capacity)
                ? buffer.ToString()
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool HasRecentLogActivity(
        GameInstanceDescriptor descriptor,
        Process process)
    {
        DateTime processStartUtc;
        try
        {
            processStartUtc = process.StartTime.ToUniversalTime();
        }
        catch
        {
            return false;
        }

        var candidates = new[]
        {
            Path.Combine(descriptor.BepInExPath, "LogOutput.log"),
            Path.Combine(descriptor.RootPath, "output_log.txt")
        };
        return candidates.Any(path =>
        {
            try
            {
                return File.Exists(path) &&
                       File.GetLastWriteTimeUtc(path) >= processStartUtc.AddMinutes(-2);
            }
            catch
            {
                return false;
            }
        });
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess,
        bool inheritHandle,
        int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr processHandle,
        uint flags,
        StringBuilder executablePath,
        ref int capacity);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private GameInstanceDescriptor BuildDescriptor(
        GameInstanceId id,
        GameInstanceConfiguration? suppliedConfiguration = null)
    {
        GameInstanceConfiguration configuration;
        lock (_gate)
        {
            configuration = suppliedConfiguration ??
                            (_configurations.TryGetValue(id, out var existing)
                                ? existing
                                : throw new KeyNotFoundException(
                                    $"Game instance '{id}' is not configured."));
        }

        var root = configuration.RootPath;
        var bepinex = Path.Combine(root, "BepInEx");
        var warnings = new List<string>();
        var executables = new Dictionary<GameApplication, string>
        {
            [GameApplication.Studio] = Path.Combine(root, "CharaStudio.exe"),
            [GameApplication.Game] = Path.Combine(root, "Koikatu.exe"),
            [GameApplication.VR] = Path.Combine(root, "KoikatuVR.exe")
        };

        if (!Directory.Exists(root))
        {
            warnings.Add("游戏根目录不存在。");
        }

        if (!Directory.Exists(bepinex))
        {
            warnings.Add("BepInEx 目录不存在。");
        }

        foreach (var missing in executables.Where(item => !File.Exists(item.Value)))
        {
            warnings.Add($"{missing.Key} 可执行文件不存在。");
        }

        var logs = new[]
            {
                Path.Combine(bepinex, "LogOutput.log"),
                Path.Combine(root, "output_log.txt"),
                Path.Combine(root, "Koikatu_Data", "output_log.txt"),
                Path.Combine(root, "CharaStudio_Data", "output_log.txt")
            }
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var modRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuration.Paths.Mods) &&
            Directory.Exists(configuration.Paths.Mods))
        {
            modRoots.Add(Path.GetFullPath(configuration.Paths.Mods));
        }
        var defaultMods = Path.Combine(root, "mods");
        if (Directory.Exists(defaultMods))
        {
            modRoots.Add(defaultMods);
        }

        var sideLoaderConfig = Path.Combine(bepinex, "config", "com.bepis.bepinex.sideloader.cfg");
        if (File.Exists(sideLoaderConfig))
        {
            foreach (var line in File.ReadLines(sideLoaderConfig))
            {
                const string prefix = "Additional mods directory =";
                if (!line.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var configuredPath = line[(line.IndexOf('=') + 1)..].Trim()
                    .Trim('"');
                if (!string.IsNullOrWhiteSpace(configuredPath))
                {
                    var resolved = Path.IsPathRooted(configuredPath)
                        ? Path.GetFullPath(configuredPath)
                        : Path.GetFullPath(Path.Combine(root, configuredPath));
                    if (Directory.Exists(resolved))
                    {
                        modRoots.Add(resolved);
                    }
                }
            }
        }

        var identity = AnalyzeCandidate(root);
        var slot = !string.IsNullOrWhiteSpace(configuration.DisplayName)
            ? configuration.DisplayName
            : id == GameInstanceId.Legacy
                ? "Legacy"
                : id == GameInstanceId.HF4
                    ? "HF4"
                    : "自定义实例";
        var flavor = identity?.Flavor switch
        {
            GamePackFlavor.HfPatch => "HF Patch",
            GamePackFlavor.Legacy => "Koikatu",
            _ => "未识别"
        };
        var identityLabel = string.IsNullOrWhiteSpace(identity?.PackVersion)
            ? flavor
            : identity.PackVersion.Contains(
                flavor,
                StringComparison.OrdinalIgnoreCase)
                ? identity.PackVersion
                : $"{flavor} {identity.PackVersion}";
        var distinctModRoots = modRoots
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var contentPaths = new InstanceContentPaths(
            ResolveContentPath(
                configuration.Paths.FemaleCharacters,
                Path.Combine(root, "UserData", "chara", "female")),
            ResolveContentPath(
                configuration.Paths.MaleCharacters,
                Path.Combine(root, "UserData", "chara", "male")),
            ResolveContentPath(
                configuration.Paths.StudioScenes,
                Path.Combine(root, "UserData", "studio", "scene")),
            ResolveContentPath(
                configuration.Paths.Plugins,
                Path.Combine(bepinex, "plugins")),
            distinctModRoots,
            ResolveContentPath(configuration.Paths.ReShade, root),
            ResolveContentPath(
                configuration.Paths.ReShadeScreenshots,
                Path.Combine(root, "ReShade", "Screenshots")));
        return new GameInstanceDescriptor(
            id,
            $"{slot} · {identityLabel} · {root}",
            root,
            bepinex,
            logs,
            distinctModRoots,
            executables,
            Directory.Exists(root) && File.Exists(executables[GameApplication.Studio]),
            warnings,
            contentPaths);
    }

    private static string ResolveContentPath(string? configured, string fallback) =>
        string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(fallback)
            : Path.GetFullPath(configured);

    private void LoadConfiguration()
    {
        if (!File.Exists(_configurationPath))
        {
            return;
        }

        try
        {
            var configuration = JsonSerializer.Deserialize<GameInstancePathConfiguration>(
                File.ReadAllText(_configurationPath, Encoding.UTF8),
                JsonOptions);
            if (configuration is null ||
                configuration.SchemaVersion > ConfigurationSchemaVersion)
            {
                return;
            }

            if (configuration.SchemaVersion >= 2 &&
                configuration.Instances is { Count: > 0 })
            {
                _configurations.Clear();
                foreach (var item in configuration.Instances)
                {
                    if (string.IsNullOrWhiteSpace(item.RootPath))
                    {
                        continue;
                    }

                    var normalized = Path.GetFullPath(item.RootPath)
                        .TrimEnd(
                            Path.DirectorySeparatorChar,
                            Path.AltDirectorySeparatorChar);
                    var normalizedItem = item with
                    {
                        RootPath = normalized,
                        Paths = item.Paths ?? new InstanceContentPathOverrides()
                    };
                    _configurations[item.Id] = normalizedItem;
                    ManagerPaths.ConfigureInstanceRoot(item.Id, normalized);
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(configuration.LegacyRoot))
                {
                    AddDefaultConfiguration(
                        GameInstanceId.Legacy,
                        "Legacy",
                        configuration.LegacyRoot);
                }
                if (!string.IsNullOrWhiteSpace(configuration.Hf4Root))
                {
                    AddDefaultConfiguration(
                        GameInstanceId.HF4,
                        "HF4",
                        configuration.Hf4Root);
                }
            }

            if (_configurations.Count == 0)
            {
                AddDefaultConfiguration(
                    GameInstanceId.Legacy,
                    "未配置实例",
                    AppContext.BaseDirectory);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException)
        {
            // A malformed portable config is ignored; the UI can discover or bind roots again.
        }
    }

    private void ApplyFastLocalDiscovery()
    {
        var currentRoots = _configurations.Values
            .ToDictionary(item => item.Id, item => item.RootPath);
        if (currentRoots.Values.All(path => AnalyzeCandidate(path) is not null))
        {
            return;
        }

        var candidates = new List<GamePackCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; current is not null && depth < 5; depth++, current = current.Parent)
        {
            AddCandidate(current.FullName, candidates, seen);
            foreach (var child in EnumerateDirectoriesSafe(current.FullName).Take(40))
            {
                AddCandidate(child, candidates, seen);
            }
        }

        AssignMissingSlots(candidates, persist: false);
    }

    private IReadOnlyList<GamePackCandidate> DiscoverCore(
        IReadOnlyList<string>? additionalSearchRoots,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var results = new List<GamePackCandidate>();
        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, int Depth)>();
        foreach (var seed in GetDiscoverySeeds(additionalSearchRoots))
        {
            if (Directory.Exists(seed))
            {
                queue.Enqueue((Path.GetFullPath(seed), 0));
            }
        }

        var inspected = 0;
        const int maximumDirectories = 30000;
        while (queue.Count > 0 && inspected < maximumDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, depth) = queue.Dequeue();
            if (!visited.Add(path))
            {
                continue;
            }

            inspected++;
            var candidate = AnalyzeCandidate(path);
            if (candidate is not null)
            {
                if (seenCandidates.Add(candidate.RootPath))
                {
                    results.Add(candidate);
                    progress?.Report(new ScanProgressEvent(
                        GetProgressInstance(),
                        $"发现整合包：{candidate.DisplayName}",
                        null));
                }
                continue;
            }

            if (depth >= 5)
            {
                continue;
            }

            foreach (var child in EnumerateDirectoriesSafe(path))
            {
                var name = Path.GetFileName(child);
                if (!DiscoverySkipDirectories.Contains(name) &&
                    !name.StartsWith('$'))
                {
                    queue.Enqueue((child, depth + 1));
                }
            }

            if (inspected % 250 == 0)
            {
                progress?.Report(new ScanProgressEvent(
                    GetProgressInstance(),
                    $"正在发现整合包…已检查 {inspected:N0} 个目录",
                    Math.Min(95, inspected * 95 / maximumDirectories)));
            }
        }

        progress?.Report(new ScanProgressEvent(
            GetProgressInstance(),
            $"整合包发现完成：{results.Count:N0} 个候选。",
            100));
        return results
            .OrderByDescending(item => item.ConfidenceScore)
            .ThenByDescending(item => item.Flavor == GamePackFlavor.HfPatch)
            .ThenBy(item => item.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<string> GetDiscoverySeeds(
        IReadOnlyList<string>? additionalSearchRoots)
    {
        if (additionalSearchRoots is { Count: > 0 })
        {
            return additionalSearchRoots
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        var seeds = new List<string>
        {
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads")
        };
        seeds.AddRange(
            ManagerPaths.GetConfiguredInstanceIds()
                .Select(ManagerPaths.GetInstanceRoot));
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable)
                {
                    seeds.Add(drive.RootDirectory.FullName);
                }
            }
            catch (IOException)
            {
            }
        }

        return seeds
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private void AssignMissingSlots(
        IReadOnlyList<GamePackCandidate> candidates,
        bool persist)
    {
        var used = new HashSet<string>(
            _configurations.Values
                .Select(item => item.RootPath)
                .Where(Directory.Exists),
            StringComparer.OrdinalIgnoreCase);
        foreach (var id in new[] { GameInstanceId.Legacy, GameInstanceId.HF4 }
                     .Where(_configurations.ContainsKey))
        {
            if (AnalyzeCandidate(_configurations[id].RootPath) is not null)
            {
                continue;
            }

            var preferredFlavor = id == GameInstanceId.HF4
                ? GamePackFlavor.HfPatch
                : GamePackFlavor.Legacy;
            var candidate = candidates
                                .Where(item => !used.Contains(item.RootPath))
                                .OrderByDescending(item => item.Flavor == preferredFlavor)
                                .ThenByDescending(item => item.ConfidenceScore)
                                .FirstOrDefault();
            if (candidate is null)
            {
                continue;
            }

            ManagerPaths.ConfigureInstanceRoot(id, candidate.RootPath);
            _configurations[id] = _configurations[id] with
            {
                RootPath = candidate.RootPath
            };
            used.Add(candidate.RootPath);
        }

        if (persist)
        {
            SaveConfigurationAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    private async Task SaveConfigurationAsync(CancellationToken cancellationToken)
    {
        GameInstanceConfiguration[] instances;
        lock (_gate)
        {
            instances = _configurations.Values
                .OrderBy(item => item.Id)
                .ToArray();
        }
        var configuration = new GameInstancePathConfiguration(
            ConfigurationSchemaVersion,
            instances.FirstOrDefault(item => item.Id == GameInstanceId.Legacy)?.RootPath,
            instances.FirstOrDefault(item => item.Id == GameInstanceId.HF4)?.RootPath,
            DateTimeOffset.Now,
            instances);
        var directory = Path.GetDirectoryName(_configurationPath)
                        ?? throw new InvalidOperationException(
                            "实例配置路径没有父目录。");
        Directory.CreateDirectory(directory);
        var temporary = _configurationPath + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(configuration, JsonOptions),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporary, _configurationPath, true);
    }

    private void AddDefaultConfiguration(
        GameInstanceId id,
        string displayName,
        string rootPath)
    {
        var root = Path.GetFullPath(rootPath)
            .TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        var configuration = new GameInstanceConfiguration(
            id,
            displayName,
            root,
            new InstanceContentPathOverrides());
        _configurations[id] = configuration;
        ManagerPaths.ConfigureInstanceRoot(id, root);
    }

    private GameInstanceId GetProgressInstance()
    {
        lock (_gate)
        {
            return _configurations.Keys.First();
        }
    }

    private static GamePackCandidate? AnalyzeCandidate(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return null;
        }

        string root;
        try
        {
            root = Path.GetFullPath(rootPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var evidence = new List<string>();
        var applications = new HashSet<GameApplication>();
        var score = 0;
        void DetectExecutable(GameApplication application, string fileName, int points)
        {
            if (File.Exists(Path.Combine(root, fileName)))
            {
                applications.Add(application);
                evidence.Add(fileName);
                score += points;
            }
        }

        DetectExecutable(GameApplication.Studio, "CharaStudio.exe", 5);
        DetectExecutable(GameApplication.Game, "Koikatu.exe", 4);
        DetectExecutable(GameApplication.VR, "KoikatuVR.exe", 1);
        if (applications.Count == 0)
        {
            return null;
        }

        var hasGameData = Directory.Exists(Path.Combine(root, "Koikatu_Data")) ||
                          Directory.Exists(Path.Combine(root, "CharaStudio_Data"));
        if (hasGameData)
        {
            score += 3;
            evidence.Add("Unity 游戏数据");
        }
        var hasBepInEx = Directory.Exists(Path.Combine(root, "BepInEx"));
        if (hasBepInEx)
        {
            score += 3;
            evidence.Add("BepInEx");
        }
        var hasUserData = Directory.Exists(Path.Combine(root, "UserData"));
        if (hasUserData)
        {
            score += 2;
            evidence.Add("UserData");
        }
        var hasMods = Directory.Exists(Path.Combine(root, "mods"));
        if (hasMods)
        {
            score++;
            evidence.Add("mods");
        }

        var flavor = GamePackFlavor.Legacy;
        string? packVersion = null;
        foreach (var versionName in new[] { "version", "version.txt", "HF_Patch.version" })
        {
            var path = Path.Combine(root, versionName);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var line = File.ReadLines(path).FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(line))
                {
                    packVersion = line;
                    if (line.Contains("HF Patch", StringComparison.OrdinalIgnoreCase))
                    {
                        flavor = GamePackFlavor.HfPatch;
                        score += 3;
                        evidence.Add(line);
                    }
                }
            }
            catch (IOException)
            {
            }
        }

        if (flavor != GamePackFlavor.HfPatch &&
            root.Contains("HF Patch", StringComparison.OrdinalIgnoreCase))
        {
            flavor = GamePackFlavor.HfPatch;
            evidence.Add("路径包含 HF Patch");
        }

        var flavorLabel = flavor == GamePackFlavor.HfPatch ? "HF Patch" : "Koikatu";
        var packLabel = string.IsNullOrWhiteSpace(packVersion)
            ? flavorLabel
            : packVersion.Contains(
                flavorLabel,
                StringComparison.OrdinalIgnoreCase)
                ? packVersion
                : $"{flavorLabel} · {packVersion}";
        return new GamePackCandidate(
            root,
            $"{packLabel} · {root}",
            flavor,
            packVersion,
            score,
            applications,
            hasBepInEx,
            hasUserData,
            hasMods,
            evidence);
    }

    private static void AddCandidate(
        string path,
        ICollection<GamePackCandidate> destination,
        ISet<string> seen)
    {
        var candidate = AnalyzeCandidate(path);
        if (candidate is not null && seen.Add(candidate.RootPath))
        {
            destination.Add(candidate);
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                DirectoryNotFoundException)
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsWithin(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
