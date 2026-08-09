namespace KoikatuManager.Core;

public sealed record ApplicationUpdateResult(
    string CurrentVersion,
    string LatestVersion,
    bool UpdateAvailable,
    string ReleaseUrl,
    DateTimeOffset? PublishedAt);

public interface IApplicationUpdateService
{
    Task<ApplicationUpdateResult> CheckAsync(
        string currentVersion,
        CancellationToken cancellationToken);
}
