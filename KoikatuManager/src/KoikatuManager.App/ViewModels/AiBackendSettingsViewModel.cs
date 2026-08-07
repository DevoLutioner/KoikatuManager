using KoikatuManager.Core;
using KoikatuManager.Infrastructure;

namespace KoikatuManager.App.ViewModels;

public sealed class AiBackendSettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _settings;
    private readonly AiBackendOptionsProvider _provider;
    private NamedOption<AiBackendKind> _selectedBackend;
    private string _selectedModel;
    private string _deepSeekApiKey;
    private string _opencodeModel;
    private string _statusText;

    public AiBackendSettingsViewModel(
        ISettingsStore settings,
        AiBackendOptionsProvider provider)
    {
        _settings = settings;
        _provider = provider;
        var current = provider.Current;
        _selectedBackend = BackendOptions.First(item =>
            item.Value == current.Kind);
        _selectedModel = string.IsNullOrWhiteSpace(current.DeepSeekModel)
            ? "deepseek-chat"
            : current.DeepSeekModel;
        _deepSeekApiKey = current.DeepSeekApiKey;
        _opencodeModel = current.OpencodeModel;
        _statusText = BuildStatusText(saveState: false);
        SaveCommand = new AsyncRelayCommand(
            SaveAsync,
            () => true,
            OnError);
    }

    public IReadOnlyList<NamedOption<AiBackendKind>> BackendOptions { get; } =
        new[]
        {
            new NamedOption<AiBackendKind>(AiBackendKind.Codex, "Codex 桌面版"),
            new NamedOption<AiBackendKind>(AiBackendKind.DeepSeek, "DeepSeek API"),
            new NamedOption<AiBackendKind>(AiBackendKind.Opencode, "opencode CLI")
        };

    public IReadOnlyList<string> ModelOptions { get; } =
        new[] { "deepseek-chat", "deepseek-reasoner" };

    public AsyncRelayCommand SaveCommand { get; }

    public NamedOption<AiBackendKind> SelectedBackend
    {
        get => _selectedBackend;
        set
        {
            if (SetProperty(ref _selectedBackend, value))
            {
                OnPropertyChanged(nameof(BackendLabel));
                ApplyImmediately();
            }
        }
    }

    public string BackendLabel => SelectedBackend.Value switch
    {
        AiBackendKind.DeepSeek => "DeepSeek",
        AiBackendKind.Opencode => "opencode",
        _ => "Codex"
    };

    public string SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (SetProperty(ref _selectedModel, value))
            {
                ApplyImmediately();
            }
        }
    }

    public string DeepSeekApiKey
    {
        get => _deepSeekApiKey;
        set
        {
            if (SetProperty(ref _deepSeekApiKey, value))
            {
                ApplyImmediately();
            }
        }
    }

    public string OpencodeModel
    {
        get => _opencodeModel;
        set
        {
            if (SetProperty(ref _opencodeModel, value))
            {
                ApplyImmediately();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private void ApplyImmediately()
    {
        _provider.Update(new AiBackendOptions(
            SelectedBackend.Value,
            DeepSeekApiKey.Trim(),
            SelectedModel,
            OpencodeModel.Trim()));
        StatusText = BuildStatusText(saveState: false);
    }

    private string BuildStatusText(bool saveState)
    {
        var keyMissing = SelectedBackend.Value == AiBackendKind.DeepSeek &&
                         string.IsNullOrWhiteSpace(DeepSeekApiKey);
        var core = SelectedBackend.Value switch
        {
            AiBackendKind.DeepSeek =>
                $"当前后端：DeepSeek API（{SelectedModel}）" +
                (keyMissing ? "；尚未填写 API Key" : string.Empty),
            AiBackendKind.Opencode => BuildOpencodeStatusText(),
            _ => "当前后端：Codex 桌面版"
        };
        return saveState ? core + "；已保存到本机设置" : core;
    }

    private string BuildOpencodeStatusText()
    {
        var model = OpencodeModel.Trim();
        if (string.IsNullOrWhiteSpace(model))
        {
            return "当前后端：opencode CLI（使用 opencode 默认模型）";
        }

        var invalid = model.Contains(' ') ||
                      !model.Contains('/', StringComparison.Ordinal);
        return "当前后端：opencode CLI（" + model + "）" +
               (invalid ? "；模型格式应为 provider/model" : string.Empty);
    }

    private async Task SaveAsync()
    {
        var current = await _settings.LoadAsync(CancellationToken.None)
            .ConfigureAwait(true);
        var updated = current with
        {
            AiBackend = SelectedBackend.Value,
            DeepSeekApiKey = DeepSeekApiKey.Trim(),
            DeepSeekModel = SelectedModel,
            OpencodeModel = OpencodeModel.Trim()
        };
        await _settings.SaveAsync(updated, CancellationToken.None)
            .ConfigureAwait(true);
        StatusText = BuildStatusText(saveState: true);
    }

    private void OnError(Exception exception)
    {
        StatusText = "保存 AI 后端设置失败：" + exception.Message;
    }
}
