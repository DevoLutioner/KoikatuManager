using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class OfficialModSourceService(
    IGameInstanceService instances) : IOfficialModSourceService
{
    private const long MaximumDownloadBytes = 8L * 1024 * 1024 * 1024;
    private const long MaximumExtractedBytes = 12L * 1024 * 1024 * 1024;
    private static readonly string[] RepositoryWhitelist =
    {
        "IllusionMods/KK_Plugins",
        "IllusionMods/BepisPlugins",
        "IllusionMods/IllusionFixes",
        "IllusionMods/KKManager",
        "ManlyMarco/KK-HF_Patch"
    };
    private readonly HttpClient _http = CreateClient();

    public async Task<IReadOnlyList<OnlineModCandidate>> SearchAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var normalized = query?.Trim() ?? string.Empty;
        if (normalized.Length < 2)
        {
            throw new ArgumentException("联网搜索至少需要两个字符。", nameof(query));
        }

        var candidates = new List<OnlineModCandidate>();
        foreach (var repository in RepositoryWhitelist)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var response = await _http.GetAsync(
                    $"https://api.github.com/repos/{repository}/releases?per_page=10",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            foreach (var release in document.RootElement.EnumerateArray())
            {
                var tag = GetString(release, "tag_name") ?? "unknown";
                var releaseName = GetString(release, "name") ?? tag;
                var webUrl = GetString(release, "html_url") ??
                             $"https://github.com/{repository}/releases";
                if (!release.TryGetProperty("assets", out var assets) ||
                    assets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var asset in assets.EnumerateArray())
                {
                    var assetName = GetString(asset, "name") ?? string.Empty;
                    if (!IsInstallableAsset(assetName) ||
                        !ContainsQuery(repository, releaseName, tag, assetName, normalized))
                    {
                        continue;
                    }

                    var downloadUrl = GetString(asset, "browser_download_url");
                    if (string.IsNullOrWhiteSpace(downloadUrl) ||
                        !IsWhitelistedDownload(repository, downloadUrl))
                    {
                        continue;
                    }

                    var size = asset.TryGetProperty("size", out var sizeElement) &&
                               sizeElement.TryGetInt64(out var parsedSize)
                        ? parsedSize
                        : 0;
                    candidates.Add(new OnlineModCandidate(
                        "github-official",
                        repository,
                        $"{repository} · {releaseName}",
                        tag,
                        assetName,
                        downloadUrl,
                        size,
                        webUrl));
                }
            }
        }

        return candidates
            .OrderBy(candidate => candidate.Repository, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.AssetName, StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();
    }

    public async Task<DownloadedModPackage> DownloadAsync(
        GameInstanceId instance,
        OnlineModCandidate candidate,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        ValidateCandidate(candidate);
        var stagingRoot = Path.Combine(
            ManagerPaths.GetDownloadRoot(instance),
            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" +
            Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stagingRoot);
        var destination = Path.Combine(stagingRoot, SanitizeFileName(candidate.AssetName));
        using var response = await _http.GetAsync(
                candidate.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length > MaximumDownloadBytes)
        {
            throw new InvalidDataException("下载文件超过 8 GB 安全上限。");
        }

        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken)
                         .ConfigureAwait(false))
        await using (var target = new FileStream(
                         destination,
                         FileMode.CreateNew,
                         FileAccess.Write,
                         FileShare.None,
                         1024 * 1024,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[1024 * 1024];
            long copied = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                copied += read;
                if (copied > MaximumDownloadBytes)
                {
                    throw new InvalidDataException("下载流超过 8 GB 安全上限。");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                int? percent = length is > 0
                    ? (int)Math.Min(100, copied * 100 / length.Value)
                    : null;
                progress?.Report(new ScanProgressEvent(
                    instance,
                    $"正在下载 {candidate.AssetName}：{FormatBytes(copied)}",
                    percent));
            }
        }

        var installable = await InspectAndExtractAsync(
                destination,
                stagingRoot,
                cancellationToken)
            .ConfigureAwait(false);
        if (installable.Count == 0)
        {
            throw new InvalidDataException("下载包内没有可安装的 .zipmod 或 .dll。");
        }

        var hash = await HashAsync(destination, cancellationToken).ConfigureAwait(false);
        return new DownloadedModPackage(
            candidate.ProviderId,
            candidate.DownloadUrl,
            destination,
            hash,
            new FileInfo(destination).Length,
            installable);
    }

    public OperationPlan BuildInstallPlan(
        GameInstanceId instance,
        DownloadedModPackage package)
    {
        if (!package.ProviderId.Equals("github-official", StringComparison.Ordinal) ||
            !IsInsideDownloadRoot(instance, package.StagingPath) ||
            !File.Exists(package.StagingPath))
        {
            throw new InvalidOperationException("下载包不属于受信任的当前实例暂存区。");
        }

        var descriptor = instances.Get(instance);
        var modRoot = descriptor.ModRoots.FirstOrDefault() ??
                      Path.Combine(descriptor.RootPath, "mods");
        var pluginRoot = Path.Combine(
            descriptor.BepInExPath,
            "plugins",
            "KoikatuManager Downloads");
        var steps = package.InstallableFiles.Select((source, index) =>
        {
            if (!IsInsideDownloadRoot(instance, source) || !File.Exists(source))
            {
                throw new InvalidOperationException($"安装源越过下载暂存区：{source}");
            }

            var extension = Path.GetExtension(source);
            var destinationFolder = extension.Equals(".zipmod", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(modRoot, "KoikatuManager Downloads")
                : pluginRoot;
            return new OperationStep(
                $"install-{index + 1}",
                OperationKind.CopyFile,
                source,
                Path.Combine(destinationFolder, Path.GetFileName(source)),
                $"已安装 {Path.GetFileName(source)}");
        }).ToArray();
        return new OperationPlan(
            $"official-install-{Guid.NewGuid():N}",
            instance,
            "official-mod-source",
            $"安装白名单下载包：{Path.GetFileName(package.StagingPath)}",
            RiskLevel.High,
            true,
            true,
            true,
            steps);
    }

    private static async Task<IReadOnlyList<string>> InspectAndExtractAsync(
        string downloadedPath,
        string stagingRoot,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(downloadedPath);
        if (extension.Equals(".zipmod", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { downloadedPath };
        }

        if (!extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<string>();
        }

        var extractedRoot = Path.Combine(stagingRoot, "extracted");
        Directory.CreateDirectory(extractedRoot);
        var results = new List<string>();
        long extractedBytes = 0;
        using var archive = ZipFile.OpenRead(downloadedPath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entryExtension = Path.GetExtension(entry.Name);
            if (!entryExtension.Equals(".zipmod", StringComparison.OrdinalIgnoreCase) &&
                !entryExtension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            extractedBytes += entry.Length;
            if (extractedBytes > MaximumExtractedBytes || results.Count >= 500)
            {
                throw new InvalidDataException("压缩包解压规模超过安全上限。");
            }

            var kindFolder = entryExtension.Equals(".zipmod", StringComparison.OrdinalIgnoreCase)
                ? "mods"
                : "plugins";
            var destinationFolder = Path.Combine(extractedRoot, kindFolder);
            Directory.CreateDirectory(destinationFolder);
            var safeName = SanitizeFileName(entry.Name);
            var destination = GetUniquePath(destinationFolder, safeName);
            await using var source = entry.Open();
            await using var target = new FileStream(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            results.Add(destination);
        }

        return results;
    }

    private static void ValidateCandidate(OnlineModCandidate candidate)
    {
        if (!candidate.ProviderId.Equals("github-official", StringComparison.Ordinal) ||
            !RepositoryWhitelist.Contains(candidate.Repository, StringComparer.OrdinalIgnoreCase) ||
            !IsWhitelistedDownload(candidate.Repository, candidate.DownloadUrl) ||
            !IsInstallableAsset(candidate.AssetName))
        {
            throw new InvalidOperationException("候选下载不属于内置官方白名单。");
        }
    }

    private static bool IsWhitelistedDownload(string repository, string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith(
            $"/{repository}/releases/download/",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsInstallableAsset(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".zipmod", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsQuery(
        string repository,
        string releaseName,
        string tag,
        string asset,
        string query) =>
        repository.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        releaseName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        tag.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        asset.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool IsInsideDownloadRoot(GameInstanceId instance, string path)
    {
        var root = Path.GetFullPath(ManagerPaths.GetDownloadRoot(instance))
            .TrimEnd(Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(
            root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeFileName(string name)
    {
        var fileName = Path.GetFileName(name);
        var characters = fileName.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character).ToArray();
        var result = new string(characters).Trim();
        return string.IsNullOrWhiteSpace(result) ? "download.bin" : result;
    }

    private static string GetUniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 2; index < 1000; index++)
        {
            path = Path.Combine(directory, $"{stem}_{index}{extension}");
            if (!File.Exists(path))
            {
                return path;
            }
        }

        throw new IOException($"无法为解压文件生成唯一名称：{fileName}");
    }

    private static async Task<string> HashAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(20)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("KoikatuManager", "3.8.0"));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string FormatBytes(long bytes)
    {
        var value = (double)bytes;
        var units = new[] { "B", "KB", "MB", "GB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
