using System.Diagnostics;
using System.Text.Json;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public static class WindowsPowerShellLocator
{
    public static string GetExecutablePath()
    {
        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var path = Path.Combine(
            systemDirectory,
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
        {
            throw new FileNotFoundException(
                "The fixed Windows PowerShell executable is missing.",
                path);
        }

        return path;
    }
}

public sealed class PowerShellAutoRepairAdapter(
    IGameInstanceService instances) : IToolAdapter
{
    private static readonly HashSet<string> AllowedOperations =
        new(StringComparer.OrdinalIgnoreCase) { "Preflight", "Apply", "Postflight", "Scan", "Restore" };

    public string Id => "auto-repair";

    public async Task<ToolResult> ExecuteAsync(
        ToolRequest request,
        IProgress<ToolEvent>? progress,
        CancellationToken cancellationToken)
    {
        if (!AllowedOperations.Contains(request.Operation))
        {
            throw new InvalidOperationException($"Unsupported auto-repair operation: {request.Operation}");
        }

        var maintenanceRoot = ManagerPaths.GetMaintenanceRoot();
        var script = request.Operation.Equals("Restore", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(maintenanceRoot, "Restore-KoikatuAutoRepair.ps1")
            : Path.Combine(maintenanceRoot, "Invoke-KoikatuAutoRepair.ps1");
        if (!File.Exists(script))
        {
            throw new FileNotFoundException("The fixed auto-repair backend is missing.", script);
        }

        var startInfo = CreatePowerShellStartInfo(script);
        var descriptor = instances.Get(request.Instance);
        if (request.Operation.Equals("Restore", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add("-Instance");
            startInfo.ArgumentList.Add(request.Instance.ToString());
            startInfo.ArgumentList.Add("-RunId");
            startInfo.ArgumentList.Add(GetRequiredArgument(request, "RunId"));
            startInfo.ArgumentList.Add("-ConfirmRestore");
            startInfo.ArgumentList.Add("-OutputFormat");
            startInfo.ArgumentList.Add("JsonLines");
            AddFixedPathArgument(startInfo, "GameRoot", descriptor.RootPath);
            AddFixedPathArgument(
                startInfo,
                "ProfilesRoot",
                ManagerPaths.GetAutoRepairBaseRoot());
        }
        else
        {
            startInfo.ArgumentList.Add("-Mode");
            startInfo.ArgumentList.Add(request.Operation);
            startInfo.ArgumentList.Add("-Instance");
            startInfo.ArgumentList.Add(request.Instance.ToString());
            startInfo.ArgumentList.Add("-App");
            startInfo.ArgumentList.Add(request.Application.ToString());
            startInfo.ArgumentList.Add("-OutputFormat");
            startInfo.ArgumentList.Add("JsonLines");
            AddFixedPathArgument(startInfo, "GameRoot", descriptor.RootPath);
            AddFixedPathArgument(
                startInfo,
                "ProfilesRoot",
                ManagerPaths.GetAutoRepairBaseRoot());

            AddValueArgument(startInfo, request, "RepairMode");
            AddValueArgument(startInfo, request, "RunId");
            AddValueArgument(startInfo, request, "ActionIds");
            AddValueArgument(startInfo, request, "ExitCode");
            AddValueArgument(startInfo, request, "DurationSeconds");
            if (request.Arguments.TryGetValue("SkipOnlineCheck", out var skip) &&
                bool.TryParse(skip, out var shouldSkip) &&
                shouldSkip)
            {
                startInfo.ArgumentList.Add("-SkipOnlineCheck");
            }
        }

        return await RunJsonToolAsync(startInfo, progress, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ToolResult> RunJsonToolAsync(
        ProcessStartInfo startInfo,
        IProgress<ToolEvent>? progress,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start the PowerShell backend.");
        }

        var findings = new List<HealthFinding>();
        var messages = new List<string>();
        string? runId = null;
        string? reportPath = null;
        var blocked = false;

        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    lock (messages)
                    {
                        messages.Add(line);
                    }

                    progress?.Report(new ToolEvent(
                        ManagerApi.BackendProtocolVersion,
                        "log",
                        DateTimeOffset.Now,
                        JsonSerializer.Serialize(new { level = "error", message = line })));
                }
            }
        }, cancellationToken);

        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var schema = root.TryGetProperty("schemaVersion", out var schemaElement)
                    ? schemaElement.GetInt32()
                    : 0;
                var type = root.GetProperty("type").GetString() ?? "unknown";
                var timestamp = root.TryGetProperty("timestamp", out var timeElement) &&
                                timeElement.TryGetDateTimeOffset(out var parsedTime)
                    ? parsedTime
                    : DateTimeOffset.Now;
                var data = root.TryGetProperty("data", out var dataElement)
                    ? dataElement
                    : default;
                var dataJson = data.ValueKind == JsonValueKind.Undefined ? "{}" : data.GetRawText();
                progress?.Report(new ToolEvent(schema, type, timestamp, dataJson));

                if (type.Equals("finding", StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(ParseFinding(data));
                }
                else if (type.Equals("log", StringComparison.OrdinalIgnoreCase) &&
                         data.TryGetProperty("message", out var messageElement))
                {
                    messages.Add(messageElement.GetString() ?? string.Empty);
                }
                else if (type.Equals("complete", StringComparison.OrdinalIgnoreCase))
                {
                    runId = TryGetString(data, "runId") ?? runId;
                    reportPath = TryGetString(data, "reportPath") ?? reportPath;
                    blocked = data.TryGetProperty("blocked", out var blockedElement) &&
                              blockedElement.ValueKind == JsonValueKind.True;
                }
            }
            catch (JsonException)
            {
                messages.Add(line);
                progress?.Report(new ToolEvent(
                    ManagerApi.BackendProtocolVersion,
                    "log",
                    DateTimeOffset.Now,
                    JsonSerializer.Serialize(new { level = "warning", message = line })));
            }
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stderrTask.ConfigureAwait(false);
        return new ToolResult(process.ExitCode, runId, reportPath, blocked, findings, messages);
    }

    private static HealthFinding ParseFinding(JsonElement data)
    {
        Enum.TryParse<FindingSeverity>(TryGetString(data, "severity"), true, out var severity);
        Enum.TryParse<RiskLevel>(TryGetString(data, "risk"), true, out var risk);
        return new HealthFinding(
            TryGetString(data, "id") ?? Guid.NewGuid().ToString("N"),
            TryGetString(data, "ruleId") ?? "unknown",
            severity,
            TryGetString(data, "category") ?? "General",
            TryGetString(data, "title") ?? "未命名问题",
            TryGetString(data, "description") ?? string.Empty,
            data.TryGetProperty("count", out var countElement) ? countElement.GetInt32() : 1,
            TryGetString(data, "evidence") ?? string.Empty,
            TryGetString(data, "actionId"),
            risk,
            data.TryGetProperty("canApply", out var canApplyElement) &&
            canApplyElement.ValueKind == JsonValueKind.True);
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(string script)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = WindowsPowerShellLocator.GetExecutablePath(),
            WorkingDirectory = Path.GetDirectoryName(script)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(script);
        return startInfo;
    }

    private static void AddValueArgument(ProcessStartInfo startInfo, ToolRequest request, string name)
    {
        if (!request.Arguments.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        startInfo.ArgumentList.Add("-" + name);
        startInfo.ArgumentList.Add(value);
    }

    private static void AddFixedPathArgument(
        ProcessStartInfo startInfo,
        string name,
        string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException(
                $"Fixed tool path is not absolute: {name}");
        }
        startInfo.ArgumentList.Add("-" + name);
        startInfo.ArgumentList.Add(Path.GetFullPath(path));
    }

    private static string GetRequiredArgument(ToolRequest request, string name) =>
        request.Arguments.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Required tool argument is missing: {name}");

    private static string? TryGetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var property) &&
        property.ValueKind != JsonValueKind.Null
            ? property.GetString()
            : null;
}

public sealed class ProfileLauncherAdapter(
    IGameInstanceService instances) : IToolAdapter
{
    public string Id => "profile-launcher";

    public async Task<ToolResult> ExecuteAsync(
        ToolRequest request,
        IProgress<ToolEvent>? progress,
        CancellationToken cancellationToken)
    {
        if (!request.Operation.Equals("Launch", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsupported launcher operation: {request.Operation}");
        }

        var script = Path.Combine(ManagerPaths.GetMaintenanceRoot(), "Start-KoikatuProfile.ps1");
        if (!File.Exists(script))
        {
            throw new FileNotFoundException("The fixed profile launcher is missing.", script);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = WindowsPowerShellLocator.GetExecutablePath(),
            WorkingDirectory = instances.Get(request.Instance).RootPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-Instance", request.Instance.ToString(),
                     "-App", request.Application.ToString(),
                     "-Resolution", GetArgument(request, "Resolution", "Profile"),
                     "-Mode", GetArgument(request, "WindowMode", "Profile")
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }
        startInfo.ArgumentList.Add("-GameRoot");
        startInfo.ArgumentList.Add(instances.Get(request.Instance).RootPath);
        startInfo.ArgumentList.Add("-ProfilesRoot");
        startInfo.ArgumentList.Add(Path.Combine(
            ManagerPaths.ProfileRoot,
            "RegistryProfiles"));

        if (request.Arguments.TryGetValue("Quality", out var quality))
        {
            startInfo.ArgumentList.Add("-Quality");
            startInfo.ArgumentList.Add(quality);
        }

        if (request.Arguments.TryGetValue("Monitor", out var monitor))
        {
            startInfo.ArgumentList.Add("-Monitor");
            startInfo.ArgumentList.Add(monitor);
        }

        using var process = new Process { StartInfo = startInfo };
        var startedAt = DateTimeOffset.Now;
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start the profile launcher.");
        }

        var messages = new List<string>();
        var outputTask = PumpAsync(process.StandardOutput, "info", messages, progress);
        var errorTask = PumpAsync(process.StandardError, "error", messages, progress);

        // Do not kill this child when the GUI closes: it owns registry restoration.
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
        var duration = DateTimeOffset.Now - startedAt;
        messages.Add($"Launcher completed in {duration:g}.");
        return new ToolResult(process.ExitCode, null, null, false, Array.Empty<HealthFinding>(), messages);
    }

    private static async Task PumpAsync(
        StreamReader reader,
        string level,
        ICollection<string> messages,
        IProgress<ToolEvent>? progress)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            lock (messages)
            {
                messages.Add(line);
            }

            progress?.Report(new ToolEvent(
                ManagerApi.BackendProtocolVersion,
                "log",
                DateTimeOffset.Now,
                JsonSerializer.Serialize(new { level, message = line })));
        }
    }

    private static string GetArgument(ToolRequest request, string name, string fallback) =>
        request.Arguments.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : fallback;
}
