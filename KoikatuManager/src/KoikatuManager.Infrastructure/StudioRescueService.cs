using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Cryptography;
using System.Text.Json;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class StudioRescueService(
    IGameInstanceService instances,
    IGameBridgeService bridge) : IStudioRescueService
{
    private const int RescueSchemaVersion = 1;

    public async Task<StudioRescueStatus> InspectAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        var descriptor = instances.Get(instance);
        var autosave = await InspectAutosaveAsync(descriptor, cancellationToken)
            .ConfigureAwait(false);
        var bridgeInstallationTask = bridge.GetInstallationStatusAsync(
            instance,
            cancellationToken);
        var bridgeSnapshotTask = bridge.ReadSnapshotAsync(instance, cancellationToken);
        await Task.WhenAll(bridgeInstallationTask, bridgeSnapshotTask).ConfigureAwait(false);

        var installation = bridgeInstallationTask.Result;
        var snapshot = bridgeSnapshotTask.Result;
        TimeSpan? heartbeatAge = snapshot is null
            ? null
            : DateTimeOffset.Now - snapshot.CapturedAt;
        var bridgeLive = heartbeatAge < TimeSpan.FromSeconds(10);
        var recoveryRoot = ManagerPaths.GetRescueRoot(instance);
        var checkpoints = await Task.Run(
                () => InspectCheckpoints(recoveryRoot, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        var acknowledgement = ReadAcknowledgement(recoveryRoot);
        var hasUncleanSession = await HasUncleanSessionAsync(
                recoveryRoot,
                instances.IsGameRunning(instance),
                bridgeLive,
                acknowledgement,
                cancellationToken)
            .ConfigureAwait(false);
        var latestIncident = InspectLatestIncident(recoveryRoot);
        var sessionAcknowledged = IsSessionAcknowledged(
            acknowledgement,
            ReadSessionId(recoveryRoot));
        var incidentPathAcknowledged = IsIncidentAcknowledged(
            acknowledgement,
            latestIncident.Path);
        var incidentAcknowledged =
            sessionAcknowledged || incidentPathAcknowledged;

        var rescueStatus = snapshot?.RescueStatus ?? "Unavailable";
        var activeSuspicion = rescueStatus.Equals(
            "Suspected",
            StringComparison.OrdinalIgnoreCase);
        var incidentActive =
            hasUncleanSession ||
            (latestIncident.At >=
             DateTimeOffset.Now.AddHours(-24) &&
             !incidentPathAcknowledged);
        var health = incidentActive || activeSuspicion
            ? StudioRescueHealth.Incident
            : !autosave.Enabled || !installation.IsCurrent
                ? StudioRescueHealth.Warning
                : StudioRescueHealth.Protected;
        var summary = health switch
        {
            StudioRescueHealth.Incident =>
                "发现未正常结束的 Studio 会话或疑似加载事故，请先检查恢复点。",
            StudioRescueHealth.Warning when !autosave.Enabled =>
                "自动保存当前未启用；建议先应用受控修复。",
            StudioRescueHealth.Warning =>
                "急救桥接尚未安装，当前只有基础自动保存保护。",
            _ when bridgeLive =>
                "自动保存与急救心跳均正常，Studio 正在受保护。",
            _ when incidentAcknowledged =>
                "上次事故已确认；证据与恢复点仍保留。",
            _ => "保护配置已就绪；启动 Studio 后将连接急救心跳。"
        };

        return new StudioRescueStatus(
            RescueSchemaVersion,
            instance,
            DateTimeOffset.Now,
            health,
            autosave,
            installation.IsCurrent,
            bridgeLive,
            heartbeatAge,
            snapshot?.HeartbeatSequence ?? 0,
            rescueStatus,
            snapshot?.ActiveOperation,
            snapshot?.OperationStartedAt,
            snapshot?.RepeatedErrorCount ?? 0,
            snapshot?.LastCheckpointPath ?? checkpoints.LatestPath,
            snapshot?.LastCheckpointAt ?? checkpoints.LatestAt,
            checkpoints.Count,
            checkpoints.Bytes,
            hasUncleanSession,
            incidentAcknowledged,
            recoveryRoot,
            summary,
            latestIncident.Path,
            latestIncident.At);
    }

    public Task<bool> AcknowledgeIncidentAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recoveryRoot = ManagerPaths.GetRescueRoot(instance);
        var sessionId = ReadSessionId(recoveryRoot);
        var latestIncident = InspectLatestIncident(recoveryRoot);
        try
        {
            Directory.CreateDirectory(recoveryRoot);
            var payload = new Dictionary<string, object?>
            {
                ["schemaVersion"] = 1,
                ["sessionId"] = sessionId,
                ["incidentPath"] = latestIncident.Path,
                ["acknowledgedAt"] = DateTimeOffset.Now
            };
            var json = JsonSerializer.Serialize(
                payload,
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(
                Path.Combine(recoveryRoot, "acknowledged.json"),
                json);
            return Task.FromResult(true);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                ArgumentException)
        {
            return Task.FromResult(false);
        }
    }

    public Task MarkIntentionalShutdownAsync(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => MarkIntentionalShutdown(instance, processId, cancellationToken),
            cancellationToken);

    private void MarkIntentionalShutdown(
        GameInstanceId instance,
        int processId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var recoveryRoot = ManagerPaths.GetRescueRoot(instance);
        Directory.CreateDirectory(recoveryRoot);
        var sessionPath = Path.Combine(recoveryRoot, "session.json");
        var existing = ReadSessionEvidence(sessionPath);
        var sessionId = existing?.SessionId ??
                        $"force-close-{processId}-{DateTime.Now:yyyyMMdd_HHmmss_fff}";
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 2,
            ["sessionId"] = sessionId,
            ["processId"] = processId,
            ["completed"] = true,
            ["status"] = "IntentionalForceClose",
            ["activeOperation"] = existing?.ActiveOperation,
            ["activeSubject"] = existing?.ActiveSubject,
            ["lastSceneSubject"] = existing?.LastSceneSubject,
            ["operationObjectCount"] = existing?.OperationObjectCount ?? 0,
            ["operationLastProgressAt"] = existing?.OperationLastProgressAt,
            ["lastCheckpointPath"] = existing?.LastCheckpointPath,
            ["updatedAt"] = DateTimeOffset.Now
        };
        var json = JsonSerializer.Serialize(
            payload,
            new JsonSerializerOptions { WriteIndented = true });
        var temporaryPath = sessionPath + ".force-close.tmp";
        File.WriteAllText(temporaryPath, json);
        File.Move(temporaryPath, sessionPath, true);
    }

    public OperationPlan BuildEnableAutosavePlan(GameInstanceId instance)
    {
        var descriptor = instances.Get(instance);
        var configPath = GetAutosaveConfigPath(descriptor);
        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException(
                "没有找到 Autosave 配置；请先安装兼容的 Autosave 插件。",
                configPath);
        }

        return new OperationPlan(
            $"studio-rescue-enable-autosave-{instance}-{Guid.NewGuid():N}",
            instance,
            "studio-rescue",
            "启用 Studio 自动保存保护",
            RiskLevel.Low,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "enable-autosave",
                    OperationKind.UpdateIniValue,
                    configPath,
                    null,
                    "将 [Config] / Autosave Enabled 设置为 true",
                    SourceInstance: instance,
                    IniSection: "Config",
                    IniKey: "Autosave Enabled",
                    IniValue: "true")
            });
    }

    public Task<string?> CaptureUnexpectedProcessExitAsync(
        GameInstanceId instance,
        RuntimeSnapshot snapshot,
        BridgeRuntimeSnapshot? lastBridgeSnapshot,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => CaptureUnexpectedProcessExit(
                instance,
                snapshot,
                lastBridgeSnapshot,
                cancellationToken),
            cancellationToken);

    public Task<string?> CapturePendingSessionEvidenceAsync(
        GameInstanceId instance,
        BridgeRuntimeSnapshot? lastBridgeSnapshot,
        CancellationToken cancellationToken) =>
        Task.Run(
            () => CapturePendingSessionEvidence(
                instance,
                lastBridgeSnapshot,
                cancellationToken),
            cancellationToken);

    private string? CapturePendingSessionEvidence(
        GameInstanceId instance,
        BridgeRuntimeSnapshot? lastBridgeSnapshot,
        CancellationToken cancellationToken)
    {
        if (instances.IsGameRunning(instance))
        {
            return null;
        }

        try
        {
            var recoveryRoot = ManagerPaths.GetRescueRoot(instance);
            var sessionPath = Path.Combine(recoveryRoot, "session.json");
            var session = ReadSessionEvidence(sessionPath);
            if (session is null || session.Completed)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var incidentRoot = Path.Combine(recoveryRoot, "Incidents");
            Directory.CreateDirectory(incidentRoot);
            var sessionId = string.IsNullOrWhiteSpace(session.SessionId)
                ? File.GetLastWriteTimeUtc(sessionPath).ToString("yyyyMMddHHmmss")
                : session.SessionId;
            var safeSessionId = SanitizeFileName(sessionId);
            if (Directory.EnumerateFiles(
                    incidentRoot,
                    $"*_session-{safeSessionId}*.json",
                    SearchOption.TopDirectoryOnly).Any() ||
                session.ProcessId is int existingProcessId &&
                Directory.EnumerateFiles(
                    incidentRoot,
                    $"*_pid{existingProcessId}.json",
                    SearchOption.TopDirectoryOnly).Any())
            {
                return null;
            }

            string? dumpPath = null;
            long? dumpSize = null;
            string? dumpSha256 = null;
            if (session.ProcessId is int processId)
            {
                dumpPath = FindCrashDump(processId);
                if (dumpPath is not null)
                {
                    var dump = new FileInfo(dumpPath);
                    dumpSize = dump.Length;
                    using var stream = new FileStream(
                        dumpPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    dumpSha256 = Convert.ToHexString(SHA256.HashData(stream));
                }
                if (lastBridgeSnapshot?.ProcessId != processId)
                {
                    lastBridgeSnapshot = null;
                }
            }

            var sessionUpdatedAt = session.UpdatedAt ??
                new DateTimeOffset(
                    File.GetLastWriteTimeUtc(sessionPath),
                    TimeSpan.Zero);
            var windowsEvent = FindRecentWindowsEvent(
                "CharaStudio",
                sessionUpdatedAt.AddMinutes(-5));
            var kind = dumpPath is not null
                ? "PendingNativeCrashDump"
                : windowsEvent?.EventId == 1002
                    ? "PendingApplicationHang"
                    : windowsEvent?.EventId == 1000
                        ? "PendingApplicationCrash"
                        : "PendingUncleanSession";
            var processSuffix = session.ProcessId is int capturedProcessId
                ? $"_pid{capturedProcessId}"
                : string.Empty;
            var incidentPath = Path.Combine(
                incidentRoot,
                $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{kind}_" +
                $"session-{safeSessionId}{processSuffix}.json");
            var evidence = new
            {
                schemaVersion = 1,
                incidentId = Guid.NewGuid().ToString("N"),
                capturedAt = DateTimeOffset.Now,
                instance = instance.ToString(),
                kind,
                sessionId,
                processId = session.ProcessId,
                sessionPath,
                sessionStatus = session.Status,
                activeOperation = lastBridgeSnapshot?.ActiveOperation ??
                                  session.ActiveOperation,
                activeSubject = lastBridgeSnapshot?.ActiveSubject ??
                                session.ActiveSubject,
                studioScenePath = lastBridgeSnapshot?.StudioScenePath ??
                                  session.LastSceneSubject,
                operationObjectCount = lastBridgeSnapshot?.OperationObjectCount ??
                                       session.OperationObjectCount,
                operationLastProgressAt =
                    lastBridgeSnapshot?.OperationLastProgressAt ??
                    session.OperationLastProgressAt,
                lastCheckpointPath = lastBridgeSnapshot?.LastCheckpointPath ??
                                     session.LastCheckpointPath,
                dumpPath,
                dumpSizeBytes = dumpSize,
                dumpSha256,
                windowsEventId = windowsEvent?.EventId,
                windowsEventAt = windowsEvent?.OccurredAt,
                windowsEventProvider = windowsEvent?.ProviderName,
                windowsEventMessage = windowsEvent?.Message,
                recommendedAction =
                    "这是管理器离线期间遗留的未完成 Studio 会话；先检查恢复点和加载目标，再按日志或转储签名应用受控修复。"
            };
            var json = JsonSerializer.Serialize(
                evidence,
                new JsonSerializerOptions { WriteIndented = true });
            var temporaryPath = incidentPath + ".tmp";
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, incidentPath, true);
            return incidentPath;
        }
        catch (Exception exception) when (
            exception is IOException or
                UnauthorizedAccessException or
                CryptographicException or
                JsonException)
        {
            return null;
        }
    }

    private static string? CaptureUnexpectedProcessExit(
        GameInstanceId instance,
        RuntimeSnapshot snapshot,
        BridgeRuntimeSnapshot? lastBridgeSnapshot,
        CancellationToken cancellationToken)
    {
        var process = snapshot.Process;
        if (process is null)
        {
            return null;
        }
        if (!process.ProcessName.Equals(
                "CharaStudio",
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recoveryRoot = ManagerPaths.GetRescueRoot(instance);
            var incidentRoot = Path.Combine(recoveryRoot, "Incidents");
            Directory.CreateDirectory(incidentRoot);
            if (Directory.EnumerateFiles(
                    incidentRoot,
                    $"*_pid{process.ProcessId}.json",
                    SearchOption.TopDirectoryOnly).Any())
            {
                return null;
            }

            var sessionPath = Path.Combine(recoveryRoot, "session.json");
            var session = ReadSessionEvidence(sessionPath);
            if (session?.ProcessId is int sessionProcessId &&
                sessionProcessId != process.ProcessId)
            {
                session = null;
            }

            var dumpPath = FindCrashDump(process);
            var windowsEvent = FindRecentWindowsEvent(
                process.ProcessName,
                process.StartedAt);
            if (dumpPath is null &&
                windowsEvent is null &&
                (session is null || session.Completed))
            {
                return null;
            }

            if (lastBridgeSnapshot?.ProcessId != process.ProcessId)
            {
                lastBridgeSnapshot = null;
            }

            long? dumpSize = null;
            string? dumpSha256 = null;
            if (dumpPath is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dump = new FileInfo(dumpPath);
                dumpSize = dump.Length;
                using var stream = new FileStream(
                    dumpPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                dumpSha256 = Convert.ToHexString(SHA256.HashData(stream));
            }

            var kind = dumpPath is not null
                ? "NativeCrashDump"
                : windowsEvent?.EventId == 1002
                    ? "ApplicationHang"
                    : windowsEvent?.EventId == 1000
                        ? "ApplicationCrash"
                        : "UncleanStudioExit";
            var incidentPath = Path.Combine(
                incidentRoot,
                $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{kind}_pid{process.ProcessId}.json");
            var evidence = new
            {
                schemaVersion = 1,
                incidentId = Guid.NewGuid().ToString("N"),
                capturedAt = DateTimeOffset.Now,
                instance = instance.ToString(),
                kind,
                processId = process.ProcessId,
                processName = process.ProcessName,
                processStartedAt = process.StartedAt,
                processUptimeSeconds = process.Uptime.TotalSeconds,
                lastResponding = process.Responding,
                lastWorkingSetBytes = process.WorkingSetBytes,
                lastPrivateBytes = process.PrivateBytes,
                bridgeCapturedAt = lastBridgeSnapshot?.CapturedAt,
                activeOperation = lastBridgeSnapshot?.ActiveOperation ??
                                  session?.ActiveOperation,
                activeSubject = lastBridgeSnapshot?.ActiveSubject ??
                                session?.ActiveSubject,
                studioScenePath = lastBridgeSnapshot?.StudioScenePath ??
                                  session?.LastSceneSubject ??
                                  snapshot.Scene.CandidatePath,
                externalScenePath = snapshot.Scene.CandidatePath,
                externalSceneConfidence = snapshot.Scene.Confidence,
                externalSceneActivity = snapshot.Scene.Activity,
                operationObjectCount = lastBridgeSnapshot?.OperationObjectCount ??
                                       session?.OperationObjectCount ?? 0,
                operationLastProgressAt =
                    lastBridgeSnapshot?.OperationLastProgressAt ??
                    session?.OperationLastProgressAt,
                lastCheckpointPath = lastBridgeSnapshot?.LastCheckpointPath ??
                                     session?.LastCheckpointPath,
                sessionPath = File.Exists(sessionPath) ? sessionPath : null,
                sessionCompleted = session?.Completed,
                sessionStatus = session?.Status,
                dumpPath,
                dumpSizeBytes = dumpSize,
                dumpSha256,
                windowsEventId = windowsEvent?.EventId,
                windowsEventAt = windowsEvent?.OccurredAt,
                windowsEventProvider = windowsEvent?.ProviderName,
                windowsEventMessage = windowsEvent?.Message,
                recommendedAction = dumpPath is null
                    ? "保留现场并检查最近恢复点、BepInEx 日志与加载目标；不要覆盖原存档。"
                    : "保留转储并按异常签名分析；若发生在 ReShade 批量编译阶段，先保持安全启动再复测。"
            };
            var json = JsonSerializer.Serialize(
                evidence,
                new JsonSerializerOptions { WriteIndented = true });
            var temporaryPath = incidentPath + ".tmp";
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, incidentPath, true);
            return incidentPath;
        }
        catch (Exception exception) when (
            exception is IOException or
                UnauthorizedAccessException or
                CryptographicException or
                JsonException)
        {
            return null;
        }
    }

    private static string? FindCrashDump(RuntimeProcessSnapshot process)
    {
        var dumpRoot = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "CrashDumps");
        var path = Path.Combine(
            dumpRoot,
            $"CharaStudio.exe.{process.ProcessId}.dmp");
        if (!File.Exists(path))
        {
            return null;
        }

        var modifiedAt = File.GetLastWriteTimeUtc(path);
        return modifiedAt >= process.StartedAt.UtcDateTime.AddMinutes(-1)
            ? path
            : null;
    }

    private static string? FindCrashDump(int processId)
    {
        var path = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "CrashDumps",
            $"CharaStudio.exe.{processId}.dmp");
        return File.Exists(path) ? path : null;
    }

    private static WindowsEventEvidence? FindRecentWindowsEvent(
        string processName,
        DateTimeOffset notBefore)
    {
        try
        {
            var query = new EventLogQuery(
                "Application",
                PathType.LogName,
                "*[System[(EventID=1000 or EventID=1002)]]")
            {
                ReverseDirection = true
            };
            using var reader = new EventLogReader(query);
            for (var count = 0; count < 64; count++)
            {
                using var record = reader.ReadEvent();
                if (record is null)
                {
                    break;
                }

                if (record.TimeCreated is not DateTime occurredAt)
                {
                    continue;
                }

                var eventAt = new DateTimeOffset(occurredAt);
                if (eventAt < notBefore.AddMinutes(-1))
                {
                    break;
                }

                string message;
                try
                {
                    message = record.FormatDescription() ?? string.Empty;
                }
                catch (EventLogException)
                {
                    message = string.Empty;
                }

                if (!message.Contains(
                        processName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return new WindowsEventEvidence(
                    record.Id,
                    eventAt,
                    record.ProviderName,
                    message);
            }
        }
        catch (Exception exception) when (
            exception is EventLogException or
                UnauthorizedAccessException or
                IOException)
        {
            return null;
        }

        return null;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray());
    }

    private static SessionEvidence? ReadSessionEvidence(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(
                File.ReadAllText(path),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            var root = document.RootElement;
            return new SessionEvidence(
                ReadString(root, "sessionId"),
                ReadInt(root, "processId"),
                ReadBoolean(root, "completed") ?? false,
                ReadString(root, "status"),
                ReadString(root, "activeOperation"),
                ReadString(root, "activeSubject"),
                ReadString(root, "lastSceneSubject"),
                ReadInt(root, "operationObjectCount") ?? 0,
                ReadDateTimeOffset(root, "operationLastProgressAt"),
                ReadString(root, "lastCheckpointPath"),
                ReadDateTimeOffset(root, "updatedAt"));
        }
        catch (Exception exception) when (
            exception is IOException or
                UnauthorizedAccessException or
                JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.TryGetInt32(out var result)
            ? result
            : null;

    private static bool? ReadBoolean(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static DateTimeOffset? ReadDateTimeOffset(
        JsonElement root,
        string propertyName) =>
        root.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var result)
            ? result
            : null;

    private static async Task<AutosaveProtectionStatus> InspectAutosaveAsync(
        GameInstanceDescriptor descriptor,
        CancellationToken cancellationToken)
    {
        var configPath = GetAutosaveConfigPath(descriptor);
        var pluginPath = await Task.Run(
                () => FindAutosavePlugin(descriptor.BepInExPath, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        string? version = null;
        if (pluginPath is not null)
        {
            try
            {
                var versionInfo = FileVersionInfo.GetVersionInfo(pluginPath);
                version = versionInfo.ProductVersion ?? versionInfo.FileVersion;
            }
            catch
            {
                version = null;
            }
        }

        if (!File.Exists(configPath))
        {
            return new AutosaveProtectionStatus(
                pluginPath is not null,
                pluginPath,
                version,
                false,
                configPath,
                false,
                null,
                null,
                pluginPath is null
                    ? "未找到 Autosave 插件。"
                    : "插件存在，但尚未生成配置。");
        }

        var values = await ReadConfigValuesAsync(configPath, cancellationToken)
            .ConfigureAwait(false);
        var enabled = values.TryGetValue("Autosave Enabled", out var rawEnabled) &&
                      bool.TryParse(rawEnabled, out var parsedEnabled) &&
                      parsedEnabled;
        var interval = TryReadInt(
            values,
            "Autosave Interval Studio",
            "Autosave Interval");
        var fileLimit = TryReadInt(values, "Autosave File Limit");
        var summary = enabled
            ? $"已启用，Studio 间隔约 {interval?.ToString() ?? "未知"} 分钟。"
            : "配置明确关闭了自动保存。";
        if (!string.IsNullOrWhiteSpace(version))
        {
            summary += $" 插件版本 {version}。";
        }

        return new AutosaveProtectionStatus(
            pluginPath is not null,
            pluginPath,
            version,
            true,
            configPath,
            enabled,
            interval,
            fileLimit,
            summary);
    }

    private static string GetAutosaveConfigPath(GameInstanceDescriptor descriptor) =>
        Path.Combine(
            descriptor.BepInExPath,
            "config",
            "com.deathweasel.bepinex.autosave.cfg");

    private static string? FindAutosavePlugin(
        string bepinExPath,
        CancellationToken cancellationToken)
    {
        var pluginRoot = Path.Combine(bepinExPath, "plugins");
        if (!Directory.Exists(pluginRoot))
        {
            return null;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var path in Directory.EnumerateFiles(pluginRoot, "*.dll", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Equals("KK_Autosave.dll", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Autosave.dll", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
        }

        return null;
    }

    private static async Task<Dictionary<string, string>> ReadConfigValuesAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
        var inConfig = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inConfig = trimmed.Equals("[Config]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inConfig || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            var separator = trimmed.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            result[trimmed[..separator].Trim()] = trimmed[(separator + 1)..].Trim();
        }

        return result;
    }

    private static int? TryReadInt(
        IReadOnlyDictionary<string, string> values,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var value) &&
                int.TryParse(value, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static CheckpointSummary InspectCheckpoints(
        string recoveryRoot,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(recoveryRoot))
        {
            return new CheckpointSummary(0, 0, null, null);
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var count = 0;
        long bytes = 0;
        string? latestPath = null;
        DateTimeOffset? latestAt = null;
        foreach (var path in Directory.EnumerateFiles(recoveryRoot, "*.png", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                count++;
                bytes += info.Length;
                if (latestAt is null || info.LastWriteTimeUtc > latestAt.Value.UtcDateTime)
                {
                    latestAt = info.LastWriteTimeUtc;
                    latestPath = path;
                }
            }
            catch (IOException)
            {
            }
        }

        return new CheckpointSummary(count, bytes, latestPath, latestAt);
    }

    private static IncidentSummary InspectLatestIncident(string recoveryRoot)
    {
        var incidentRoot = Path.Combine(recoveryRoot, "Incidents");
        if (!Directory.Exists(incidentRoot))
        {
            return new IncidentSummary(null, null);
        }

        try
        {
            var latest = Directory.EnumerateFiles(
                    incidentRoot,
                    "*.json",
                    SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
            return latest is null
                ? new IncidentSummary(null, null)
                : new IncidentSummary(latest.FullName, latest.LastWriteTimeUtc);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return new IncidentSummary(null, null);
        }
    }

    private static async Task<bool> HasUncleanSessionAsync(
        string recoveryRoot,
        bool gameRunning,
        bool bridgeLive,
        Acknowledgement? acknowledgement,
        CancellationToken cancellationToken)
    {
        if (gameRunning || bridgeLive)
        {
            return false;
        }

        var path = Path.Combine(recoveryRoot, "session.json");
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("completed", out var completed))
            {
                return false;
            }

            if (completed.ValueKind != JsonValueKind.False)
            {
                return false;
            }

            var lastWriteUtc = File.GetLastWriteTimeUtc(path);
            if (DateTime.UtcNow - lastWriteUtc <= TimeSpan.FromSeconds(15))
            {
                return false;
            }

            // Sessions last written before the last system boot are stale
            // state from a previous power cycle; they must not keep raising
            // the "abnormal exit" alert after a reboot.
            if (IsBeforeSystemBoot(lastWriteUtc))
            {
                return false;
            }

            if (acknowledgement is not null &&
                document.RootElement.TryGetProperty(
                    "sessionId",
                    out var sessionId) &&
                sessionId.ValueKind == JsonValueKind.String &&
                string.Equals(
                    acknowledgement.SessionId,
                    sessionId.GetString(),
                    StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static Acknowledgement? ReadAcknowledgement(string recoveryRoot)
    {
        var path = Path.Combine(recoveryRoot, "acknowledged.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return new Acknowledgement(
                root.TryGetProperty("sessionId", out var sessionId) &&
                sessionId.ValueKind == JsonValueKind.String
                    ? sessionId.GetString()
                    : null,
                root.TryGetProperty("incidentPath", out var incidentPath) &&
                incidentPath.ValueKind == JsonValueKind.String
                    ? incidentPath.GetString()
                    : null);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                JsonException)
        {
            return null;
        }
    }

    private static string? ReadSessionId(string recoveryRoot)
    {
        var path = Path.Combine(recoveryRoot, "session.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.TryGetProperty(
                    "sessionId",
                    out var sessionId) &&
                sessionId.ValueKind == JsonValueKind.String)
            {
                return sessionId.GetString();
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                JsonException)
        {
        }

        return null;
    }

    private static bool IsSessionAcknowledged(
        Acknowledgement? acknowledgement,
        string? sessionId)
    {
        return acknowledgement is not null &&
               !string.IsNullOrWhiteSpace(sessionId) &&
               string.Equals(
                   acknowledgement.SessionId,
                   sessionId,
                   StringComparison.Ordinal);
    }

    private static bool IsIncidentAcknowledged(
        Acknowledgement? acknowledgement,
        string? incidentPath)
    {
        return acknowledgement is not null &&
               !string.IsNullOrWhiteSpace(incidentPath) &&
               string.Equals(
                   acknowledgement.IncidentPath,
                   incidentPath,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBeforeSystemBoot(DateTime lastWriteUtc)
    {
        try
        {
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            var bootUtc = DateTime.UtcNow - uptime;
            return lastWriteUtc < bootUtc.AddSeconds(-30);
        }
        catch
        {
            return false;
        }
    }

    private sealed record CheckpointSummary(
        int Count,
        long Bytes,
        string? LatestPath,
        DateTimeOffset? LatestAt);

    private sealed record IncidentSummary(
        string? Path,
        DateTimeOffset? At);

    private sealed record Acknowledgement(
        string? SessionId,
        string? IncidentPath);

    private sealed record WindowsEventEvidence(
        int EventId,
        DateTimeOffset OccurredAt,
        string? ProviderName,
        string Message);

    private sealed record SessionEvidence(
        string? SessionId,
        int? ProcessId,
        bool Completed,
        string? Status,
        string? ActiveOperation,
        string? ActiveSubject,
        string? LastSceneSubject,
        int OperationObjectCount,
        DateTimeOffset? OperationLastProgressAt,
        string? LastCheckpointPath,
        DateTimeOffset? UpdatedAt);
}
