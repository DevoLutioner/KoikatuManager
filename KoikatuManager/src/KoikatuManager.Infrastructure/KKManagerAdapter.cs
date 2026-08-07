using System.Diagnostics;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class KKManagerAdapter(
    IGameInstanceService instances) : IToolAdapter
{
    public string Id => "kkmanager";

    public Task<ToolResult> ExecuteAsync(
        ToolRequest request,
        IProgress<ToolEvent>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.Operation.Equals("Launch", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"KKManager 适配器不支持操作：{request.Operation}");
        }

        if (request.Arguments.Count != 0)
        {
            throw new InvalidOperationException("KKManager 固定适配器不接受自定义参数。");
        }

        var root = instances.Get(request.Instance).RootPath;
        var executable = new[]
            {
                Path.Combine(root, "Tools", "KKManager", "KKManager.exe"),
                Path.Combine(root, "[UTILITY] KKManager", "KKManager.exe"),
                Path.Combine(root, "KKManager", "KKManager.exe"),
                Path.Combine(root, "KKManager.exe")
            }
            .FirstOrDefault(File.Exists);
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException(
                "当前实例没有找到受支持的 KKManager。",
                executable);
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = executable!,
            WorkingDirectory = Path.GetDirectoryName(executable!)!,
            UseShellExecute = true
        });
        progress?.Report(new ToolEvent(
            ManagerApi.BackendProtocolVersion,
            "log",
            DateTimeOffset.Now,
            "{\"level\":\"info\",\"message\":\"KKManager started\"}"));
        return Task.FromResult(new ToolResult(
            0,
            null,
            null,
            false,
            Array.Empty<HealthFinding>(),
            new[] { "KKManager 已启动。" }));
    }
}
