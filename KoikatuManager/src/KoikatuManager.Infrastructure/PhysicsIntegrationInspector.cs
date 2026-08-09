using System.Diagnostics;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public static class PhysicsIntegrationInspector
{
    private static readonly EnumerationOptions RecursiveFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static PhysicsIntegrationSnapshot Capture(
        string gameRoot,
        string logText,
        bool processRunning,
        string? logPath)
    {
        var pluginRoot = Path.Combine(gameRoot, "BepInEx", "plugins");
        var files = EnumeratePluginFiles(pluginRoot);
        var lines = logText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Trim())
            .Where(line => line.Length > 0)
            .ToArray();

        var somaPath = FindActive(files, "ThighPhysicsController.dll");
        var somaDisabled = FindDisabled(files, "ThighPhysicsController");
        var somaLoaded = processRunning &&
            ContainsAny(logText, "Loading [Soma Dynamics", "Soma Dynamics initialized");
        var somaInitialized = processRunning &&
                              logText.Contains(
                                  "Soma Dynamics initialized",
                                  StringComparison.OrdinalIgnoreCase);
        var somaErrors = CountPluginErrors(lines, "Soma Dynamics", "FPC_");
        var lastPreset = LastLine(lines, "FPC_PRESET_APPLY");
        var lastNativeApply = LastLine(lines, "FPC_NATIVE_APPLY");
        var somaDetail = JoinDetails(
            lastPreset is null ? "最近预设：尚无记录" : CompactEvent(lastPreset),
            lastNativeApply is null ? null : CompactEvent(lastNativeApply));
        var soma = BuildObservation(
            "soma-dynamics",
            "Soma Dynamics",
            somaPath,
            somaDisabled,
            processRunning,
            somaLoaded,
            somaInitialized,
            somaErrors,
            somaInitialized ? "运行正常" : "已加载，等待角色",
            somaDetail);

        var stabilizerPath = FindActive(files, "MmdDynamicBoneStabilizer.dll");
        var stabilizerDisabled = FindDisabled(files, "MmdDynamicBoneStabilizer");
        var stabilizerLoaded = processRunning && ContainsAny(
            logText,
            "Loading [MMD DynamicBone Stabilizer",
            "MMD DynamicBone Stabilizer v");
        var activeIndex = LastIndex(lines, "MMD DynamicBone stabilization active");
        var pausedIndex = LastIndex(lines, "MMD DynamicBone stabilization paused");
        var stabilizerActive = stabilizerLoaded && activeIndex >= 0 && activeIndex > pausedIndex;
        var stabilizerErrors = CountPluginErrors(
            lines,
            "MMD DynamicBone Stabilizer",
            "MMD DynamicBone stabilization");
        var lastMmdEvent = activeIndex > pausedIndex
            ? lines.ElementAtOrDefault(activeIndex)
            : lines.ElementAtOrDefault(pausedIndex);
        var stabilizerDetail = lastMmdEvent is null
            ? "尚未检测到 MMD 角色活动"
            : CompactEvent(lastMmdEvent);
        var stabilizer = BuildObservation(
            "mmd-dynamicbone-stabilizer",
            "MMD DynamicBone Stabilizer",
            stabilizerPath,
            stabilizerDisabled,
            processRunning,
            stabilizerLoaded,
            stabilizerActive,
            stabilizerErrors,
            stabilizerActive ? "正在稳定 MMD" : "已加载，等待 MMD 播放",
            stabilizerDetail);

        var conflicts = new[]
            {
                (FileName: "BreastPhysicsController.dll", Name: "BreastPhysicsController"),
                (FileName: "BpcAutoDefault.dll", Name: "BPC Auto Default"),
                (FileName: "DisableHipDynamicBones.dll", Name: "DisableHipDynamicBones")
            }
            .Where(item => FindActive(files, item.FileName) is not null)
            .Select(item => item.Name)
            .ToArray();

        var overall = conflicts.Length > 0
            ? "需要处理：检测到旧 BPC 体系仍在启用"
            : soma.IsLoaded && stabilizer.IsLoaded
                ? stabilizer.IsActive
                    ? "联动正常：形体物理与 MMD 防抖正在运行"
                    : "联动正常：两个插件已加载，等待 MMD 播放"
                : soma.IsLoaded
                    ? "Soma Dynamics 已运行；MMD 稳定器未加载"
                    : soma.IsEnabled || stabilizer.IsEnabled
                        ? processRunning
                            ? "插件已安装，但当前游戏会话尚未全部加载"
                            : "插件已就绪，等待游戏启动"
                        : "尚未启用 Soma Dynamics 或 MMD 稳定器";

        var events = lines
            .Where(IsPhysicsEvent)
            .TakeLast(10)
            .Select(CompactEvent)
            .ToArray();
        return new PhysicsIntegrationSnapshot(
            soma,
            stabilizer,
            conflicts,
            overall,
            logPath,
            events);
    }

    private static PhysicsPluginObservation BuildObservation(
        string id,
        string displayName,
        string? activePath,
        string? disabledPath,
        bool processRunning,
        bool isLoaded,
        bool isActive,
        int errorCount,
        string loadedState,
        string detail)
    {
        var path = activePath ?? disabledPath;
        var installed = path is not null;
        var enabled = activePath is not null;
        var state = !installed
            ? "未安装"
            : !enabled
                ? "已停用"
                : !processRunning
                    ? "已启用，等待游戏启动"
                    : !isLoaded
                        ? "已安装但当前会话未加载"
                        : errorCount > 0
                            ? $"已加载，发现 {errorCount} 条相关错误"
                            : loadedState;
        return new PhysicsPluginObservation(
            id,
            displayName,
            installed,
            enabled,
            ReadVersion(path),
            isLoaded,
            isActive,
            errorCount,
            state,
            detail,
            path);
    }

    private static IReadOnlyList<string> EnumeratePluginFiles(string pluginRoot)
    {
        if (!Directory.Exists(pluginRoot))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory.EnumerateFiles(pluginRoot, "*", RecursiveFiles).ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static string? FindActive(IEnumerable<string> files, string fileName) =>
        files.FirstOrDefault(path =>
            Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase));

    private static string? FindDisabled(IEnumerable<string> files, string baseName) =>
        files.FirstOrDefault(path =>
        {
            var name = Path.GetFileName(path);
            return name.Equals(baseName + ".disabled", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals(baseName + ".dll.disabled", StringComparison.OrdinalIgnoreCase);
        });

    private static string? ReadVersion(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var value = info.ProductVersion ?? info.FileVersion;
            return string.IsNullOrWhiteSpace(value)
                ? null
                : value.Split('+', StringSplitOptions.RemoveEmptyEntries)[0];
        }
        catch
        {
            return null;
        }
    }

    private static int CountPluginErrors(
        IEnumerable<string> lines,
        params string[] pluginMarkers) =>
        lines.Count(line =>
            pluginMarkers.Any(marker =>
                line.Contains(marker, StringComparison.OrdinalIgnoreCase)) &&
            ContainsAny(line, "[Error", "Exception", "failed to install"));

    private static bool IsPhysicsEvent(string line) => ContainsAny(
        line,
        "Soma Dynamics",
        "FPC_PRESET_APPLY",
        "FPC_NATIVE_APPLY",
        "FPC_NATIVE_GUARD",
        "MMD DynamicBone");

    private static string? LastLine(IEnumerable<string> lines, string marker) =>
        lines.LastOrDefault(line =>
            line.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static int LastIndex(IReadOnlyList<string> lines, string marker)
    {
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            if (lines[index].Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private static string CompactEvent(string line)
    {
        var marker = line.IndexOf(']');
        var compact = marker >= 0 && marker + 1 < line.Length
            ? line[(marker + 1)..].Trim()
            : line.Trim();
        return compact.Length <= 240 ? compact : compact[..237] + "...";
    }

    private static string JoinDetails(params string?[] values) =>
        string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static bool ContainsAny(string value, params string[] markers) =>
        markers.Any(marker => value.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
