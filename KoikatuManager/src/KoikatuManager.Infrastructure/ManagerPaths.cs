using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public static class ManagerPaths
{
    private static readonly object Gate = new();
    private static readonly Dictionary<GameInstanceId, string> InstanceRoots =
        BuildInitialRoots();
    private static string _profileRoot = ResolveProfileRoot();

    public static string ProfileRoot
    {
        get
        {
            lock (Gate)
            {
                return _profileRoot;
            }
        }
    }

    public static string ToolRoot => Path.Combine(AppContext.BaseDirectory, "Tools");
    public static bool IsPortable =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"));

    public static string GetInstanceRoot(GameInstanceId instance)
    {
        lock (Gate)
        {
            return InstanceRoots.TryGetValue(instance, out var root)
                ? root
                : throw new KeyNotFoundException(
                    $"Game instance '{instance}' is not configured.");
        }
    }

    public static bool TryGetInstanceRoot(
        GameInstanceId instance,
        out string root)
    {
        lock (Gate)
        {
            return InstanceRoots.TryGetValue(instance, out root!);
        }
    }

    public static IReadOnlyList<GameInstanceId> GetConfiguredInstanceIds()
    {
        lock (Gate)
        {
            return InstanceRoots.Keys.OrderBy(item => item).ToArray();
        }
    }

    public static void ConfigureInstanceRoot(GameInstanceId instance, string root)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (Gate)
        {
            InstanceRoots[instance] = fullRoot;
        }
    }

    public static void RemoveInstanceRoot(GameInstanceId instance)
    {
        lock (Gate)
        {
            InstanceRoots.Remove(instance);
        }
    }

    public static void ConfigureProfileRoot(string root)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (Gate)
        {
            _profileRoot = fullRoot;
        }
    }

    public static string GetInstanceConfigurationPath() =>
        Path.Combine(ProfileRoot, "Config", "instances-v1.json");

    public static string GetAutoRepairBaseRoot() =>
        Path.Combine(ProfileRoot, "AutoRepair");

    public static string GetAutoRepairRoot(GameInstanceId instance) =>
        Path.Combine(GetAutoRepairBaseRoot(), instance.ToString());

    public static string GetQuarantineRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "Quarantine", instance.ToString());

    public static string GetLibraryRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "Library", instance.ToString());

    public static string GetDownloadRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "Downloads", instance.ToString());

    public static string GetPluginUpdateRoot(GameInstanceId instance) =>
        Path.Combine(GetDownloadRoot(instance), "PluginUpdates");

    public static string GetBepInExKitRoot() =>
        Path.Combine(ToolRoot, "BepInExKit");

    public static string GetPluginAiRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "PluginAi", instance.ToString());

    public static string GetReShadeAiRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "ReShadeAi", instance.ToString());

    public static string GetStudioIncidentAiRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "StudioIncidentAi", instance.ToString());

    public static string GetRunAiRoot(GameInstanceId instance) =>
        Path.Combine(ProfileRoot, "RunAi", instance.ToString());

    public static string GetBridgeRoot(GameInstanceId instance) =>
        Path.Combine(
            GetInstanceRoot(instance),
            "BepInEx",
            "cache",
            "KoikatuManager",
            "Bridge");

    public static string GetRescueRoot(GameInstanceId instance) =>
        Path.Combine(
            GetInstanceRoot(instance),
            "UserData",
            "KoikatuManager",
            "Rescue");

    public static string GetMaintenanceRoot()
    {
        var configured = Environment.GetEnvironmentVariable("KOIKATU_MAINTENANCE_ROOT");
        if (!string.IsNullOrWhiteSpace(configured) &&
            File.Exists(Path.Combine(configured, "Invoke-KoikatuAutoRepair.ps1")))
        {
            return Path.GetFullPath(configured);
        }

        var bundled = Path.Combine(AppContext.BaseDirectory, "Tools");
        if (File.Exists(Path.Combine(bundled, "Invoke-KoikatuAutoRepair.ps1")))
        {
            return bundled;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Invoke-KoikatuAutoRepair.ps1")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Cannot locate the Koikatu maintenance tools directory.");
    }

    public static bool IsToolPath(string path)
    {
        var roots = new[]
        {
            ToolRoot,
            GetMaintenanceRoot()
        };
        return roots.Any(root => IsWithin(path, root));
    }

    private static Dictionary<GameInstanceId, string> BuildInitialRoots()
    {
        var roots = new Dictionary<GameInstanceId, string>();
        AddEnvironmentRoot(
            roots,
            GameInstanceId.Legacy,
            "KOIKATU_LEGACY_ROOT",
            "legacy");
        AddEnvironmentRoot(
            roots,
            GameInstanceId.HF4,
            "KOIKATU_HF4_ROOT",
            "hf4");
        return roots;
    }

    private static void AddEnvironmentRoot(
        IDictionary<GameInstanceId, string> roots,
        GameInstanceId id,
        string environmentName,
        string fallbackSlot)
    {
        var configured = Environment.GetEnvironmentVariable(environmentName);
        roots[id] = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppContext.BaseDirectory, ".unconfigured", fallbackSlot)
            : Path.GetFullPath(configured);
    }

    private static string ResolveProfileRoot()
    {
        var configured = Environment.GetEnvironmentVariable("KOIKATU_PROFILE_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        if (IsPortable)
        {
            return Path.Combine(AppContext.BaseDirectory, "Data");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoikatuManager",
            "Data");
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
