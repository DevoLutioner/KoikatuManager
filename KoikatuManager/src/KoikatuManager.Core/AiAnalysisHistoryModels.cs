namespace KoikatuManager.Core;

public interface IAiAnalysisHistoryStore
{
    Task<IReadOnlyList<PluginAiAnalysisResult>> LoadPluginHistoryAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ReShadeAiAnalysisResult>> LoadReShadeHistoryAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RunAiAnalysisResult>> LoadRunHistoryAsync(
        GameInstanceId instance,
        CancellationToken cancellationToken);
}
