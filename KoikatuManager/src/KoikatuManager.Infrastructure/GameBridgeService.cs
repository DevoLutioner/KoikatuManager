using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class GameBridgeService(
    IGameInstanceService instances) : IGameBridgeService
{
    public const string AdapterVersion = "2.6.0";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<BridgeInstallationStatus> GetInstallationStatusAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureInstanceMarkerAsync(instance, cancellationToken)
            .ConfigureAwait(false);
        var source = GetBuiltBridgePath();
        var installed = GetInstalledBridgePath(instance);
        var sourceExists = File.Exists(source);
        var installedExists = File.Exists(installed);
        var isCurrent = sourceExists &&
                        installedExists &&
                        HasExpectedVersion(installed);
        var status = !sourceExists
            ? "桥接 DLL 尚未构建。"
            : isCurrent
                ? "正式版急救桥接已安装；启动游戏后会更新实时数据与保护心跳。"
                : installedExists
                    ? "已安装旧版桥接；请更新以启用急救检查点与事故记录。"
                : "桥接已构建但尚未安装到此游戏实例。";
        return new BridgeInstallationStatus(
            instance,
            sourceExists,
            installedExists,
            source,
            installed,
            status,
            isCurrent);
    }

    /// <summary>
    /// Writes the manager's exact instance ID into the game-side bridge root.
    /// The bridge reads this marker on startup and reports it in snapshots,
    /// so any instance ID (legacy, hf4, pack-... or a custom one) is matched
    /// exactly instead of relying on the Legacy/HF4 folder heuristic.
    /// </summary>
    public Task EnsureInstanceMarkerAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = ManagerPaths.GetBridgeRoot(instance);
        var markerPath = Path.Combine(root, "instance-id.txt");
        var expected = instance.ToString();
        try
        {
            if (File.Exists(markerPath) &&
                string.Equals(
                    File.ReadAllText(markerPath).Trim(),
                    expected,
                    StringComparison.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }

            Directory.CreateDirectory(root);
            File.WriteAllText(
                markerPath,
                expected,
                new UTF8Encoding(false));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException)
        {
            // The marker is best-effort; snapshot alias matching below still
            // keeps Legacy/HF4 instances working without it.
        }

        return Task.CompletedTask;
    }

    public OperationPlan BuildInstallPlan(GameInstanceId instance)
    {
        var source = GetBuiltBridgePath();
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("桥接 DLL 尚未构建。", source);
        }

        var installed = GetInstalledBridgePath(instance);
        var step = File.Exists(installed)
            ? new OperationStep(
                "replace-game-bridge",
                OperationKind.ReplaceFile,
                installed,
                source,
                "更新 Koikatu Manager 内置实时桥接",
                DestinationInstance: instance,
                SourceInstance: instance)
            : new OperationStep(
                "install-game-bridge",
                OperationKind.CopyFile,
                source,
                installed,
                "安装 Koikatu Manager 内置实时桥接",
                DestinationInstance: instance,
                SourceInstance: instance);
        return new OperationPlan(
            $"bridge-install-{instance}-{Guid.NewGuid():N}",
            instance,
            "runtime-monitor",
            "安装实时监控桥接",
            RiskLevel.Medium,
            true,
            true,
            true,
            new[] { step });
    }

    public async Task<BridgeRuntimeSnapshot?> ReadSnapshotAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken,
        string? processName = null)
    {
        var root = ManagerPaths.GetBridgeRoot(instance);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(processName))
        {
            candidates.Add(Path.Combine(root, $"snapshot-{processName}.json"));
            candidates.Add(Path.Combine(root, "snapshot.json"));
        }
        else
        {
            candidates.Add(Path.Combine(root, "snapshot.json"));
            try
            {
                candidates.AddRange(
                    Directory.EnumerateFiles(root, "snapshot-*.json")
                        .OrderByDescending(path => File.GetLastWriteTimeUtc(path)));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // The legacy file is still a valid fallback.
            }
        }

        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var snapshot = await JsonSerializer.DeserializeAsync<BridgeRuntimeSnapshot>(
                        stream,
                        JsonOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (snapshot is not null &&
                    SnapshotInstanceMatches(instance, snapshot.Instance))
                {
                    return snapshot;
                }
            }
            catch (IOException)
            {
                // Try the next candidate.
            }
            catch (JsonException)
            {
                // Try the next candidate.
            }
        }

        return null;
    }

    public async Task<string> SendCommandAsync(
        GameInstanceId instance,
        BridgeCommandKind command,
        CancellationToken cancellationToken,
        string? targetProcessName = null)
    {
        if (command is not (
            BridgeCommandKind.CaptureSnapshot or
            BridgeCommandKind.CollectGarbage or
            BridgeCommandKind.UnloadUnusedAssets or
            BridgeCommandKind.AutoCleanup or
            BridgeCommandKind.CreateRescueCheckpoint))
        {
            throw new InvalidOperationException("不支持的桥接命令。");
        }

        if (!instances.IsGameRunning(instance))
        {
            throw new InvalidOperationException("所选游戏实例当前没有运行。");
        }

        var normalizedProcessName = string.IsNullOrWhiteSpace(targetProcessName)
            ? null
            : targetProcessName.Trim().Replace(
                ".exe",
                string.Empty,
                StringComparison.OrdinalIgnoreCase);
        if (normalizedProcessName is not null &&
            normalizedProcessName is not (
                "Koikatu" or "KoikatuVR" or "CharaStudio"))
        {
            throw new InvalidOperationException(
                $"不支持的桥接目标进程：{normalizedProcessName}");
        }

        var root = ManagerPaths.GetBridgeRoot(instance);
        Directory.CreateDirectory(root);
        var path = Path.Combine(
            root,
            normalizedProcessName is null
                ? "command.json"
                : $"command-{normalizedProcessName}.json");
        if (File.Exists(path))
        {
            throw new InvalidOperationException("上一条桥接命令仍在等待游戏处理。");
        }

        var id = Guid.NewGuid().ToString("N");
        var request = new BridgeCommand(1, id, command, DateTimeOffset.Now);
        var temporary = path + "." + id + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(request, JsonOptions),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporary, path, false);
        return id;
    }

    private static bool HasExpectedVersion(string path)
    {
        try
        {
            var installedText = FileVersionInfo.GetVersionInfo(path).FileVersion;
            return Version.TryParse(installedText, out var installed) &&
                   Version.TryParse(AdapterVersion, out var expected) &&
                   installed.Major == expected.Major &&
                   installed.Minor == expected.Minor &&
                   installed.Build == expected.Build;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                ArgumentException)
        {
            return false;
        }
    }

    private static bool SnapshotInstanceMatches(
        GameInstanceId instance,
        GameInstanceId snapshotInstance)
    {
        if (string.Equals(
                snapshotInstance.ToString(),
                instance.ToString(),
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Fallback for older bridges without marker support: accept the
        // Legacy/HF4 aliases only when they match this instance's game root.
        var root = ManagerPaths.GetInstanceRoot(instance);
        var hfPatchRoot = IsHfPatchRoot(root);
        if (string.Equals(
                snapshotInstance.ToString(),
                "legacy",
                StringComparison.OrdinalIgnoreCase))
        {
            return !hfPatchRoot;
        }

        return string.Equals(
                   snapshotInstance.ToString(),
                   "hf4",
                   StringComparison.OrdinalIgnoreCase) &&
               hfPatchRoot;
    }

    private static bool IsHfPatchRoot(string root)
    {
        try
        {
            string versionPath = Path.Combine(root, "version");
            if (File.Exists(versionPath) &&
                File.ReadAllText(versionPath).IndexOf(
                    "HF Patch",
                    StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
        }

        return root.IndexOf(
            "HF Patch",
            StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string GetBuiltBridgePath()
    {
        var bundled = Path.Combine(
            AppContext.BaseDirectory,
            "Tools",
            "KoikatuManager.Bridge.dll");
        if (File.Exists(bundled))
        {
            return bundled;
        }

        return Path.Combine(
            ManagerPaths.GetMaintenanceRoot(),
            "KoikatuManager",
            "bridge",
            "KoikatuManager.Bridge",
            "bin",
            "KoikatuManager.Bridge.dll");
    }

    private string GetInstalledBridgePath(GameInstanceId instance) =>
        Path.Combine(
            instances.Get(instance).BepInExPath,
            "plugins",
            "KoikatuManager",
            "KoikatuManager.Bridge.dll");
}
