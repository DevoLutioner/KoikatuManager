using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class RuntimeMonitorService(IGameInstanceService instances) : IRuntimeMonitorService
{
    private readonly object _sampleGate = new();
    private readonly Dictionary<int, CpuSample> _cpuSamples = new();
    private readonly object _sceneGate = new();
    private readonly Dictionary<GameInstanceId, SceneCache> _sceneCache = new();

    public Task<RuntimeSnapshot> CaptureAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken) =>
        Task.Run(() => Capture(instance, cancellationToken), cancellationToken);

    public async Task<WorkingSetTrimResult> TrimWorkingSetAsync(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = instances.Get(instance);
        using var process = Process.GetProcessById(processId);
        var processPath = TryGetProcessPath(process);
        if (string.IsNullOrWhiteSpace(processPath) ||
            !IsWithin(processPath, descriptor.RootPath))
        {
            throw new InvalidOperationException("目标进程不属于当前游戏实例，已拒绝整理内存。");
        }

        process.Refresh();
        var before = process.WorkingSet64;
        const uint processSetQuota = 0x0100;
        const uint processQueryLimitedInformation = 0x1000;
        var handle = OpenProcess(
            processSetQuota | processQueryLimitedInformation,
            false,
            processId);
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开游戏进程。");
        }

        try
        {
            if (!K32EmptyWorkingSet(handle))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 拒绝整理游戏工作集。");
            }
        }
        finally
        {
            CloseHandle(handle);
        }

        await Task.Delay(750, cancellationToken).ConfigureAwait(false);
        process.Refresh();
        var after = process.WorkingSet64;
        return new WorkingSetTrimResult(
            processId,
            before,
            after,
            Math.Max(0, before - after),
            DateTimeOffset.Now);
    }

    public Task ForceCloseProcessAsync(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => ForceCloseProcess(instance, processId, cancellationToken),
            cancellationToken);

    private void ForceCloseProcess(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = instances.Get(instance);
        using var process = Process.GetProcessById(processId);
        var processPath = TryGetProcessPath(process);
        if (string.IsNullOrWhiteSpace(processPath) ||
            !IsWithin(processPath, descriptor.RootPath))
        {
            throw new InvalidOperationException(
                "目标进程不属于当前游戏实例，已拒绝强制关闭。");
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process already exited between sampling and the kill request.
            return;
        }

        if (!process.WaitForExit(15000))
        {
            throw new TimeoutException(
                "游戏进程没有在 15 秒内退出；请稍后重试或检查系统是否卡死。");
        }
    }

    private RuntimeSnapshot Capture(GameInstanceId instance, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = instances.Get(instance);
        var process = CaptureProcess(descriptor);
        var systemMemory = CaptureSystemMemory();
        var logText = ReadRecentLogs(descriptor, 2 * 1024 * 1024);
        var scene = CaptureScene(descriptor, process, logText, cancellationToken);
        var reshade = CaptureReShade(descriptor);
        var renderHealth = CaptureRenderHealth(logText, process, systemMemory);
        var physics = PhysicsIntegrationInspector.Capture(
            descriptor.RootPath,
            logText,
            process is not null,
            GetNewestLogPath(descriptor));

        return new RuntimeSnapshot(
            2,
            instance,
            DateTimeOffset.Now,
            process,
            systemMemory,
            scene,
            reshade,
            renderHealth,
            physics);
    }

    private RuntimeProcessSnapshot? CaptureProcess(GameInstanceDescriptor descriptor)
    {
        Process? selected = null;
        var inaccessibleCandidates = new List<Process>();
        foreach (var processName in new[] { "CharaStudio", "Koikatu", "KoikatuVR", "InitSetting", "InitSettingCN" })
        {
            foreach (var candidate in Process.GetProcessesByName(processName))
            {
                var path = TryGetProcessPath(candidate);
                if (string.IsNullOrWhiteSpace(path))
                {
                    inaccessibleCandidates.Add(candidate);
                    continue;
                }

                if (!IsWithin(path, descriptor.RootPath))
                {
                    candidate.Dispose();
                    continue;
                }

                if (selected is null || SafeStartTime(candidate) > SafeStartTime(selected))
                {
                    selected?.Dispose();
                    selected = candidate;
                }
                else
                {
                    candidate.Dispose();
                }
            }
        }

        var instancePathVerified = selected is not null;
        if (selected is null &&
            inaccessibleCandidates.Count == 1 &&
            HasLogActivityForProcess(descriptor, inaccessibleCandidates[0]))
        {
            selected = inaccessibleCandidates[0];
            inaccessibleCandidates.Clear();
            instancePathVerified = false;
        }

        foreach (var candidate in inaccessibleCandidates)
        {
            candidate.Dispose();
        }

        if (selected is null)
        {
            return null;
        }

        using (selected)
        {
            try
            {
                selected.Refresh();
                var now = DateTimeOffset.Now;
                var startedAt = new DateTimeOffset(selected.StartTime);
                var totalCpu = selected.TotalProcessorTime;
                var cpuPercent = 0d;
                lock (_sampleGate)
                {
                    if (_cpuSamples.TryGetValue(selected.Id, out var prior))
                    {
                        var wallMilliseconds = (now - prior.CapturedAt).TotalMilliseconds;
                        if (wallMilliseconds > 0)
                        {
                            cpuPercent = Math.Clamp(
                                (totalCpu - prior.TotalProcessorTime).TotalMilliseconds /
                                wallMilliseconds /
                                Environment.ProcessorCount * 100d,
                                0d,
                                100d);
                        }
                    }

                    _cpuSamples[selected.Id] = new CpuSample(now, totalCpu);
                    foreach (var stale in _cpuSamples.Keys.Where(id => id != selected.Id).ToArray())
                    {
                        _cpuSamples.Remove(stale);
                    }
                }

                var label = selected.ProcessName switch
                {
                    "CharaStudio" => "Studio 工作室",
                    "KoikatuVR" => "Koikatu VR",
                    "Koikatu" => "Koikatu 游戏",
                    _ => selected.ProcessName
                };
                return new RuntimeProcessSnapshot(
                    selected.Id,
                    selected.ProcessName,
                    label,
                    startedAt,
                    now - startedAt,
                    cpuPercent,
                    selected.WorkingSet64,
                    selected.PrivateMemorySize64,
                    selected.VirtualMemorySize64,
                    selected.Threads.Count,
                    selected.HandleCount,
                    selected.MainWindowHandle == IntPtr.Zero || selected.Responding,
                    instancePathVerified);
            }
            catch
            {
                return null;
            }
        }
    }

    private SceneObservation CaptureScene(
        GameInstanceDescriptor descriptor,
        RuntimeProcessSnapshot? process,
        string logText,
        CancellationToken cancellationToken)
    {
        SceneCache cache;
        lock (_sceneGate)
        {
            if (!_sceneCache.TryGetValue(descriptor.Id, out cache!) ||
                DateTimeOffset.Now - cache.CapturedAt > TimeSpan.FromSeconds(30))
            {
                cache = FindNewestScene(descriptor, cancellationToken);
                _sceneCache[descriptor.Id] = cache;
            }
        }

        var completedMatches = Regex.Matches(
            logText,
            @"Scene loading completed:\s*(?<seconds>\d+(?:\.\d+)?)\[s\]",
            RegexOptions.IgnoreCase);
        double? loadSeconds = null;
        if (completedMatches.Count > 0 &&
            double.TryParse(
                completedMatches[^1].Groups["seconds"].Value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedSeconds))
        {
            loadSeconds = parsedSeconds;
        }

        var startedIndex = logText.LastIndexOf("Scene loading started", StringComparison.OrdinalIgnoreCase);
        var completedIndex = logText.LastIndexOf("Scene loading completed", StringComparison.OrdinalIgnoreCase);
        var activity = process is null
            ? "游戏未运行；显示最近修改的场景卡"
            : startedIndex > completedIndex
                ? "场景正在加载"
                : loadSeconds is not null
                    ? $"最近一次场景加载完成：{loadSeconds:0.0} 秒"
                    : "Studio 正在运行；未从日志取得加载耗时";

        var confidence = "无";
        if (!string.IsNullOrWhiteSpace(cache.Path))
        {
            confidence = process is not null &&
                         cache.ModifiedAt >= process.StartedAt.AddMinutes(-5)
                ? "中：运行期间最近修改"
                : "低：按最近修改时间推断";
        }

        var newestLog = descriptor.LogPaths
            .Select(path => new FileInfo(path))
            .Where(file => file.Exists)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();
        return new SceneObservation(
            cache.Path,
            cache.ModifiedAt,
            confidence,
            activity,
            loadSeconds,
            newestLog is null ? null : new DateTimeOffset(newestLog.LastWriteTime));
    }

    private static SceneCache FindNewestScene(
        GameInstanceDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var root = Path.Combine(descriptor.RootPath, "UserData", "studio", "scene");
        if (!Directory.Exists(root))
        {
            return new SceneCache(DateTimeOffset.Now, null, null);
        }

        FileInfo? newest = null;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.png", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = new FileInfo(path);
                if (newest is null || file.LastWriteTimeUtc > newest.LastWriteTimeUtc)
                {
                    newest = file;
                }
            }
        }
        catch (IOException)
        {
            // A card may be replaced while Studio saves it; keep the last stable observation.
        }

        return newest is null
            ? new SceneCache(DateTimeOffset.Now, null, null)
            : new SceneCache(
                DateTimeOffset.Now,
                newest.FullName,
                new DateTimeOffset(newest.LastWriteTime));
    }

    private static ReShadeObservation CaptureReShade(GameInstanceDescriptor descriptor)
    {
        var configPath = Path.Combine(descriptor.RootPath, "ReShade.ini");
        var installed = File.Exists(configPath) ||
                        new[] { "dxgi.dll", "ReShade64.dll", "d3d11.dll" }
                            .Any(name => File.Exists(Path.Combine(descriptor.RootPath, name)));
        if (!File.Exists(configPath))
        {
            return new ReShadeObservation(
                installed,
                null,
                null,
                installed ? "已检测到 ReShade，未找到配置" : "未检测到",
                0,
                Array.Empty<string>(),
                false);
        }

        var general = ReadIniSection(configPath, "GENERAL");
        general.TryGetValue("PresetPath", out var configuredPreset);
        general.TryGetValue("PerformanceMode", out var performanceMode);
        string? presetPath = null;
        if (!string.IsNullOrWhiteSpace(configuredPreset))
        {
            var normalized = configuredPreset.Replace('/', Path.DirectorySeparatorChar);
            presetPath = Path.IsPathRooted(normalized)
                ? Path.GetFullPath(normalized)
                : Path.GetFullPath(Path.Combine(descriptor.RootPath, normalized));
        }

        var techniques = new List<string>();
        if (!string.IsNullOrWhiteSpace(presetPath) && File.Exists(presetPath))
        {
            var techniqueLine = File.ReadLines(presetPath)
                .FirstOrDefault(line => line.StartsWith("Techniques=", StringComparison.OrdinalIgnoreCase));
            if (techniqueLine is not null)
            {
                techniques.AddRange(
                    techniqueLine[(techniqueLine.IndexOf('=') + 1)..]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }

        return new ReShadeObservation(
            installed,
            configPath,
            presetPath,
            string.IsNullOrWhiteSpace(presetPath)
                ? "未选择预设"
                : Path.GetFileNameWithoutExtension(presetPath),
            techniques.Count,
            techniques,
            performanceMode == "1");
    }

    private static RenderHealthSnapshot CaptureRenderHealth(
        string logText,
        RuntimeProcessSnapshot? process,
        SystemMemorySnapshot memory)
    {
        var lines = logText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var material = lines.Count(line =>
            line.Contains("Material Editor", StringComparison.OrdinalIgnoreCase) &&
            ContainsAny(line, "warning", "error", "out of range", "unable"));
        var shader = lines.Count(line =>
            line.Contains("shader", StringComparison.OrdinalIgnoreCase) &&
            ContainsAny(line, "warning", "error", "unable", "failed"));
        var exceptions = lines.Count(line =>
            line.Contains("Exception", StringComparison.OrdinalIgnoreCase));
        var outOfMemory = lines.Count(line =>
            line.Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("out of memory", StringComparison.OrdinalIgnoreCase));

        var summary = outOfMemory > 0
            ? "检测到内存不足事件，建议保存场景后重启 Studio。"
            : memory.LoadPercent >= 90
                ? "系统内存压力很高。"
                : process is not null && process.WorkingSetBytes >= 24L * 1024 * 1024 * 1024
                    ? "游戏工作集超过 24 GB，建议观察场景切换后的回落情况。"
                    : material + shader + exceptions == 0
                        ? "最近日志未发现材质、着色器或异常事件。"
                        : "发现渲染相关日志，详情按类别汇总；未自动修改材质。";
        return new RenderHealthSnapshot(material, shader, exceptions, outOfMemory, summary);
    }

    private static SystemMemorySnapshot CaptureSystemMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new SystemMemorySnapshot(
            checked((long)status.TotalPhysical),
            checked((long)status.AvailablePhysical),
            (int)status.MemoryLoad);
    }

    private static Dictionary<string, string> ReadIniSection(string path, string targetSection)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentSection = string.Empty;
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line[1..^1];
                continue;
            }

            if (!currentSection.Equals(targetSection, StringComparison.OrdinalIgnoreCase) ||
                line.Length == 0 ||
                line.StartsWith(';') ||
                line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator > 0)
            {
                result[line[..separator].Trim()] = line[(separator + 1)..].Trim();
            }
        }

        return result;
    }

    private static string ReadRecentLogs(GameInstanceDescriptor descriptor, int maximumBytes)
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
                var bytesToRead = (int)Math.Min(maximumBytes, stream.Length);
                stream.Seek(-bytesToRead, SeekOrigin.End);
                var buffer = new byte[bytesToRead];
                var read = stream.Read(buffer, 0, buffer.Length);
                builder.AppendLine(Encoding.UTF8.GetString(buffer, 0, read));
            }
            catch (IOException)
            {
                // Log rotation is expected while the game is running.
            }
        }

        return builder.ToString();
    }

    private static string? GetNewestLogPath(GameInstanceDescriptor descriptor) =>
        descriptor.LogPaths
            .Select(path => new FileInfo(path))
            .Where(file => file.Exists)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => file.FullName)
            .FirstOrDefault();

    private static bool ContainsAny(string value, params string[] needles) =>
        needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static DateTime SafeStartTime(Process process)
    {
        try { return process.StartTime; }
        catch { return DateTime.MinValue; }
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
            // A higher-integrity process may reject MainModule; fall through
            // to the limited query API below.
        }

        const uint processQueryLimitedInformation = 0x1000;
        var handle = OpenProcess(
            processQueryLimitedInformation,
            false,
            process.Id);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var capacity = 32768;
            var buffer = new StringBuilder(capacity);
            return QueryFullProcessImageName(
                handle,
                0,
                buffer,
                ref capacity)
                ? buffer.ToString()
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool HasLogActivityForProcess(
        GameInstanceDescriptor descriptor,
        Process process)
    {
        var processStart = SafeStartTime(process);
        if (processStart == DateTime.MinValue)
        {
            return false;
        }

        return descriptor.LogPaths
            .Select(path => new FileInfo(path))
            .Any(file =>
                file.Exists &&
                file.LastWriteTime >= processStart.AddMinutes(-2));
    }

    private static bool IsWithin(string path, string root)
    {
        var fullPath = Path.GetFullPath(path);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CpuSample(DateTimeOffset CapturedAt, TimeSpan TotalProcessorTime);
    private sealed record SceneCache(DateTimeOffset CapturedAt, string? Path, DateTimeOffset? ModifiedAt);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr processHandle,
        int flags,
        StringBuilder buffer,
        ref int capacity);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}
