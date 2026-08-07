using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KoikatuManager.Core;

namespace KoikatuManager.Infrastructure;

public sealed class PluginUpdateService : IPluginUpdateService
{
    private const int SchemaVersion = 1;
    private const long MaximumDownloadBytes = 512L * 1024 * 1024;
    private const long MaximumExtractedBytes = 1024L * 1024 * 1024;
    private const int MaximumDllCount = 500;
    private const int MaximumNestedArchiveCount = 100;
    private const int MaximumArchiveDepth = 3;
    private static readonly IReadOnlySet<string> UpdateRepositoryWhitelist =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "IllusionMods/KK_Plugins",
            "IllusionMods/BepisPlugins",
            "IllusionMods/IllusionModdingAPI",
            "IllusionMods/IllusionFixes",
            "IllusionMods/HSPlugins"
        };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IGameInstanceService _instances;
    private readonly IEventBus _events;
    private readonly HttpClient _http;

    public PluginUpdateService(
        IGameInstanceService instances,
        IEventBus events,
        HttpClient? http = null)
    {
        _instances = instances;
        _events = events;
        _http = http ?? CreateHttpClient();
    }

    public async Task<PluginReleaseCatalog> GetReleasesAsync(
        GameInstanceId instance,
        PluginCatalogEntry plugin,
        bool refreshOnline,
        CancellationToken cancellationToken)
    {
        ValidatePluginOwnership(instance, plugin);
        var repository = plugin.Repository;
        if (string.IsNullOrWhiteSpace(repository) ||
            !UpdateRepositoryWhitelist.Contains(repository))
        {
            return new PluginReleaseCatalog(
                SchemaVersion,
                instance,
                plugin.Id,
                repository ?? string.Empty,
                DateTimeOffset.Now,
                Array.Empty<PluginReleaseDescriptor>(),
                false,
                "该插件没有可用于自动更新的内置官方仓库映射；仍可打开官方页面手动核对。");
        }

        var cached = await ReadCacheAsync(repository, cancellationToken)
            .ConfigureAwait(false);
        if (!refreshOnline)
        {
            return new PluginReleaseCatalog(
                SchemaVersion,
                instance,
                plugin.Id,
                repository,
                DateTimeOffset.Now,
                FilterReleases(cached, plugin),
                false,
                cached.Count == 0
                    ? "尚无历史版本缓存，请点击“联网读取历史版本”。"
                    : $"使用 {cached.Max(item => item.PublishedAt):yyyy-MM-dd} 的历史版本缓存。");
        }

        try
        {
            var online = await QueryRepositoryReleasesAsync(
                    repository,
                    cancellationToken)
                .ConfigureAwait(false);
            await SaveCacheAsync(repository, online, cancellationToken)
                .ConfigureAwait(false);
            var filtered = FilterReleases(online, plugin);
            return new PluginReleaseCatalog(
                SchemaVersion,
                instance,
                plugin.Id,
                repository,
                DateTimeOffset.Now,
                filtered,
                true,
                filtered.Count == 0
                    ? "官方仓库可达，但没有找到适用于 Koikatu 的可下载发布资产。"
                    : $"已从 {repository} 读取 {filtered.Count:N0} 个 Koikatu 历史发布资产。");
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException or TaskCanceledException)
        {
            var filtered = FilterReleases(cached, plugin);
            return new PluginReleaseCatalog(
                SchemaVersion,
                instance,
                plugin.Id,
                repository,
                DateTimeOffset.Now,
                filtered,
                false,
                filtered.Count == 0
                    ? $"官方版本查询失败且没有缓存：{exception.Message}"
                    : $"官方版本查询失败，已回退到本地缓存：{exception.Message}");
        }
    }

    public async Task<DownloadedPluginRelease> DownloadAsync(
        GameInstanceId instance,
        PluginCatalogSnapshot snapshot,
        PluginCatalogEntry plugin,
        PluginReleaseDescriptor release,
        IProgress<ScanProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        ValidatePluginOwnership(instance, plugin);
        ValidateRelease(release, plugin);
        if (snapshot.Instance != instance ||
            !snapshot.Entries.Any(item =>
                item.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("插件清单与当前实例或所选插件不一致。");
        }

        var stagingRoot = Path.Combine(
            ManagerPaths.GetPluginUpdateRoot(instance),
            DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" +
            Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stagingRoot);
        var packagePath = Path.Combine(
            stagingRoot,
            SanitizeFileName(release.AssetName));
        progress?.Report(new ScanProgressEvent(
            instance,
            $"正在下载官方发布资产：{release.AssetName}",
            1));

        using var response = await _http.GetAsync(
                release.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength > MaximumDownloadBytes)
        {
            throw new InvalidDataException("插件发布资产超过 512 MB 安全上限。");
        }

        await using (var source = await response.Content
                         .ReadAsStreamAsync(cancellationToken)
                         .ConfigureAwait(false))
        await using (var target = new FileStream(
                         packagePath,
                         FileMode.CreateNew,
                         FileAccess.Write,
                         FileShare.None,
                         1024 * 1024,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[1024 * 1024];
            long copied = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)
                       .ConfigureAwait(false)) > 0)
            {
                copied += read;
                if (copied > MaximumDownloadBytes)
                {
                    throw new InvalidDataException("插件下载流超过 512 MB 安全上限。");
                }
                await target.WriteAsync(
                        buffer.AsMemory(0, read),
                        cancellationToken)
                    .ConfigureAwait(false);
                var percent = contentLength is > 0
                    ? (int)Math.Clamp(copied * 55 / contentLength.Value, 1, 55)
                    : 25;
                progress?.Report(new ScanProgressEvent(
                    instance,
                    $"已下载 {FormatBytes(copied)} / " +
                    $"{(contentLength is > 0 ? FormatBytes(contentLength.Value) : "未知")}",
                    percent));
            }
        }

        var packageHash = await HashAsync(packagePath, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(release.ExpectedSha256) &&
            !packageHash.Equals(
                release.ExpectedSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "下载包 SHA-256 与 GitHub 发布资产摘要不一致，已拒绝继续。");
        }

        progress?.Report(new ScanProgressEvent(
            instance,
            "正在安全检查发布包与嵌套 ZIP，并读取 DLL 元数据…",
            60));
        var dllPaths = await ExtractDllsAsync(
                packagePath,
                stagingRoot,
                cancellationToken)
            .ConfigureAwait(false);
        var assemblies = new List<PluginPackageAssemblyDescriptor>(dllPaths.Count);
        for (var index = 0; index < dllPaths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            assemblies.Add(PluginCatalogService.InspectDownloadedAssembly(
                instance,
                dllPaths[index]));
            progress?.Report(new ScanProgressEvent(
                instance,
                $"读取下载包 DLL {index + 1:N0}/{dllPaths.Count:N0}：" +
                Path.GetFileName(dllPaths[index]),
                60 + (int)Math.Round((index + 1d) / dllPaths.Count * 30d)));
        }

        var assessment = AssessPackage(snapshot, plugin, release, assemblies);
        var result = new DownloadedPluginRelease(
            SchemaVersion,
            instance,
            plugin.Id,
            release,
            packagePath,
            packageHash,
            new FileInfo(packagePath).Length,
            assemblies,
            assessment.MatchingAssembly?.Path,
            assessment.MatchingPlugin?.Version,
            assessment.VersionDirection,
            assessment.CanReplace,
            assessment.Findings,
            DateTimeOffset.Now);
        await SaveDownloadManifestAsync(stagingRoot, result, cancellationToken)
            .ConfigureAwait(false);
        await _events.PublishAsync(new PluginReleaseDownloadedEvent(instance, result))
            .ConfigureAwait(false);
        progress?.Report(new ScanProgressEvent(
            instance,
            result.CanReplace
                ? "下载与兼容性预检完成，可以提交可回滚替换。"
                : "下载完成，但兼容性预检阻止自动替换。",
            100));
        return result;
    }

    public OperationPlan BuildReplacePlan(
        GameInstanceId instance,
        PluginCatalogEntry plugin,
        DownloadedPluginRelease package)
    {
        ValidatePluginOwnership(instance, plugin);
        if (package.Instance != instance ||
            !package.PluginId.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase) ||
            !package.CanReplace ||
            string.IsNullOrWhiteSpace(package.MatchingAssemblyPath))
        {
            throw new InvalidOperationException("下载包没有通过当前插件的自动替换预检。");
        }

        var descriptor = _instances.Get(instance);
        var pluginRoot = descriptor.ContentPaths?.Plugins ??
                         Path.Combine(descriptor.BepInExPath, "plugins");
        if (!File.Exists(plugin.Path) || !IsWithin(plugin.Path, pluginRoot))
        {
            throw new InvalidOperationException("当前插件 DLL 已移动或不在插件目录内。");
        }
        if (!ComputeSha256(plugin.Path).Equals(
                plugin.Sha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("当前插件在扫描后发生变化，请重新扫描。");
        }

        var replacement = package.Assemblies.Single(item =>
            item.Path.Equals(
                package.MatchingAssemblyPath,
                StringComparison.OrdinalIgnoreCase));
        if (!File.Exists(replacement.Path) ||
            !IsWithin(
                replacement.Path,
                ManagerPaths.GetPluginUpdateRoot(instance)) ||
            !ComputeSha256(replacement.Path).Equals(
                replacement.Sha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("暂存替换 DLL 已变化或越过可信下载目录。");
        }

        return new OperationPlan(
            $"plugin-replace-{Guid.NewGuid():N}",
            instance,
            "plugin-update",
            $"可回滚替换插件：{plugin.Name} → " +
            $"{package.MatchingPluginVersion ?? package.Release.Tag}",
            RiskLevel.High,
            true,
            true,
            true,
            new[]
            {
                new OperationStep(
                    "replace-plugin-dll",
                    OperationKind.ReplaceFile,
                    plugin.Path,
                    replacement.Path,
                    $"使用 {package.Release.Tag} 中的 {replacement.FileName} " +
                    $"替换 {plugin.FileName}；原文件已进入哈希备份",
                    SourceInstance: instance)
            });
    }

    private static PackageAssessment AssessPackage(
        PluginCatalogSnapshot snapshot,
        PluginCatalogEntry plugin,
        PluginReleaseDescriptor release,
        IReadOnlyList<PluginPackageAssemblyDescriptor> assemblies)
    {
        var findings = new List<PluginUpdateFinding>();
        if (string.IsNullOrWhiteSpace(plugin.Guid))
        {
            findings.Add(Critical(
                "plugin.guid.missing",
                "本地条目没有 BepInPlugin GUID",
                "支持程序集或无法识别元数据的 DLL 不能自动替换。"));
            return new PackageAssessment(
                null,
                null,
                "无法比较",
                false,
                findings);
        }

        var matches = assemblies
            .SelectMany(assembly => assembly.Plugins
                .Where(candidate => candidate.Guid.Equals(
                    plugin.Guid,
                    StringComparison.OrdinalIgnoreCase))
                .Select(candidate => (Assembly: assembly, Plugin: candidate)))
            .ToArray();
        if (matches.Length == 0)
        {
            findings.Add(Critical(
                "plugin.guid.not-found",
                "下载包不包含所选插件 GUID",
                $"目标 GUID：{plugin.Guid}。该历史发布资产可能不包含此插件。"));
            return new PackageAssessment(
                null,
                null,
                "无法比较",
                false,
                findings);
        }
        if (matches.Length > 1)
        {
            findings.Add(Critical(
                "plugin.guid.ambiguous",
                "下载包中有多个 DLL 声明同一 GUID",
                string.Join(", ", matches.Select(item => item.Assembly.FileName))));
            return new PackageAssessment(
                null,
                null,
                "无法比较",
                false,
                findings);
        }

        var match = matches[0];
        if (match.Assembly.ParseFailed ||
            string.IsNullOrWhiteSpace(match.Assembly.Sha256))
        {
            findings.Add(Critical(
                "plugin.assembly.parse-failed",
                "目标 DLL 元数据读取不完整",
                match.Assembly.ParseError));
        }

        var localGuids = plugin.CoHostedGuids
            .Append(plugin.Guid)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var downloadedGuids = match.Assembly.Plugins
            .Select(item => item.Guid)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!localGuids.SetEquals(downloadedGuids))
        {
            findings.Add(Critical(
                "plugin.cohost.changed",
                "新旧 DLL 承载的插件 GUID 集合不一致",
                $"本地：{string.Join(", ", localGuids)}；下载：{string.Join(", ", downloadedGuids)}。"));
        }

        var installed = snapshot.Entries
            .Where(item => item.HasPluginMetadata &&
                           !string.IsNullOrWhiteSpace(item.Guid))
            .GroupBy(item => item.Guid, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        foreach (var dependency in match.Plugin.Dependencies)
        {
            var present = installed.TryGetValue(
                dependency.Guid,
                out var installedCandidates);
            if (!present)
            {
                findings.Add(new PluginUpdateFinding(
                    dependency.Kind == PluginDependencyKind.Hard
                        ? PluginUpdateFindingSeverity.Critical
                        : PluginUpdateFindingSeverity.Warning,
                    "plugin.dependency.missing",
                    $"缺少{(dependency.Kind == PluginDependencyKind.Hard ? "硬" : "软")}依赖",
                    dependency.Guid));
                continue;
            }
            if (!string.IsNullOrWhiteSpace(dependency.MinimumVersion) &&
                !installedCandidates!.Any(candidate =>
                    TryCompareVersions(
                        candidate.Version,
                        dependency.MinimumVersion,
                        out var comparison) &&
                    comparison >= 0))
            {
                findings.Add(new PluginUpdateFinding(
                    dependency.Kind == PluginDependencyKind.Hard
                        ? PluginUpdateFindingSeverity.Critical
                        : PluginUpdateFindingSeverity.Warning,
                    "plugin.dependency.version",
                    $"依赖版本低于要求：{dependency.Guid}",
                    $"需要 ≥ {dependency.MinimumVersion}；已安装：" +
                    string.Join(", ", installedCandidates!.Select(item => item.Version ?? "未知"))));
            }
        }

        if (plugin.IsFoundation)
        {
            findings.Add(new PluginUpdateFinding(
                PluginUpdateFindingSeverity.Warning,
                "plugin.foundation.update",
                "这是基础组件更新",
                "替换后必须启动 Studio 验证依赖插件、角色卡扩展数据和场景加载。"));
        }
        if (release.IsPrerelease)
        {
            findings.Add(new PluginUpdateFinding(
                PluginUpdateFindingSeverity.Warning,
                "plugin.release.prerelease",
                "所选版本是预发布版本",
                "除非为解决特定兼容问题，否则优先使用正式发布。"));
        }
        if (!match.Assembly.FileName.Equals(
                plugin.FileName,
                StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new PluginUpdateFinding(
                PluginUpdateFindingSeverity.Warning,
                "plugin.filename.changed",
                "下载 DLL 文件名与本地不同",
                $"仍会替换原路径 {plugin.FileName}，避免残留两份相同 GUID。"));
        }

        var direction = TryCompareVersions(
            match.Plugin.Version,
            plugin.Version,
            out var versionComparison)
            ? versionComparison switch
            {
                > 0 => "可更新",
                0 => "版本相同",
                _ => "历史版本回退"
            }
            : "无法比较";
        findings.Add(new PluginUpdateFinding(
            PluginUpdateFindingSeverity.Info,
            "plugin.version.direction",
            direction,
            $"本地：{plugin.Version ?? "未知"}；下载包：{match.Plugin.Version ?? "未知"}；发布：{release.Tag}。"));
        var canReplace = findings.All(item =>
            item.Severity != PluginUpdateFindingSeverity.Critical);
        return new PackageAssessment(
            match.Assembly,
            match.Plugin,
            direction,
            canReplace,
            findings);
    }

    private async Task<IReadOnlyList<PluginReleaseDescriptor>>
        QueryRepositoryReleasesAsync(
            string repository,
            CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(
                $"https://api.github.com/repos/{repository}/releases?per_page=100",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var result = new List<PluginReleaseDescriptor>();
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (GetBoolean(release, "draft"))
            {
                continue;
            }
            var tag = GetString(release, "tag_name") ?? "unknown";
            var name = GetString(release, "name") ?? tag;
            var webUrl = GetString(release, "html_url") ??
                         $"https://github.com/{repository}/releases";
            var publishedAt = TryGetDate(release, "published_at") ??
                              TryGetDate(release, "created_at") ??
                              DateTimeOffset.MinValue;
            var prerelease = GetBoolean(release, "prerelease");
            var notes = NormalizeNotes(GetString(release, "body"));
            if (!release.TryGetProperty("assets", out var assets) ||
                assets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var selectedAsset = assets.EnumerateArray()
                .Select(asset => new
                {
                    Element = asset,
                    Name = GetString(asset, "name") ?? string.Empty
                })
                .Where(item => IsInstallableAsset(item.Name))
                .Select(item => new
                {
                    item.Element,
                    item.Name,
                    Score = ScoreKoikatuAsset(item.Name)
                })
                .Where(item => item.Score >= 0)
                .OrderByDescending(item => item.Score)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (selectedAsset is null)
            {
                continue;
            }

            var downloadUrl = GetString(
                selectedAsset.Element,
                "browser_download_url");
            if (string.IsNullOrWhiteSpace(downloadUrl) ||
                !IsWhitelistedDownload(repository, downloadUrl))
            {
                continue;
            }
            var size = selectedAsset.Element.TryGetProperty(
                           "size",
                           out var sizeElement) &&
                       sizeElement.TryGetInt64(out var parsedSize)
                ? parsedSize
                : 0;
            var digest = GetString(selectedAsset.Element, "digest");
            var expectedHash = digest?.StartsWith(
                                   "sha256:",
                                   StringComparison.OrdinalIgnoreCase) == true
                ? digest["sha256:".Length..]
                : null;
            result.Add(new PluginReleaseDescriptor(
                $"{repository}:{tag}:{selectedAsset.Name}",
                repository,
                tag,
                name,
                publishedAt,
                prerelease,
                !prerelease && result.All(item => item.IsPrerelease),
                selectedAsset.Name,
                downloadUrl,
                size,
                expectedHash,
                webUrl,
                notes));
        }
        return result
            .OrderByDescending(item => item.PublishedAt)
            .Take(100)
            .ToArray();
    }

    private static IReadOnlyList<PluginReleaseDescriptor> FilterReleases(
        IReadOnlyList<PluginReleaseDescriptor> releases,
        PluginCatalogEntry plugin)
    {
        if (releases.Count == 0)
        {
            return releases;
        }
        return releases
            .OrderByDescending(item => item.PublishedAt)
            .ThenBy(item => item.Tag, StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToArray();
    }

    private static async Task<IReadOnlyList<string>> ExtractDllsAsync(
        string packagePath,
        string stagingRoot,
        CancellationToken cancellationToken)
    {
        if (Path.GetExtension(packagePath).Equals(
                ".dll",
                StringComparison.OrdinalIgnoreCase))
        {
            return new[] { packagePath };
        }
        if (!Path.GetExtension(packagePath).Equals(
                ".zip",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("插件发布资产必须是 .zip 或 .dll。");
        }

        var extractedRoot = Path.Combine(stagingRoot, "extracted");
        Directory.CreateDirectory(extractedRoot);
        var result = new List<string>();
        var budget = new ExtractionBudget();
        using var archive = ZipFile.OpenRead(packagePath);
        await ExtractArchiveDllsAsync(
                archive,
                extractedRoot,
                Path.Combine(stagingRoot, "nested"),
                Path.GetFileName(packagePath),
                0,
                budget,
                result,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.Count == 0)
        {
            throw new InvalidDataException(
                "官方发布资产及其受支持的嵌套 ZIP 中没有 DLL。");
        }
        return result;
    }

    private static async Task ExtractArchiveDllsAsync(
        ZipArchive archive,
        string extractedRoot,
        string nestedRoot,
        string archiveLabel,
        int depth,
        ExtractionBudget budget,
        List<string> result,
        CancellationToken cancellationToken)
    {
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                continue;
            }
            var extension = Path.GetExtension(entry.Name);
            if (extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
            {
                budget.ReserveDll(entry.Length);
                var destination = GetUniquePath(
                    extractedRoot,
                    SanitizeFileName(entry.Name));
                await CopyArchiveEntryAsync(
                        entry,
                        destination,
                        cancellationToken)
                    .ConfigureAwait(false);
                result.Add(destination);
                continue;
            }
            if (!extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (depth >= MaximumArchiveDepth)
            {
                throw new InvalidDataException(
                    $"嵌套插件包超过 {MaximumArchiveDepth:N0} 层安全上限：" +
                    $"{archiveLabel} → {entry.FullName}");
            }

            budget.ReserveArchive(entry.Length);
            Directory.CreateDirectory(nestedRoot);
            var nestedPath = GetUniquePath(
                nestedRoot,
                SanitizeFileName(entry.Name));
            await CopyArchiveEntryAsync(
                    entry,
                    nestedPath,
                    cancellationToken)
                .ConfigureAwait(false);
            try
            {
                using var nestedArchive = ZipFile.OpenRead(nestedPath);
                await ExtractArchiveDllsAsync(
                        nestedArchive,
                        extractedRoot,
                        nestedRoot,
                        $"{archiveLabel} → {entry.FullName}",
                        depth + 1,
                        budget,
                        result,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(
                    $"嵌套插件包无效：{archiveLabel} → {entry.FullName}。" +
                    $"{exception.Message}",
                    exception);
            }
        }
    }

    private static async Task CopyArchiveEntryAsync(
        ZipArchiveEntry entry,
        string destination,
        CancellationToken cancellationToken)
    {
        await using var source = entry.Open();
        await using var target = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(target, cancellationToken)
            .ConfigureAwait(false);
        await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (target.Length != entry.Length)
        {
            throw new InvalidDataException(
                $"ZIP 条目长度不一致：{entry.FullName}");
        }
    }

    private static int ScoreKoikatuAsset(string name)
    {
        if (name.Contains("KKS", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Sunshine", StringComparison.OrdinalIgnoreCase))
        {
            return -1000;
        }
        var score = 0;
        if (name.StartsWith("KK_", StringComparison.OrdinalIgnoreCase))
        {
            score += 200;
        }
        if (name.Contains("Koikatsu", StringComparison.OrdinalIgnoreCase))
        {
            score += 180;
        }
        if (name.Contains("Plugins", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ModdingAPI", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("IllusionFixes", StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
        }
        return score == 0 ? -1 : score;
    }

    private static bool IsInstallableAsset(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidatePluginOwnership(
        GameInstanceId instance,
        PluginCatalogEntry plugin)
    {
        if (plugin.Instance != instance)
        {
            throw new InvalidOperationException("所选插件不属于当前实例。");
        }
    }

    private static void ValidateRelease(
        PluginReleaseDescriptor release,
        PluginCatalogEntry plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin.Repository) ||
            !release.Repository.Equals(
                plugin.Repository,
                StringComparison.OrdinalIgnoreCase) ||
            !UpdateRepositoryWhitelist.Contains(release.Repository) ||
            !IsWhitelistedDownload(release.Repository, release.DownloadUrl) ||
            !IsInstallableAsset(release.AssetName))
        {
            throw new InvalidOperationException("所选版本不是当前插件的内置官方白名单资产。");
        }
    }

    private static bool IsWhitelistedDownload(string repository, string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith(
            $"/{repository}/releases/download/",
            StringComparison.OrdinalIgnoreCase);

    private static PluginUpdateFinding Critical(
        string code,
        string title,
        string detail) =>
        new(PluginUpdateFindingSeverity.Critical, code, title, detail);

    private static bool TryCompareVersions(
        string? left,
        string? right,
        out int comparison)
    {
        comparison = 0;
        if (!TryParseVersion(left, out var leftVersion) ||
            !TryParseVersion(right, out var rightVersion))
        {
            return false;
        }
        comparison = leftVersion.CompareTo(rightVersion);
        return true;
    }

    private static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        var match = Regex.Match(value, @"\d+(?:\.\d+){0,3}");
        if (match.Success &&
            Version.TryParse(match.Value, out var parsed) &&
            parsed is not null)
        {
            version = parsed;
            return true;
        }
        return false;
    }

    private static string NormalizeNotes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "官方发布未提供说明。";
        }
        var normalized = Regex.Replace(value, @"\s+", " ").Trim();
        return normalized.Length <= 600
            ? normalized
            : normalized[..600] + "…";
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? TryGetDate(
        JsonElement element,
        string property) =>
        DateTimeOffset.TryParse(
            GetString(element, property),
            out var parsed)
            ? parsed
            : null;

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
        return Convert.ToHexString(
            await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false));
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static async Task<IReadOnlyList<PluginReleaseDescriptor>>
        ReadCacheAsync(
            string repository,
            CancellationToken cancellationToken)
    {
        var path = GetCachePath(repository);
        if (!File.Exists(path))
        {
            return Array.Empty<PluginReleaseDescriptor>();
        }
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var cache = await JsonSerializer.DeserializeAsync<ReleaseCacheFile>(
                    stream,
                    JsonOptions,
                    cancellationToken)
                .ConfigureAwait(false);
            return cache?.SchemaVersion == SchemaVersion
                ? cache.Releases
                : Array.Empty<PluginReleaseDescriptor>();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Array.Empty<PluginReleaseDescriptor>();
        }
    }

    private static async Task SaveCacheAsync(
        string repository,
        IReadOnlyList<PluginReleaseDescriptor> releases,
        CancellationToken cancellationToken)
    {
        var path = GetCachePath(repository);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(
                    new ReleaseCacheFile(
                        SchemaVersion,
                        repository,
                        DateTimeOffset.Now,
                        releases),
                    JsonOptions),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temporary, path, true);
    }

    private static async Task SaveDownloadManifestAsync(
        string stagingRoot,
        DownloadedPluginRelease result,
        CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(
                Path.Combine(stagingRoot, "plugin-update-manifest.json"),
                JsonSerializer.Serialize(result, JsonOptions),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string GetCachePath(string repository) =>
        Path.Combine(
            ManagerPaths.ProfileRoot,
            "PluginUpdates",
            "ReleaseCache",
            repository.Replace('/', '_') + "-v1.json");

    private static string SanitizeFileName(string name)
    {
        var fileName = Path.GetFileName(name);
        var characters = fileName.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character)
                ? '_'
                : character).ToArray();
        var result = new string(characters).Trim();
        return string.IsNullOrWhiteSpace(result)
            ? "download.bin"
            : result;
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
        throw new IOException($"无法为文件生成唯一暂存路径：{fileName}");
    }

    private static bool IsWithin(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(path);
        return fullPath.Equals(
                   fullRoot,
                   StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(
                   fullRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatBytes(long bytes)
    {
        var value = (double)Math.Max(0, bytes);
        var units = new[] { "B", "KB", "MB", "GB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("KoikatuManager", "3.7.0"));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add(
            "X-GitHub-Api-Version",
            "2022-11-28");
        return client;
    }

    private sealed record ReleaseCacheFile(
        int SchemaVersion,
        string Repository,
        DateTimeOffset CapturedAt,
        IReadOnlyList<PluginReleaseDescriptor> Releases);

    private sealed record PackageAssessment(
        PluginPackageAssemblyDescriptor? MatchingAssembly,
        PluginPackagePluginDescriptor? MatchingPlugin,
        string VersionDirection,
        bool CanReplace,
        IReadOnlyList<PluginUpdateFinding> Findings);

    private sealed class ExtractionBudget
    {
        private long _extractedBytes;
        private int _dllCount;
        private int _archiveCount;

        public void ReserveDll(long bytes)
        {
            if (_dllCount >= MaximumDllCount)
            {
                throw new InvalidDataException(
                    $"插件包包含超过 {MaximumDllCount:N0} 个 DLL。");
            }
            _dllCount++;
            ReserveBytes(bytes);
        }

        public void ReserveArchive(long bytes)
        {
            if (_archiveCount >= MaximumNestedArchiveCount)
            {
                throw new InvalidDataException(
                    $"插件包包含超过 {MaximumNestedArchiveCount:N0} 个嵌套 ZIP。");
            }
            _archiveCount++;
            ReserveBytes(bytes);
        }

        private void ReserveBytes(long bytes)
        {
            if (bytes < 0 ||
                bytes > MaximumExtractedBytes ||
                _extractedBytes > MaximumExtractedBytes - bytes)
            {
                throw new InvalidDataException(
                    "插件包解压规模超过 1 GB 安全上限。");
            }
            _extractedBytes += bytes;
        }
    }
}
