using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed record AiBackendOptions(
    AiBackendKind Kind,
    string DeepSeekApiKey,
    string DeepSeekModel,
    string OpencodeModel);

public sealed class AiBackendOptionsProvider
{
    public AiBackendOptions Current { get; private set; } =
        new(AiBackendKind.Codex, "", "deepseek-chat", "");

    public event Action? Changed;

    public void Update(AiBackendOptions options)
    {
        Current = options;
        Changed?.Invoke();
    }
}
