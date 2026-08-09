using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class ApplicationUpdateService : IApplicationUpdateService
{
    public const string LatestReleaseApiUrl =
        "https://api.github.com/repos/DevoLutioner/KoikatuManager/releases/latest";

    private static readonly HttpClient SharedClient = CreateClient();
    private readonly HttpClient _client;

    public ApplicationUpdateService(HttpClient? client = null)
    {
        _client = client ?? SharedClient;
    }

    public async Task<ApplicationUpdateResult> CheckAsync(
        string currentVersion,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            LatestReleaseApiUrl);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        using var response = await _client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(
                stream,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub 返回了空的版本信息。");

        if (string.IsNullOrWhiteSpace(release.TagName) ||
            string.IsNullOrWhiteSpace(release.HtmlUrl))
        {
            throw new InvalidDataException("GitHub 版本信息缺少标签或下载地址。");
        }

        return new ApplicationUpdateResult(
            NormalizeDisplayVersion(currentVersion),
            NormalizeDisplayVersion(release.TagName),
            IsNewerRelease(currentVersion, release.TagName),
            release.HtmlUrl,
            release.PublishedAt);
    }

    public static bool IsNewerRelease(string currentVersion, string releaseTag)
    {
        var current = ParseVersion(currentVersion);
        var latest = ParseVersion(releaseTag);
        return latest > current;
    }

    private static Version ParseVersion(string value)
    {
        var normalized = NormalizeDisplayVersion(value);
        var separator = normalized.IndexOfAny(['-', '+']);
        if (separator >= 0)
        {
            normalized = normalized[..separator];
        }

        if (!Version.TryParse(normalized, out var version))
        {
            throw new FormatException($"无法识别版本号：{value}");
        }

        return version;
    }

    private static string NormalizeDisplayVersion(string value) =>
        value.Trim().TrimStart('v', 'V');

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("KoikatuManager", "3.8.1"));
        return client;
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("html_url")] string HtmlUrl,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt);
}
