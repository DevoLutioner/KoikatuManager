using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

/// <summary>
/// 统一执行 AI 分析请求：Codex 桌面版走只读临时会话，DeepSeek 走官方 API。
/// 两种后端都只把脱敏提示词发给远端，并写入相同的结构化报告路径。
/// </summary>
public static class AiExecutionHost
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly object ExecutableCacheGate = new();
    private static readonly TimeSpan ExecutableCacheTtl = TimeSpan.FromSeconds(60);
    private static string? _codexExecutableCache;
    private static DateTimeOffset _codexExecutableCacheUntil;
    private static string? _opencodeExecutableCache;
    private static DateTimeOffset _opencodeExecutableCacheUntil;

    public static string? FindTrustedCodexExecutable() =>
        FindTrustedExecutable(
            _codexExecutableCache,
            _codexExecutableCacheUntil,
            () => FindTrustedCodexExecutableCore(),
            (value, until) =>
            {
                _codexExecutableCache = value;
                _codexExecutableCacheUntil = until;
            });

    private static string? FindTrustedCodexExecutableCore()
    {
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var trustedRoot = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        if (!Directory.Exists(trustedRoot))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(
                    trustedRoot,
                    "codex.exe",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    })
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Select(info => info.FullName)
                .FirstOrDefault();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindTrustedExecutable(
        string? cached,
        DateTimeOffset cachedUntil,
        Func<string?> find,
        Action<string?, DateTimeOffset> store)
    {
        lock (ExecutableCacheGate)
        {
            if (DateTimeOffset.UtcNow < cachedUntil)
            {
                return cached;
            }
        }

        var result = find();
        lock (ExecutableCacheGate)
        {
            store(result, DateTimeOffset.UtcNow + ExecutableCacheTtl);
        }

        return result;
    }

    public static string? ResolveBackendExecutable(AiBackendKind kind) =>
        kind switch
        {
            AiBackendKind.Opencode => FindTrustedOpencodeExecutable(),
            _ => FindTrustedCodexExecutable()
        };

    public static string? FindTrustedOpencodeExecutable() =>
        FindTrustedExecutable(
            _opencodeExecutableCache,
            _opencodeExecutableCacheUntil,
            () => FindTrustedOpencodeExecutableCore(),
            (value, until) =>
            {
                _opencodeExecutableCache = value;
                _opencodeExecutableCacheUntil = until;
            });

    private static string? FindTrustedOpencodeExecutableCore()
    {
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            Path.Combine(localAppData, "Programs", "opencode"),
            Path.Combine(localAppData, "opencode"),
            Path.Combine(appData, "npm"),
            Path.Combine(userProfile, ".bun", "bin"),
            Path.Combine(userProfile, "scoop", "shims")
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                var found = Directory.EnumerateFiles(
                        root,
                        "opencode.exe",
                        new EnumerationOptions
                        {
                            RecurseSubdirectories = false,
                            IgnoreInaccessible = true,
                            AttributesToSkip = FileAttributes.ReparsePoint
                        })
                    .Concat(Directory.EnumerateFiles(
                        root,
                        "opencode.cmd",
                        new EnumerationOptions
                        {
                            RecurseSubdirectories = false,
                            IgnoreInaccessible = true,
                            AttributesToSkip = FileAttributes.ReparsePoint
                        }))
                    .OrderBy(path => path.EndsWith(
                        ".exe",
                        StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .FirstOrDefault();
                if (found is not null)
                {
                    return found;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // Other roots can still provide the executable.
            }
        }

        foreach (var name in new[] { "opencode.exe", "opencode.cmd", "opencode.bat" })
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "where.exe",
                    Arguments = name,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var process = new Process { StartInfo = startInfo };
                if (!process.Start())
                {
                    continue;
                }

                var output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(5000))
                {
                    TryKill(process);
                    continue;
                }

                var candidate = output
                    .Split(new[] { '\r', '\n' },
                        StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(File.Exists);
                if (candidate is not null)
                {
                    return candidate.Trim();
                }
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or
                    System.ComponentModel.Win32Exception or IOException)
            {
                // PATH lookup is optional.
            }
        }

        return null;
    }

    public static string GetDestinationLabel(AiBackendKind kind) =>
        kind switch
        {
            AiBackendKind.DeepSeek => "DeepSeek API",
            AiBackendKind.Opencode => "opencode CLI",
            _ => "OpenAI Codex"
        };

    public static async Task ExecuteAsync(
        AiBackendOptions options,
        string analysisLabel,
        string prompt,
        string schemaJson,
        string schemaPath,
        string reportPath,
        string stdoutPath,
        string stderrPath,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? imagePaths = null)
    {
        if (options.Kind == AiBackendKind.DeepSeek)
        {
            await RunDeepSeekAsync(
                    options,
                    analysisLabel,
                    prompt,
                    schemaJson,
                    reportPath,
                    stdoutPath,
                stderrPath,
                timeout,
                cancellationToken)
            .ConfigureAwait(false);
            return;
        }

        if (options.Kind == AiBackendKind.Opencode)
        {
            await RunOpencodeAsync(
                    analysisLabel,
                    prompt,
                    schemaJson,
                    reportPath,
                    stdoutPath,
                    stderrPath,
                    timeout,
                    cancellationToken,
                    options.OpencodeModel,
                    imagePaths)
                .ConfigureAwait(false);
            return;
        }

        imagePaths ??= Array.Empty<string>();
        await RunCodexAsync(
                analysisLabel,
                prompt,
                schemaPath,
                reportPath,
                stdoutPath,
                stderrPath,
                timeout,
                cancellationToken,
                imagePaths)
            .ConfigureAwait(false);
    }

    private static async Task RunCodexAsync(
        string analysisLabel,
        string prompt,
        string schemaPath,
        string reportPath,
        string stdoutPath,
        string stderrPath,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyList<string> imagePaths)
    {
        var executable = FindTrustedCodexExecutable() ??
                         throw new InvalidOperationException(
                             "未找到 Codex 桌面版内置命令行程序；请先安装或更新 Codex。");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(reportPath) ??
                               AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[]
                 {
                     "exec",
                     "--ephemeral",
                     "--ignore-user-config",
                     "--skip-git-repo-check",
                     "--sandbox",
                     "read-only",
                     "--color",
                     "never",
                     "--output-schema",
                     schemaPath,
                     "--output-last-message",
                     reportPath,
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }
        foreach (var imagePath in imagePaths)
        {
            startInfo.ArgumentList.Add("--image");
            startInfo.ArgumentList.Add(imagePath);
        }
        startInfo.ArgumentList.Add("-");

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"无法启动 Codex {analysisLabel} 分析进程。");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.StandardInput.WriteAsync(prompt.AsMemory(), cancellationToken)
            .ConfigureAwait(false);
        process.StandardInput.Close();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            throw new TimeoutException(
                $"Codex {analysisLabel} 分析超过 {timeout.TotalMinutes:0} 分钟，已终止临时会话。");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        await File.WriteAllTextAsync(
                stdoutPath,
                stdout,
                new UTF8Encoding(false),
                cancellationToken)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(
                stderrPath,
                stderr,
                new UTF8Encoding(false),
                cancellationToken)
            .ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Codex {analysisLabel} 分析失败（退出码 {process.ExitCode}）：" +
                Tail(stderr, 1200));
        }
        if (!File.Exists(reportPath))
        {
            throw new InvalidDataException(
                $"Codex 已结束，但没有生成 {analysisLabel} 分析报告。");
        }
    }

    private static async Task RunOpencodeAsync(
        string analysisLabel,
        string prompt,
        string schemaJson,
        string reportPath,
        string stdoutPath,
        string stderrPath,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string configuredModel,
        IReadOnlyList<string>? imagePaths)
    {
        var executable = FindTrustedOpencodeExecutable() ??
                         throw new InvalidOperationException(
                             "未找到 opencode 命令行程序；请先安装 opencode CLI" +
                             "（例如 npm install -g opencode-ai 或 scoop install opencode）。");
        var userContent =
            prompt +
            Environment.NewLine + Environment.NewLine +
            "严格按照下面的 JSON Schema 输出；只输出一个 JSON 对象，" +
            "不要输出 Markdown 代码块或额外说明：" +
            Environment.NewLine +
            schemaJson;

        var arguments = new List<string> { "run" };
        var model = string.IsNullOrWhiteSpace(configuredModel)
            ? null
            : configuredModel.Trim();
        if (model is not null)
        {
            arguments.Add("--model");
            arguments.Add(model);
        }

        foreach (var imagePath in imagePaths ?? Array.Empty<string>())
        {
            arguments.Add("--file");
            arguments.Add(imagePath);
        }

        var isCommandShim = executable.EndsWith(
            ".cmd",
            StringComparison.OrdinalIgnoreCase) ||
            executable.EndsWith(
                ".bat",
                StringComparison.OrdinalIgnoreCase);
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetDirectoryName(reportPath) ??
                               AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (isCommandShim)
        {
            startInfo.FileName = "cmd.exe";
            var commandLine = "\"\"" + executable + "\"";
            foreach (var argument in arguments)
            {
                commandLine += " " +
                               (argument.Contains(' ')
                                   ? "\"" + argument + "\""
                                   : argument);
            }

            commandLine += "\"";
            startInfo.Arguments = "/d /s /c " + commandLine;
        }
        else
        {
            startInfo.FileName = executable;
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException(
                $"无法启动 opencode {analysisLabel} 分析进程。");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.StandardInput.WriteAsync(userContent.AsMemory(), cancellationToken)
            .ConfigureAwait(false);
        process.StandardInput.Close();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException(
                $"opencode {analysisLabel} 分析超过 {timeout.TotalMinutes:0} 分钟，已终止临时会话。");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        await File.WriteAllTextAsync(
                stdoutPath,
                stdout,
                new UTF8Encoding(false),
                cancellationToken)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(
                stderrPath,
                stderr,
                new UTF8Encoding(false),
                cancellationToken)
            .ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"opencode {analysisLabel} 分析失败（退出码 {process.ExitCode}）：" +
                Tail(stderr, 1200));
        }

        var content = ExtractDeepSeekContent(stdout);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidDataException(
                $"opencode 没有返回可解析的 {analysisLabel} 分析内容。");
        }

        await File.WriteAllTextAsync(
                reportPath,
                content,
                new UTF8Encoding(false),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task RunDeepSeekAsync(
        AiBackendOptions options,
        string analysisLabel,
        string prompt,
        string schemaJson,
        string reportPath,
        string stdoutPath,
        string stderrPath,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.DeepSeekApiKey))
        {
            throw new InvalidOperationException(
                "未配置 DeepSeek API Key；请在左侧“AI 分析后端”面板中填写。");
        }

        var model = string.IsNullOrWhiteSpace(options.DeepSeekModel)
            ? "deepseek-chat"
            : options.DeepSeekModel.Trim();
        var userContent =
            prompt +
            Environment.NewLine + Environment.NewLine +
            "严格按照下面的 JSON Schema 输出；只输出一个 JSON 对象，" +
            "不要输出 Markdown 代码块或额外说明：" +
            Environment.NewLine +
            schemaJson;
        var requestBody = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "system",
                    ["content"] =
                        "你是 Koikatu/BepInEx 游戏管理分析助手。" +
                        "只依据用户提供的脱敏事实回答问题，绝不虚构文件操作或下载结果。"
                },
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = userContent
                }
            },
            ["temperature"] = 0.2,
            ["max_tokens"] = 8192,
            ["stream"] = false
        };
        if (!model.Equals("deepseek-reasoner", StringComparison.OrdinalIgnoreCase))
        {
            requestBody["response_format"] = new Dictionary<string, object?>
            {
                ["type"] = "json_object"
            };
        }

        using var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", options.DeepSeekApiKey.Trim());
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KoikatuManager/3.8.0");
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.deepseek.com/chat/completions")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(requestBody, RequestJsonOptions),
                Encoding.UTF8,
                "application/json")
        };

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(httpRequest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"DeepSeek {analysisLabel} 分析超过 {timeout.TotalMinutes:0} 分钟，已取消。");
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidOperationException(
                $"无法连接 DeepSeek API：{exception.Message}");
        }

        using (response)
        {
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            await File.WriteAllTextAsync(
                    stdoutPath,
                    responseText,
                    new UTF8Encoding(false),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                await File.WriteAllTextAsync(
                        stderrPath,
                        responseText,
                        new UTF8Encoding(false),
                        cancellationToken)
                    .ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"DeepSeek API 请求失败（HTTP {(int)response.StatusCode}）：" +
                    Tail(responseText, 1200));
            }

            var content = ExtractDeepSeekContent(responseText);
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new InvalidDataException(
                    "DeepSeek 没有返回可解析的分析内容。");
            }

            await File.WriteAllTextAsync(
                    reportPath,
                    content,
                    new UTF8Encoding(false),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public static string? ExtractDeepSeekContent(string responseJson)
    {
        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return null;
        }

        var message = choices[0].TryGetProperty("message", out var messageElement)
            ? messageElement
            : default;
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var contentElement) ||
            contentElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = contentElement.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = value.IndexOf('\n');
            value = firstNewline >= 0
                ? value[(firstNewline + 1)..]
                : value[3..];
            value = value.Trim();
            if (value.EndsWith("```", StringComparison.Ordinal))
            {
                value = value[..^3].Trim();
            }
        }

        return value;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or
                System.ComponentModel.Win32Exception)
        {
            // The process may have exited after the cancellation check.
        }
    }

    private static string Tail(string value, int maximumLength) =>
        value.Length <= maximumLength
            ? value
            : value[^maximumLength..];
}
