using System.Diagnostics;

namespace KoikatuManager.Infrastructure;

internal static class JunctionOperations
{
    public static async Task CreateAsync(
        string linkPath,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(
            WindowsPowerShellLocator.GetExecutablePath())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(
            "New-Item -ItemType Junction -Path " +
            Quote(linkPath) +
            " -Target " +
            Quote(targetPath) +
            " | Out-Null");

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("无法启动 PowerShell 创建目录链接。");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException("创建目录链接超过 30 秒，已终止 PowerShell。");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var error = (await stderrTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
        {
            throw new IOException(
                $"创建目录链接失败：{linkPath} -> {targetPath}" +
                (string.IsNullOrWhiteSpace(error) ? string.Empty : $"（{error}）") +
                (string.IsNullOrWhiteSpace(stdout) ? string.Empty : $"（{stdout.Trim()}）"));
        }
    }

    private static string Quote(string value) =>
        "'" + value.Replace("'", "''") + "'";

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
            // The process may have exited between the check and the kill request.
        }
    }
}
