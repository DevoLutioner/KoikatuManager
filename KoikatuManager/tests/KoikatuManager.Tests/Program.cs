using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KoikatuManager.Core;
using KoikatuManager.Infrastructure;
using KoikatuManager.Modules;

namespace KoikatuManager.Tests;

internal static class Program
{
    private static int _passed;

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Contains("--scan-mod-index", StringComparer.OrdinalIgnoreCase))
            {
                return await RunModIndexProbeAsync(args);
            }
            if (args.Contains("--scan-plugin-catalog", StringComparer.OrdinalIgnoreCase))
            {
                return await RunPluginCatalogProbeAsync(
                    args);
            }
            if (args.Contains("--plugin-release-probe", StringComparer.OrdinalIgnoreCase))
            {
                return await RunPluginReleaseProbeAsync(
                    args.Contains("--download", StringComparer.OrdinalIgnoreCase));
            }
            if (args.Contains(
                    "--local-plugin-package-probe",
                    StringComparer.OrdinalIgnoreCase))
            {
                var index = Array.FindIndex(
                    args,
                    value => value.Equals(
                        "--local-plugin-package-probe",
                        StringComparison.OrdinalIgnoreCase));
                if (index < 0 || index + 1 >= args.Length)
                {
                    throw new ArgumentException(
                        "--local-plugin-package-probe requires a ZIP path.");
                }
                return await RunLocalPluginPackageProbeAsync(args[index + 1]);
            }
            if (args.Contains("--scan-reshade", StringComparer.OrdinalIgnoreCase))
            {
                return await RunReShadeProbeAsync();
            }
            if (args.Contains("--data-tools-probe", StringComparer.OrdinalIgnoreCase))
            {
                return await RunDataToolsProbeAsync();
            }
            if (args.Contains("--bepinex-probe", StringComparer.OrdinalIgnoreCase))
            {
                await TestBepInExEnvironmentAsync();
                return 0;
            }
            if (args.Contains("--cross-instance-probe", StringComparer.OrdinalIgnoreCase))
            {
                return await RunCrossInstanceProbeAsync();
            }
            if (args.Contains("--instance-state", StringComparer.OrdinalIgnoreCase))
            {
                var instances = new GameInstanceService();
                Console.WriteLine(
                    $"INSTANCE-STATE Legacy={instances.IsGameRunning(GameInstanceId.Legacy)} " +
                    $"HF4={instances.IsGameRunning(GameInstanceId.HF4)}");
                return 0;
            }
            if (args.Contains("--install-bridge", StringComparer.OrdinalIgnoreCase))
            {
                return await InstallBridgeAsync();
            }
            if (args.Contains("--install-bridge-hf4", StringComparer.OrdinalIgnoreCase))
            {
                return await InstallBridgeAsync(GameInstanceId.HF4);
            }
            if (args.Contains("--enable-legacy-autosave", StringComparer.OrdinalIgnoreCase))
            {
                return await EnableLegacyAutosaveAsync();
            }
            if (args.Contains("--rescue-checkpoint", StringComparer.OrdinalIgnoreCase))
            {
                return await CreateRescueCheckpointAsync();
            }
            if (args.Contains("--about-contract", StringComparer.OrdinalIgnoreCase))
            {
                TestXamlBindingContracts();
                TestXamlRuntimeSmoke();
                await TestApplicationUpdateServiceAsync();
                Console.WriteLine($"PASS: {_passed} About/update contract tests");
                return 0;
            }

            TestModuleCatalog();
            TestGuidVersionDedupe();
            TestMemoryAutoCleanupPolicy();
            TestDeepSeekContentExtraction();
            TestAiBackendSwitchContracts();
            TestXamlBindingContracts();
            TestConcurrentLaunchContracts();
            TestBridgeProcessIsolationContracts();
            TestForceCloseContracts();
            TestUiThreadAffinityContracts();
            TestXamlRuntimeSmoke();
            TestWindowsPowerShellLocator();
            await TestEventBusAsync();
            await TestSettingsMigrationAsync();
            await TestAiAnalysisHistoryAsync();
            await TestInstanceBoundariesAsync();
            await TestPortableInstanceConfigurationAsync();
            await TestCustomInstancesAndContentPathsAsync();
            await TestReShadeCatalogAsync();
            await TestApplicationUpdateServiceAsync();
            await TestPluginUpdateWorkflowAsync();
            await TestResourceProviderAsync();
            await TestRuntimeMonitorAsync();
            await TestCharacterCardsAsync();
            await TestResourceLibraryAsync();
            await TestReversibleOperationAsync();
            await TestTypedIniOperationAsync();
            await TestBridgeStatusAsync();
            await TestStudioRescueStatusAsync();
            await TestUnexpectedStudioExitEvidenceAsync();
            await TestStudioRescueAcknowledgeAsync();
            await TestIntentionalShutdownMarkerAsync();
            await TestRunAnalysisAsync();
            await TestResourceDependencySelectionAsync();
            await TestInstanceDataToolsAsync();
            await TestInstanceLinkServiceAsync();
            await TestBepInExEnvironmentAsync();
            Console.WriteLine($"PASS: {_passed} manager contract tests");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: " + exception);
            return 1;
        }
    }

    private static async Task<int> RunModIndexProbeAsync(string[] args)
    {
        var instanceArgument = Array.FindIndex(
            args,
            value => value.Equals(
                "--instance",
                StringComparison.OrdinalIgnoreCase));
        var instance = instanceArgument >= 0 &&
                       instanceArgument + 1 < args.Length
            ? new GameInstanceId(args[instanceArgument + 1])
            : GameInstanceId.Legacy;
        var instances = new GameInstanceService();
        var service = new ModIndexService(instances, new EventBus());
        var stopwatch = Stopwatch.StartNew();
        var snapshot = await service.ScanAsync(
            instance,
            null,
            CancellationToken.None);
        stopwatch.Stop();
        Console.WriteLine(
            $"MOD-PROBE instance={instance} packages={snapshot.Packages.Count} " +
            $"guids={snapshot.Packages.Count(item => !string.IsNullOrWhiteSpace(item.Guid))} " +
            $"conflicts={snapshot.Conflicts.Count} corrupt={snapshot.CorruptCount} " +
            $"elapsed={stopwatch.Elapsed}");
        return 0;
    }

    private static async Task<int> RunPluginCatalogProbeAsync(string[] args)
    {
        var refreshOnline = args.Contains(
            "--online",
            StringComparer.OrdinalIgnoreCase);
        var instanceArgument = Array.FindIndex(
            args,
            value => value.Equals(
                "--instance",
                StringComparison.OrdinalIgnoreCase));
        var instance = instanceArgument >= 0 &&
                       instanceArgument + 1 < args.Length
            ? new GameInstanceId(args[instanceArgument + 1])
            : GameInstanceId.Legacy;
        var instances = new GameInstanceService();
        var service = new PluginCatalogService(instances, new EventBus());
        var stopwatch = Stopwatch.StartNew();
        var snapshot = await service.ScanAsync(
            instance,
            refreshOnline,
            null,
            CancellationToken.None);
        stopwatch.Stop();
        var plugins = snapshot.Entries.Where(item => item.HasPluginMetadata).ToArray();
        var scripts = snapshot.Entries
            .Where(item => item.ArtifactKind == PluginArtifactKind.ScriptPlugin)
            .ToArray();
        var support = snapshot.Entries.Count - plugins.Length - scripts.Length;
        var declaredDependencies = plugins.Sum(item => item.Dependencies.Count);
        var blocked = plugins.Count(item => !item.CanQuarantine);
        Console.WriteLine(
            $"PLUGIN-PROBE instance={instance} plugins={plugins.Length} scripts={scripts.Length} support={support} " +
            $"dependencies={declaredDependencies} blocked={blocked} " +
            $"online={snapshot.UsedOnlineData} elapsed={stopwatch.Elapsed}");
        foreach (var item in plugins
                     .Where(plugin => plugin.IsFoundation || plugin.DependentGuids.Count > 0)
                     .Take(10))
        {
            Console.WriteLine(
                $"PLUGIN {item.SafetyClass} {item.Guid} {item.Version} " +
                $"dependents={item.DependentGuids.Count} file={item.FileName}");
        }
        foreach (var item in scripts.Take(20))
        {
            Console.WriteLine(
                $"SCRIPT {item.SafetyClass} {item.Guid} {item.Version} " +
                $"quarantine={item.CanQuarantine} file={item.FileName}");
        }
        return plugins.Length > 0 ? 0 : 2;
    }

    private static async Task<int> RunPluginReleaseProbeAsync(bool download)
    {
        var instances = new GameInstanceService();
        var events = new EventBus();
        var catalogService = new PluginCatalogService(instances, events);
        var snapshot = await catalogService.ScanAsync(
            GameInstanceId.Legacy,
            false,
            null,
            CancellationToken.None);
        var plugin = snapshot.Entries.FirstOrDefault(item =>
                         item.Guid.Equals(
                             "marco.kkapi",
                             StringComparison.OrdinalIgnoreCase)) ??
                     snapshot.Entries.First(item =>
                         item.HasPluginMetadata &&
                         !string.IsNullOrWhiteSpace(item.Repository));
        var updates = new PluginUpdateService(instances, events);
        var releases = await updates.GetReleasesAsync(
            GameInstanceId.Legacy,
            plugin,
            true,
            CancellationToken.None);
        Console.WriteLine(
            $"PLUGIN-RELEASE-PROBE plugin={plugin.Name} repository={releases.Repository} " +
            $"releases={releases.Releases.Count} online={releases.UsedOnlineData}");
        foreach (var release in releases.Releases.Take(5))
        {
            Console.WriteLine(
                $"PLUGIN-RELEASE {release.Tag} {release.PublishedAt:yyyy-MM-dd} " +
                $"{release.AssetName} bytes={release.AssetSizeBytes} " +
                $"digest={(release.ExpectedSha256 is null ? "none" : "sha256")}");
        }
        Console.WriteLine(releases.Status);
        if (download && releases.Releases.Count > 0)
        {
            var package = await updates.DownloadAsync(
                GameInstanceId.Legacy,
                snapshot,
                plugin,
                releases.Releases[0],
                null,
                CancellationToken.None);
            Console.WriteLine(
                $"PLUGIN-DOWNLOAD-PROBE canReplace={package.CanReplace} " +
                $"direction={package.VersionDirection} " +
                $"local={plugin.Version ?? "unknown"} " +
                $"downloaded={package.MatchingPluginVersion ?? "unknown"} " +
                $"assemblies={package.Assemblies.Count} " +
                $"critical={package.Findings.Count(item => item.Severity == PluginUpdateFindingSeverity.Critical)}");
            foreach (var finding in package.Findings)
            {
                Console.WriteLine(
                    $"PLUGIN-DOWNLOAD-FINDING {finding.Severity} {finding.Code} {finding.Title}");
            }
            if (!package.CanReplace)
            {
                return 4;
            }
        }
        return releases.Releases.Count > 0 ? 0 : 3;
    }

    private static async Task<int> RunLocalPluginPackageProbeAsync(string packagePath)
    {
        var fullPath = Path.GetFullPath(packagePath);
        if (!File.Exists(fullPath) ||
            !Path.GetExtension(fullPath).Equals(
                ".zip",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException(
                "Local plugin package probe requires an existing ZIP.",
                fullPath);
        }
        var instances = new GameInstanceService();
        var events = new EventBus();
        var catalogService = new PluginCatalogService(instances, events);
        var snapshot = await catalogService.ScanAsync(
            GameInstanceId.Legacy,
            false,
            null,
            CancellationToken.None);
        var plugin = snapshot.Entries.FirstOrDefault(item =>
                         item.HasPluginMetadata &&
                         item.Repository?.Equals(
                             "IllusionMods/HSPlugins",
                             StringComparison.OrdinalIgnoreCase) == true &&
                         (item.Name.Equals(
                              "Timeline",
                              StringComparison.OrdinalIgnoreCase) ||
                          item.FileName.Equals(
                              "Timeline.dll",
                              StringComparison.OrdinalIgnoreCase))) ??
                     throw new InvalidOperationException(
                         "Legacy catalog does not contain an HSPlugins Timeline entry.");
        var packageBytes = await File.ReadAllBytesAsync(fullPath);
        var packageHash = Convert.ToHexString(SHA256.HashData(packageBytes));
        var assetName = Path.GetFileName(fullPath);
        var downloadUrl =
            $"https://github.com/{plugin.Repository}/releases/download/" +
            $"local-probe/{Uri.EscapeDataString(assetName)}";
        var release = new PluginReleaseDescriptor(
            "local-probe",
            plugin.Repository!,
            "local-probe",
            "Local nested package probe",
            DateTimeOffset.Now,
            false,
            true,
            assetName,
            downloadUrl,
            packageBytes.LongLength,
            packageHash,
            $"https://github.com/{plugin.Repository}/releases",
            "Local read-only extraction probe.");
        using var http = new HttpClient(new StaticPluginReleaseHandler(
            "[]",
            downloadUrl,
            packageBytes));
        var updates = new PluginUpdateService(instances, events, http);
        var result = await updates.DownloadAsync(
            GameInstanceId.Legacy,
            snapshot,
            plugin,
            release,
            null,
            CancellationToken.None);
        Console.WriteLine(
            $"LOCAL-PLUGIN-PACKAGE-PROBE plugin={plugin.Name} " +
            $"assemblies={result.Assemblies.Count} matching={result.MatchingPluginVersion} " +
            $"canReplace={result.CanReplace}");
        foreach (var assembly in result.Assemblies)
        {
            Console.WriteLine(
                $"PACKAGE-DLL {assembly.FileName} plugins={assembly.Plugins.Count} " +
                $"parseFailed={assembly.ParseFailed}");
        }
        foreach (var finding in result.Findings)
        {
            Console.WriteLine(
                $"PACKAGE-FINDING {finding.Severity} {finding.Code} " +
                $"{finding.Title}: {finding.Detail}");
        }
        return result.Assemblies.Count > 0 &&
               !string.IsNullOrWhiteSpace(result.MatchingAssemblyPath)
            ? 0
            : 2;
    }

    private static async Task<int> RunReShadeProbeAsync()
    {
        var instances = new GameInstanceService();
        var service = new ReShadeService(instances, new EventBus());
        foreach (var instance in instances.GetAll().Select(item => item.Id))
        {
            var snapshot = await service.InspectAsync(instance, CancellationToken.None);
            Console.WriteLine(
                $"RESHADE-PROBE instance={instance} installed={snapshot.IsInstalled} " +
                $"presets={snapshot.Presets.Count} screenshots={snapshot.Screenshots.Count} " +
                $"addons={snapshot.Addons?.Count ?? 0} findings={snapshot.Findings.Count} " +
                $"active={snapshot.ActivePresetPath}");
            foreach (var addon in snapshot.Addons ?? Array.Empty<ReShadeAddonDescriptor>())
            {
                Console.WriteLine(
                    $"RESHADE-ADDON {instance} loaded={addon.IsLoaded} disabled={addon.IsDisabled} " +
                    $"api={addon.ApiVersion?.ToString() ?? "unknown"} version={addon.Version ?? "unknown"} " +
                    $"file={addon.FileName}");
            }
            foreach (var finding in snapshot.Findings)
            {
                Console.WriteLine(
                    $"RESHADE {instance} {finding.Severity} {finding.Id} {finding.Title}");
            }
        }
        return 0;
    }

    private static async Task<int> RunDataToolsProbeAsync()
    {
        var instances = new GameInstanceService();
        var service = new InstanceDataToolsService(instances);
        var all = instances.GetAll().Select(item => item.Id).ToArray();
        foreach (var source in all)
        {
            foreach (var destination in all.Where(id => id != source))
            {
                try
                {
                    var mmd = await service.InspectMmdPlaylistAsync(
                        source,
                        destination,
                        CancellationToken.None);
                    Console.WriteLine(
                        $"DATA-MMD {source}->{destination} dance={mmd.DanceCount} " +
                        $"srcExists={mmd.SourcePlaylistExists} dstExists={mmd.DestinationPlaylistExists} " +
                        $"src={mmd.SourcePlaylistPath} dst={mmd.DestinationPlaylistPath}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"DATA-MMD {source}->{destination} ERROR {exception.Message}");
                }

                foreach (var folder in new[] { "MaterialEditor", "Overlays" })
                {
                    try
                    {
                        var link = await service.InspectUserDataLinkAsync(
                            destination,
                            source,
                            folder,
                            CancellationToken.None);
                        Console.WriteLine(
                            $"DATA-LINK {source}->{destination} folder={folder} " +
                            $"srcExists={link.SourceExists} dstExists={link.DestinationExists} " +
                            $"isLink={link.DestinationIsLink} target={link.LinkTarget}");
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine(
                            $"DATA-LINK {source}->{destination} folder={folder} ERROR {exception.Message}");
                    }
                }

                try
                {
                    var stiletto = await service.InspectStilettoAsync(
                        source,
                        destination,
                        CancellationToken.None);
                    Console.WriteLine(
                        $"DATA-STILETTO {source}->{destination} " +
                        $"flagsIdentical={stiletto.FlagsIdentical} " +
                        $"copy={stiletto.FilesToCopy.Count} replace={stiletto.FilesToReplace.Count}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"DATA-STILETTO {source}->{destination} ERROR {exception.Message}");
                }
            }

            try
            {
                var dedupe = await service.InspectReShadeDedupeAsync(
                    source,
                    CancellationToken.None);
                var removed = dedupe.Groups.Sum(group => group.Removed.Count);
                Console.WriteLine(
                    $"DATA-DEDUPE {source} effects={dedupe.TotalEffects} " +
                    $"groups={dedupe.DuplicateGroups} remove={removed}");
                foreach (var group in dedupe.Groups.Take(10))
                {
                    Console.WriteLine(
                        $"DATA-DEDUPE-GROUP {source} {group.EffectName} " +
                        $"keep={group.Kept.RelativePath} remove={group.Removed.Count}");
                }
            }
            catch (Exception exception)
            {
                Console.WriteLine($"DATA-DEDUPE {source} ERROR {exception.Message}");
            }
        }

        return 0;
    }

    private static async Task<int> RunCrossInstanceProbeAsync()
    {
        var instances = new GameInstanceService();
        var events = new EventBus();
        var plugins = new PluginCatalogService(instances, events);
        var mods = new ModIndexService(instances, events);
        var resources = new ResourceLibraryService(instances);
        var reshade = new ReShadeService(instances, events);
        foreach (var instance in instances.GetAll().Select(item => item.Id))
        {
            var descriptor = instances.Get(instance);
            var pluginSnapshot = await plugins.ScanAsync(
                instance,
                false,
                null,
                CancellationToken.None);
            var modSnapshot = await mods.ScanAsync(
                instance,
                null,
                CancellationToken.None);
            var female = await resources.QueryAsync(
                new ManagedResourceQuery(
                    instance,
                    ManagedResourceKind.FemaleCharacter,
                    null,
                    true,
                    null,
                    0,
                    1),
                CancellationToken.None);
            var male = await resources.QueryAsync(
                new ManagedResourceQuery(
                    instance,
                    ManagedResourceKind.MaleCharacter,
                    null,
                    true,
                    null,
                    0,
                    1),
                CancellationToken.None);
            var scenes = await resources.QueryAsync(
                new ManagedResourceQuery(
                    instance,
                    ManagedResourceKind.StudioScene,
                    null,
                    true,
                    null,
                    0,
                    1),
                CancellationToken.None);
            var reshadeSnapshot = await reshade.InspectAsync(
                instance,
                CancellationToken.None);
            Console.WriteLine(
                $"CROSS-INSTANCE instance={instance} available={descriptor.IsAvailable} " +
                $"root={descriptor.RootPath} plugins={pluginSnapshot.Entries.Count} " +
                $"mods={modSnapshot.Packages.Count} female={female.TotalCount} " +
                $"male={male.TotalCount} scenes={scenes.TotalCount} " +
                $"reshadePresets={reshadeSnapshot.Presets.Count}");
        }
        return 0;
    }

    private static async Task<int> InstallBridgeAsync(GameInstanceId? selectedInstance = null)
    {
        var instances = new GameInstanceService();
        var events = new EventBus();
        var reports = new JsonReportStore();
        var backups = new BackupService(reports, instances);
        var operations = new OperationService(instances, backups, reports, events);
        var bridge = new GameBridgeService(instances);
        var targetInstances = selectedInstance.HasValue
            ? new[] { selectedInstance.Value }
            : instances.GetAll().Select(item => item.Id).ToArray();
        foreach (var instance in targetInstances)
        {
            if (instances.IsGameRunning(instance))
            {
                throw new InvalidOperationException(
                    $"{instance} is running; bridge installation was not attempted.");
            }

            var result = await operations.ExecuteAsync(
                bridge.BuildInstallPlan(instance),
                confirmed: true,
                CancellationToken.None);
            Console.WriteLine(
                $"BRIDGE-INSTALL instance={instance} runId={result.RunId} " +
                $"records={result.Backups.Count}");
        }

        return 0;
    }

    private static async Task<int> EnableLegacyAutosaveAsync()
    {
        var instances = new GameInstanceService();
        if (instances.IsGameRunning(GameInstanceId.Legacy))
        {
            throw new InvalidOperationException(
                "Legacy is running; Autosave configuration was not changed.");
        }

        var events = new EventBus();
        var reports = new JsonReportStore();
        var backups = new BackupService(reports, instances);
        var operations = new OperationService(instances, backups, reports, events);
        var bridge = new GameBridgeService(instances);
        var rescue = new StudioRescueService(instances, bridge);
        var status = await rescue.InspectAsync(
            GameInstanceId.Legacy,
            CancellationToken.None);
        if (status.Autosave.Enabled)
        {
            Console.WriteLine("AUTOSAVE Legacy already enabled.");
            return 0;
        }

        var result = await operations.ExecuteAsync(
            rescue.BuildEnableAutosavePlan(GameInstanceId.Legacy),
            confirmed: true,
            CancellationToken.None);
        Console.WriteLine(
            $"AUTOSAVE-ENABLE instance=Legacy runId={result.RunId} " +
            $"records={result.Backups.Count}");
        return 0;
    }

    private static async Task<int> CreateRescueCheckpointAsync()
    {
        var instances = new GameInstanceService();
        var instance = instances.IsGameRunning(GameInstanceId.Legacy)
            ? GameInstanceId.Legacy
            : instances.IsGameRunning(GameInstanceId.HF4)
                ? GameInstanceId.HF4
                : throw new InvalidOperationException(
                    "No running Koikatu instance is available for a rescue checkpoint.");
        var bridge = new GameBridgeService(instances);
        var commandId = await bridge.SendCommandAsync(
            instance,
            BridgeCommandKind.CreateRescueCheckpoint,
            CancellationToken.None);
        Console.WriteLine(
            $"RESCUE-CHECKPOINT instance={instance} commandId={commandId}");
        return 0;
    }

    private static void TestModuleCatalog()
    {
        var catalog = new ModuleCatalog();
        foreach (var module in BuiltInModules.Create())
        {
            catalog.Register(module);
        }

        Assert(catalog.Modules.Count == 12, "Built-in modules are explicitly registered.");
        Assert(catalog.Modules[0].Descriptor.Id == "launch-health", "Navigation order is stable.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "runtime-monitor"),
            "Runtime monitoring module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "studio-rescue"),
            "Studio rescue module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "character-management"),
            "Character management module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "mod-dependency"),
            "MOD dependency module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "plugin-management"),
            "Plugin management module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "reshade-management"),
            "ReShade management module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "bepinex-management"),
            "BepInEx management module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "instance-links"),
            "Instance data sharing module is registered.");
        Assert(catalog.Modules.Any(module => module.Descriptor.Id == "data-tools"),
            "Data tools module is registered.");
        AssertThrows<InvalidOperationException>(
            () => catalog.Register(new FakeModule("bad-api", ManagerApi.ModuleApiVersion + 1)),
            "Incompatible module API is rejected.");
        AssertThrows<InvalidOperationException>(
            () => catalog.Register(new FakeModule("launch-health", ManagerApi.ModuleApiVersion)),
            "Duplicate module ID is rejected.");
    }

    private static void TestGuidVersionDedupe()
    {
        var items = new[]
        {
            new FakeDedupeItem(
                "com.example.mod",
                "1.0.0",
                new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                false,
                @"old\mod.zipmod"),
            new FakeDedupeItem(
                "com.example.mod",
                "1.2.0",
                new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero),
                false,
                @"new\mod.zipmod"),
            new FakeDedupeItem(
                "COM.EXAMPLE.MOD",
                null,
                new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero),
                false,
                @"unknown\mod.zipmod"),
            new FakeDedupeItem(
                "com.example.corrupt",
                "2.0.0",
                new DateTimeOffset(2024, 5, 1, 0, 0, 0, TimeSpan.Zero),
                true,
                @"corrupt\new.zipmod"),
            new FakeDedupeItem(
                "com.example.corrupt",
                "2.0.0",
                new DateTimeOffset(2024, 4, 1, 0, 0, 0, TimeSpan.Zero),
                false,
                @"healthy\old.zipmod"),
            new FakeDedupeItem(
                "com.example.single",
                "3.0.0",
                new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero),
                false,
                @"single\mod.zipmod"),
            new FakeDedupeItem(
                "",
                "9.9.9",
                new DateTimeOffset(2024, 7, 1, 0, 0, 0, TimeSpan.Zero),
                false,
                @"empty\guid.zipmod")
        };

        var groups = GuidVersionDedupe.FindDuplicateGroups(
            items,
            item => item.Guid,
            item => item.Version,
            item => item.ModifiedAt,
            item => item.IsCorrupt,
            item => item.Path);

        Assert(groups.Count == 2,
            "GUID dedupe groups only duplicated, non-empty GUIDs case-insensitively.");
        var mod = groups.Single(group =>
            group.Guid.Equals("com.example.mod", StringComparison.OrdinalIgnoreCase));
        Assert(mod.Kept.Path == @"new\mod.zipmod",
            "GUID dedupe keeps the newest parseable version.");
        Assert(mod.Removed.Count == 2 &&
               mod.Removed.Any(item => item.Path == @"old\mod.zipmod") &&
               mod.Removed.Any(item => item.Path == @"unknown\mod.zipmod"),
            "GUID dedupe removes older and unknown-version duplicates.");
        var corrupt = groups.Single(group =>
            group.Guid.Equals("com.example.corrupt", StringComparison.OrdinalIgnoreCase));
        Assert(corrupt.Kept.Path == @"healthy\old.zipmod",
            "GUID dedupe prefers a healthy copy over a newer corrupt copy at equal version.");
        Assert(corrupt.Removed.Single().Path == @"corrupt\new.zipmod",
            "GUID dedupe marks the corrupt duplicate for removal.");
    }

    private static void TestMemoryAutoCleanupPolicy()
    {
        var now = new DateTimeOffset(2026, 8, 4, 12, 0, 0, TimeSpan.Zero);
        Assert(MemoryAutoCleanupPolicy.DefaultThresholdBytes ==
               32L * 1024 * 1024 * 1024,
            "Auto-cleanup default threshold is 32 GB.");
        Assert(MemoryAutoCleanupPolicy.ShouldTrigger(
                   34L * 1024 * 1024 * 1024,
                   MemoryAutoCleanupPolicy.DefaultThresholdBytes,
                   null,
                   now),
            "Auto-cleanup triggers when private memory exceeds the threshold.");
        Assert(!MemoryAutoCleanupPolicy.ShouldTrigger(
                    30L * 1024 * 1024 * 1024,
                    MemoryAutoCleanupPolicy.DefaultThresholdBytes,
                    null,
                    now),
            "Auto-cleanup does not trigger below the threshold.");
        Assert(!MemoryAutoCleanupPolicy.ShouldTrigger(
                    34L * 1024 * 1024 * 1024,
                    MemoryAutoCleanupPolicy.DefaultThresholdBytes,
                    now - TimeSpan.FromMinutes(1),
                    now),
            "Auto-cleanup respects the ten-minute cooldown.");
        Assert(MemoryAutoCleanupPolicy.ShouldTrigger(
                    34L * 1024 * 1024 * 1024,
                    MemoryAutoCleanupPolicy.DefaultThresholdBytes,
                    now - MemoryAutoCleanupPolicy.Cooldown,
                    now),
            "Auto-cleanup can trigger again after the cooldown expires.");
        Assert(Enum.IsDefined(typeof(BridgeCommandKind), BridgeCommandKind.AutoCleanup),
            "Bridge exposes a combined auto-cleanup command.");
    }

    private static void TestDeepSeekContentExtraction()
    {
        var plain = AiExecutionHost.ExtractDeepSeekContent(
            """{"choices":[{"message":{"content":"{\"schemaVersion\":1}"}}]}""");
        Assert(plain == "{\"schemaVersion\":1}",
            "DeepSeek response content is extracted from chat completions.");
        var fenced = AiExecutionHost.ExtractDeepSeekContent(
            """{"choices":[{"message":{"content":"```json\n{\"schemaVersion\":1}\n```"}}]}""");
        Assert(fenced == "{\"schemaVersion\":1}",
            "DeepSeek markdown-fenced JSON is normalized before parsing.");
        var empty = AiExecutionHost.ExtractDeepSeekContent(
            """{"choices":[{"message":{"content":"  "}}]}""");
        Assert(empty is null,
            "Empty DeepSeek content is rejected.");
    }

    private static void TestAiBackendSwitchContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "KoikatuManager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                "Unable to locate the solution root for AI backend switch contract checks.");
        }

        var windowPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "MainWindow.xaml");
        var window = File.ReadAllText(windowPath);
        Assert(
            window.Contains("AI 分析后端", StringComparison.Ordinal) &&
            window.Contains(
                "{Binding AiBackend.SelectedBackend}",
                StringComparison.Ordinal) &&
            window.Contains(
                "{Binding AiBackend.DeepSeekApiKey",
                StringComparison.Ordinal) &&
            window.Contains(
                "{Binding AiBackend.SaveCommand}",
                StringComparison.Ordinal),
            "Main window exposes the AI backend switch panel.");

        var hostPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.Infrastructure",
            "AiExecutionHost.cs");
        var host = File.ReadAllText(hostPath);
        Assert(
            host.Contains(
                "https://api.deepseek.com/chat/completions",
                StringComparison.Ordinal) &&
            host.Contains(
                "\"response_format\"",
                StringComparison.Ordinal),
            "AI execution host supports the DeepSeek API with JSON output mode.");

        var modelsPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.Core",
            "Models.cs");
        var models = File.ReadAllText(modelsPath);
        Assert(
            models.Contains("AiBackendKind AiBackend", StringComparison.Ordinal) &&
            models.Contains("DeepSeekApiKey", StringComparison.Ordinal) &&
            models.Contains("OpencodeModel", StringComparison.Ordinal) &&
            models.Contains("enum AiBackendKind", StringComparison.Ordinal) &&
            models.Contains(
                "Opencode",
                StringComparison.Ordinal),
            "Manager settings persist the AI backend selection, including opencode.");

        var settingsPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "ViewModels",
            "AiBackendSettingsViewModel.cs");
        var settingsViewModel = File.ReadAllText(settingsPath);
        Assert(
            settingsViewModel.Contains("SaveCommand", StringComparison.Ordinal) &&
            settingsViewModel.Contains("deepseek-chat", StringComparison.Ordinal) &&
            settingsViewModel.Contains("deepseek-reasoner", StringComparison.Ordinal) &&
            settingsViewModel.Contains(
                "opencode CLI",
                StringComparison.Ordinal) &&
            settingsViewModel.Contains(
                "OpencodeModel",
                StringComparison.Ordinal),
            "AI backend settings view model persists Codex, DeepSeek or opencode selection.");

        var opencodeHostPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.Infrastructure",
            "AiExecutionHost.cs");
        var opencodeHost = File.ReadAllText(opencodeHostPath);
        Assert(
            opencodeHost.Contains(
                "FindTrustedOpencodeExecutable",
                StringComparison.Ordinal) &&
            opencodeHost.Contains(
                "\"run\"",
                StringComparison.Ordinal) &&
            opencodeHost.Contains(
                "ResolveBackendExecutable",
                StringComparison.Ordinal),
            "AI execution host launches opencode CLI for structured analysis.");
    }


    private static void TestUiThreadAffinityContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "KoikatuManager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                "Unable to locate the solution root for UI thread-affinity contract checks.");
        }

        var viewModelRoot = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "ViewModels");

        var characters = File.ReadAllText(Path.Combine(
            viewModelRoot,
            "CharacterManagerViewModel.cs"));
        Assert(
            characters.Contains(
                "dispatcher.CheckAccess()",
                StringComparison.Ordinal) &&
            characters.Contains(
                ".InvokeAsync(() => HandleInstanceChangedAsync(changed))",
                StringComparison.Ordinal) &&
            characters.Contains(
                "public async Task RefreshAsync()",
                StringComparison.Ordinal) &&
            characters.Contains(
                "InvokeAsync(() => RefreshAsync())",
                StringComparison.Ordinal),
            "Character manager marshals instance changes and refreshes to the UI dispatcher before touching bound collections.");

        var runtime = File.ReadAllText(Path.Combine(
            viewModelRoot,
            "RuntimeMonitorViewModel.cs"));
        Assert(
            runtime.Contains(
                "dispatcher.CheckAccess()",
                StringComparison.Ordinal) &&
            runtime.Contains(
                ".InvokeAsync(() => HandleInstanceChangedAsync(changed))",
                StringComparison.Ordinal),
            "Runtime monitor marshals instance changes to the UI dispatcher.");

        var dashboard = File.ReadAllText(Path.Combine(
            viewModelRoot,
            "DashboardViewModel.cs"));
        Assert(
            dashboard.Contains(
                ".InvokeAsync(() => ApplyToolResultAsync(result))",
                StringComparison.Ordinal) &&
            dashboard.Contains(
                "dispatcher.InvokeAsync(() => RefreshInstanceOptions(selectedId))",
                StringComparison.Ordinal),
            "Dashboard re-dispatches bound collection mutations back to the UI thread.");
        Assert(
            dashboard.Contains(
                "bepinex.environment",
                StringComparison.Ordinal) &&
            dashboard.Contains(
                "ApplyToolResultAsync",
                StringComparison.Ordinal),
            "Dashboard augments scan results with a navigable BepInEx environment warning.");

        foreach (var name in new[] { "HistoryViewModel.cs", "RestoreViewModel.cs" })
        {
            var viewModel = File.ReadAllText(Path.Combine(viewModelRoot, name));
            Assert(
                viewModel.Contains(
                    "InvokeAsync(() => RefreshAsync())",
                    StringComparison.Ordinal),
                $"{name} re-dispatches Run collection refreshes to the UI thread.");
        }
    }

    private static void TestXamlBindingContracts()

    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "KoikatuManager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                "Unable to locate the solution root for XAML contract checks.");
        }

        var viewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "ModDependencyView.xaml");
        var xaml = File.ReadAllText(viewPath);
        Assert(
            xaml.Contains(
                "Value=\"{Binding ScanPercent, Mode=OneWay}\"",
                StringComparison.Ordinal),
            "Read-only MOD scan progress uses an explicit one-way WPF binding.");
        Assert(
            xaml.Contains(
                "Command=\"{Binding SearchMissingDependencyCommand}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "Command=\"{Binding OpenDependencySearchCommand}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "SelectedIndex=\"{Binding SelectedTabIndex}\"",
                StringComparison.Ordinal),
            "Missing scene dependencies expose one-click whitelist search, browser search and tab navigation.");
        Assert(
            xaml.Contains(
                "Command=\"{Binding SelectSceneFolderCommand}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "Command=\"{Binding SelectSceneFileCommand}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "Command=\"{Binding AnalyzeCardCommand}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "SelectedItem=\"{Binding SelectedCardKindOption}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "SelectedItem=\"{Binding SelectedCardDependency}\"",
                StringComparison.Ordinal) &&
            xaml.Contains(
                "IsChecked=\"{Binding HideBaseCandidates}\"",
                StringComparison.Ordinal),
            "Scene and character card dependency selection expose free folder/file pickers, card-kind switching and base-part filtering.");

        var reshadeViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "ReShadeManagerView.xaml");
        var reshadeXaml = File.ReadAllText(reshadeViewPath);
        Assert(
            reshadeXaml.Contains(
                "Command=\"{Binding AnalyzeWithCodexCommand}\"",
                StringComparison.Ordinal) &&
            reshadeXaml.Contains(
                "Command=\"{Binding QuarantineAddonCommand}\"",
                StringComparison.Ordinal) &&
            reshadeXaml.Contains(
                "ItemsSource=\"{Binding AiHistory}\"",
                StringComparison.Ordinal),
            "ReShade UI exposes controlled Codex analysis, persistent history and reversible Add-on quarantine.");

        var pluginViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "PluginManagerView.xaml");
        var pluginXaml = File.ReadAllText(pluginViewPath);
        Assert(
            pluginXaml.Contains(
                "Command=\"{Binding LoadReleaseHistoryCommand}\"",
                StringComparison.Ordinal) &&
            pluginXaml.Contains(
                "Command=\"{Binding ReplacePluginCommand}\"",
                StringComparison.Ordinal) &&
            pluginXaml.Contains(
                "Command=\"{Binding NavigateToRestoreCommand}\"",
                StringComparison.Ordinal) &&
            pluginXaml.Contains(
                "Command=\"{Binding AnalyzePluginCommand}\"",
                StringComparison.Ordinal) &&
            pluginXaml.Contains(
                "SelectedItem=\"{Binding SelectedAiHistory}\"",
                StringComparison.Ordinal),
            "Plugin UI exposes release lookup, persistent AI history, reversible replacement and controlled Codex analysis.");
        Assert(
            pluginXaml.Contains(
                "AiBackend.BackendLabel, RelativeSource={RelativeSource AncestorType={x:Type Window}}, Mode=OneWay",
                StringComparison.Ordinal),
            "Plugin UI treats the read-only AI backend label as a one-way display binding.");

        var runtimeViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "RuntimeMonitorView.xaml");
        var runtimeXaml = File.ReadAllText(runtimeViewPath);
        Assert(
            runtimeXaml.Contains(
                "Foreground=\"{StaticResource CriticalBrush}\"",
                StringComparison.Ordinal) &&
            !runtimeXaml.Contains(
                "StaticResource ErrorBrush",
                StringComparison.Ordinal),
            "Runtime monitor incident alert uses an application-defined brush and cannot crash on page rendering.");
        Assert(
            runtimeXaml.Contains("Text=\"形体物理联动\"", StringComparison.Ordinal) &&
            runtimeXaml.Contains(
                "Command=\"{Binding OpenPhysicsLogCommand}\"",
                StringComparison.Ordinal) &&
            runtimeXaml.Contains(
                "Text=\"{Binding PhysicsConflictText}\"",
                StringComparison.Ordinal),
            "Runtime monitor exposes Soma/MMD status, recent logs and BPC conflict diagnostics.");

        var rescueViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "StudioRescueView.xaml");
        var rescueXaml = File.ReadAllText(rescueViewPath);
        Assert(
            rescueXaml.Contains(
                "Command=\"{Binding AnalyzeIncidentCommand}\"",
                StringComparison.Ordinal) &&
            rescueXaml.Contains(
                "Command=\"{Binding OpenAiReportCommand}\"",
                StringComparison.Ordinal) &&
            rescueXaml.Contains(
                "Text=\"{Binding AiFindingsText}\"",
                StringComparison.Ordinal),
            "Studio rescue UI exposes confirmed Codex incident analysis, findings and saved reports.");

        var historyViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "HistoryView.xaml");
        var historyXaml = File.ReadAllText(historyViewPath);
        Assert(
            historyXaml.Contains(
                "Command=\"{Binding AnalyzeLocallyCommand}\"",
                StringComparison.Ordinal) &&
            historyXaml.Contains(
                "Command=\"{Binding PreviewCommand}\"",
                StringComparison.Ordinal) &&
            historyXaml.Contains(
                "Command=\"{Binding AnalyzeAiCommand}\"",
                StringComparison.Ordinal) &&
            historyXaml.Contains(
                "Command=\"{Binding ExecuteDraftCommand}\"",
                StringComparison.Ordinal) &&
            historyXaml.Contains(
                "SelectedItem=\"{Binding SelectedAiHistory}\"",
                StringComparison.Ordinal),
            "Run history UI exposes local rule merging, redacted preview, confirmed Codex analysis, rollback plans and persistent AI history.");

        var instanceLinksViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "InstanceLinksView.xaml");
        var instanceLinksXaml = File.ReadAllText(instanceLinksViewPath);
        Assert(
            instanceLinksXaml.Contains(
                "Command=\"{Binding SyncCommand}\"",
                StringComparison.Ordinal) &&
            instanceLinksXaml.Contains(
                "Command=\"{Binding RestoreCommand}\"",
                StringComparison.Ordinal) &&
            instanceLinksXaml.Contains(
                "SelectedItem=\"{Binding SelectedSharedOption}\"",
                StringComparison.Ordinal) &&
            instanceLinksXaml.Contains(
                "Command=\"{Binding OpenBackupCommand}\"",
                StringComparison.Ordinal),
            "Instance sharing UI exposes backup-then-link sync, reversible restore and preserved-data navigation.");
        Assert(
            instanceLinksXaml.Contains(
                "ItemsSource=\"{Binding LinkItems}\"",
                StringComparison.Ordinal) &&
            instanceLinksXaml.Contains(
                "Command=\"{Binding AddCustomDirectoryCommand}\"",
                StringComparison.Ordinal) &&
            instanceLinksXaml.Contains(
                "Binding=\"{Binding TargetPath}\"",
                StringComparison.Ordinal),
            "Instance sharing UI exposes selectable custom directories and resolved link targets.");

        var mainWindowPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "MainWindow.xaml");
        var mainWindowXaml = File.ReadAllText(mainWindowPath);
        Assert(
            mainWindowXaml.Contains(
                "DataType=\"{x:Type vm:InstanceLinksViewModel}\"",
                StringComparison.Ordinal) &&
            mainWindowXaml.Contains(
                "<views:InstanceLinksView />",
                StringComparison.Ordinal),
            "Main window registers the InstanceLinks page template so navigation renders the sharing UI instead of a raw type name.");

        var aboutViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "AboutView.xaml");
        var aboutXaml = File.ReadAllText(aboutViewPath);
        Assert(
            mainWindowXaml.Contains(
                "DataType=\"{x:Type vm:AboutViewModel}\"",
                StringComparison.Ordinal) &&
            mainWindowXaml.Contains(
                "<views:AboutView />",
                StringComparison.Ordinal) &&
            aboutXaml.Contains(
                "Command=\"{Binding CheckForUpdatesCommand}\"",
                StringComparison.Ordinal) &&
            aboutXaml.Contains(
                "ItemsSource=\"{Binding Recommendations}\"",
                StringComparison.Ordinal) &&
            aboutXaml.Contains(
                "不会上传游戏路径、配置、角色卡或日志",
                StringComparison.Ordinal),
            "About UI exposes author links, privacy-safe update checks and trusted project recommendations.");
    }

    private static void TestConcurrentLaunchContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "KoikatuManager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                "Unable to locate the solution root for concurrent-launch contract checks.");
        }

        var dashboardPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "ViewModels",
            "DashboardViewModel.cs");
        var dashboard = File.ReadAllText(dashboardPath);
        Assert(
            dashboard.Contains(
                "private readonly HashSet<LaunchSessionKey> _activeLaunchSessions",
                StringComparison.Ordinal) &&
            dashboard.Contains(
                "_ = MonitorLaunchSessionAsync(session);",
                StringComparison.Ordinal) &&
            !dashboard.Contains(
                "!IsBusy && !IsGameRunning && InstanceAvailable",
                StringComparison.Ordinal),
            "Dashboard monitors each application independently and no longer globally disables launch while another session runs.");

        var dashboardViewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "DashboardView.xaml");
        var dashboardXaml = File.ReadAllText(dashboardViewPath);
        Assert(
            dashboardXaml.Contains(
                "本体与工作室可并行；同一个程序仍防止重复启动",
                StringComparison.Ordinal) &&
            dashboardXaml.Contains(
                "体检并启动所选程序",
                StringComparison.Ordinal),
            "Dashboard explains the new concurrent-launch rule and launches the selected application.");

        var maintenanceRoot = directory.Parent?.FullName ??
            throw new InvalidOperationException("Maintenance root is unavailable.");
        var launcherPath = Path.Combine(maintenanceRoot, "Start-KoikatuProfile.ps1");
        var launcher = File.ReadAllText(launcherPath);
        var processStart = launcher.IndexOf(
            "$process=Start-Process",
            StringComparison.Ordinal);
        var earlyRelease = launcher.IndexOf(
            "$mutex.ReleaseMutex()",
            processStart,
            StringComparison.Ordinal);
        var waitForExit = launcher.IndexOf(
            "$process.WaitForExit()",
            processStart,
            StringComparison.Ordinal);
        Assert(
            launcher.Contains(
                "The selected application is already running",
                StringComparison.Ordinal) &&
            !launcher.Contains(
                "Close all Koikatu applications before using a profile launcher.",
                StringComparison.Ordinal) &&
            processStart >= 0 &&
            earlyRelease > processStart &&
            waitForExit > earlyRelease,
            "Profile launcher retains same-application duplicate protection but releases its shared lock before waiting for exit.");

        var repairPath = Path.Combine(maintenanceRoot, "Invoke-KoikatuAutoRepair.ps1");
        var repair = File.ReadAllText(repairPath);
        Assert(
            repair.Contains(
                "$running = @(Get-TargetApplicationProcesses)",
                StringComparison.Ordinal) &&
            repair.Contains(
                "本次只做只读体检，不自动修改共享插件或配置",
                StringComparison.Ordinal) &&
            repair.Contains(
                "@(Get-TargetProcesses).Count -eq 0",
                StringComparison.Ordinal),
            "Preflight blocks only a duplicate application and suppresses shared auto-repairs during a parallel session.");
    }

    private static void TestBridgeProcessIsolationContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "KoikatuManager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                "Unable to locate the solution root for bridge isolation contract checks.");
        }

        var bridgePath = Path.Combine(
            directory.FullName,
            "bridge",
            "KoikatuManager.Bridge",
            "BridgePlugin.cs");
        var bridge = File.ReadAllText(bridgePath);
        Assert(
            bridge.Contains(
                "\"snapshot-\" +",
                StringComparison.Ordinal) &&
            bridge.Contains(
                "\"command-\" +",
                StringComparison.Ordinal) &&
            bridge.Contains(
                "Process.GetCurrentProcess().ProcessName",
                StringComparison.Ordinal) &&
            bridge.Contains(
                "Legacy shared command file",
                StringComparison.Ordinal),
            "Game bridge keeps per-process snapshots and command routing with legacy fallback.");

        var servicePath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.Infrastructure",
            "GameBridgeService.cs");
        var service = File.ReadAllText(servicePath);
        Assert(
            service.Contains(
                "\"snapshot-{processName}.json\"",
                StringComparison.Ordinal) &&
            service.Contains(
                "\"command-{normalizedProcessName}.json\"",
                StringComparison.Ordinal),
            "Manager bridge service reads per-process snapshots and writes per-process commands.");

        var runtimeViewModelPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "ViewModels",
            "RuntimeMonitorViewModel.cs");
        var runtimeViewModel = File.ReadAllText(runtimeViewModelPath);
        Assert(
            runtimeViewModel.Contains(
                "BridgeSnapshot?.ProcessName",
                StringComparison.Ordinal) &&
            runtimeViewModel.Contains(
                "Snapshot?.Process?.ProcessName",
                StringComparison.Ordinal),
            "Runtime monitor routes bridge commands to the live game process.");

        var rescueViewModelPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "ViewModels",
            "StudioRescueViewModel.cs");
        var rescueViewModel = File.ReadAllText(rescueViewModelPath);
        Assert(
            rescueViewModel.Contains(
                "BridgeCommandKind.CreateRescueCheckpoint",
                StringComparison.Ordinal) &&
            rescueViewModel.Contains(
                "\"CharaStudio\"",
                StringComparison.Ordinal),
            "Studio rescue checkpoints are routed to CharaStudio only.");
    }

    private static void TestForceCloseContracts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "KoikatuManager.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException(
                "Unable to locate the solution root for force-close contract checks.");
        }

        var viewPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "Views",
            "RuntimeMonitorView.xaml");
        var view = File.ReadAllText(viewPath);
        Assert(
            view.Contains(
                "强制关闭并标记为主动退出",
                StringComparison.Ordinal) &&
            view.Contains(
                "Command=\"{Binding ForceCloseCommand}\"",
                StringComparison.Ordinal),
            "Runtime monitor exposes the force-close button with the active-exit marker.");

        var viewModelPath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.App",
            "ViewModels",
            "RuntimeMonitorViewModel.cs");
        var viewModel = File.ReadAllText(viewModelPath);
        var markIndex = viewModel.IndexOf(
            "MarkIntentionalShutdownAsync",
            StringComparison.Ordinal);
        var killIndex = viewModel.IndexOf(
            "ForceCloseProcessAsync",
            StringComparison.Ordinal);
        Assert(
            markIndex >= 0 &&
            killIndex > markIndex,
            "Force close marks the session as intentional before killing the process.");

        var rescuePath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.Infrastructure",
            "StudioRescueService.cs");
        var rescue = File.ReadAllText(rescuePath);
        Assert(
            rescue.Contains(
                "IntentionalForceClose",
                StringComparison.Ordinal) &&
            rescue.Contains(
                "MarkIntentionalShutdownAsync",
                StringComparison.Ordinal),
            "Studio rescue persists the intentional-shutdown session marker.");

        var runtimePath = Path.Combine(
            directory.FullName,
            "src",
            "KoikatuManager.Infrastructure",
            "RuntimeMonitorService.cs");
        var runtime = File.ReadAllText(runtimePath);
        Assert(
            runtime.Contains(
                "process.Kill(entireProcessTree: true)",
                StringComparison.Ordinal) &&
            runtime.Contains(
                "ForceCloseProcessAsync",
                StringComparison.Ordinal),
            "Runtime monitor service force-closes only instance-owned processes.");
    }

    private static void TestXamlRuntimeSmoke()
    {
        Exception? failure = null;
        var rendered = false;
        var thread = new Thread(() =>
        {
            try
            {
                var application = new KoikatuManager.App.App();
                application.InitializeComponent();
                var availableSize = new System.Windows.Size(1600, 1000);
                var settings = new SettingsStore(Path.Combine(
                    Path.GetTempPath(),
                    "KoikatuManagerTests",
                    Guid.NewGuid().ToString("N"),
                    "settings.json"));
                var aiBackend = new KoikatuManager.App.ViewModels.AiBackendSettingsViewModel(
                    settings,
                    new AiBackendOptionsProvider());

                var runtime =
                    new KoikatuManager.App.Views.RuntimeMonitorView();
                runtime.Measure(availableSize);
                runtime.Arrange(new System.Windows.Rect(availableSize));

                var rescue =
                    new KoikatuManager.App.Views.StudioRescueView();
                rescue.Measure(availableSize);
                rescue.Arrange(new System.Windows.Rect(availableSize));

                var instanceLinks =
                    new KoikatuManager.App.Views.InstanceLinksView();
                instanceLinks.Measure(availableSize);
                instanceLinks.Arrange(new System.Windows.Rect(availableSize));

                var bepinEx =
                    new KoikatuManager.App.Views.BepInExManagerView();
                bepinEx.Measure(availableSize);
                bepinEx.Arrange(new System.Windows.Rect(availableSize));
                var about =
                    new KoikatuManager.App.Views.AboutView();
                about.Measure(availableSize);
                about.Arrange(new System.Windows.Rect(availableSize));
                var plugin =
                    new KoikatuManager.App.Views.PluginManagerView();
                var bindingWindow = new System.Windows.Window
                {
                    DataContext = new AiBackendBindingHost(aiBackend),
                    Content = plugin,
                    Width = 1600,
                    Height = 1000,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None
                };
                bindingWindow.Show();
                bindingWindow.UpdateLayout();
                bindingWindow.Close();
                rendered = runtime.IsMeasureValid &&
                           rescue.IsMeasureValid &&
                           instanceLinks.IsMeasureValid &&
                           bepinEx.IsMeasureValid &&
                           about.IsMeasureValid &&
                           plugin.IsMeasureValid;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new InvalidOperationException(
                "WPF page runtime smoke test failed.",
                failure);
        }

        Assert(
            rendered,
            "Runtime monitor, Studio rescue, instance sharing, BepInEx, About and bound Plugin UI instantiate and render with the real application resources.");
    }

    private static async Task TestEventBusAsync()
    {
        var bus = new EventBus();
        var received = 0;
        using var subscription = bus.Subscribe<string>(message =>
        {
            if (message == "hello")
            {
                received++;
            }
            return Task.CompletedTask;
        });
        await bus.PublishAsync("hello");
        Assert(received == 1, "Event bus publishes typed events.");
        subscription.Dispose();
        await bus.PublishAsync("hello");
        Assert(received == 1, "Event bus subscription can be removed.");
    }

    private static async Task TestSettingsMigrationAsync()
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "KoikatuManagerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        var path = Path.Combine(temporaryRoot, "settings.json");
        await File.WriteAllTextAsync(path, """
        {
          "schemaVersion": 0,
          "lastInstance": "Legacy",
          "lastApplication": "Studio",
          "resolution": "",
          "windowMode": "",
          "quality": 2,
          "monitor": 0,
          "windowLeft": 0,
          "windowTop": 0,
          "windowWidth": 100,
          "windowHeight": 100
        }
        """);
        var store = new SettingsStore(path);
        var settings = await store.LoadAsync(CancellationToken.None);
        Assert(settings.SchemaVersion == ManagerApi.SettingsSchemaVersion, "Settings schema is migrated.");
        Assert(settings.Resolution == "Profile" && settings.WindowWidth >= 900, "Invalid UI defaults are repaired.");
        Assert(settings.AiBackend == AiBackendKind.Codex &&
               string.IsNullOrWhiteSpace(settings.DeepSeekApiKey) &&
               settings.DeepSeekModel == "deepseek-chat",
            "Settings default to the Codex AI backend without a DeepSeek key.");
        var nonFinite = settings with
        {
            WindowLeft = double.NegativeInfinity,
            WindowTop = double.PositiveInfinity,
            WindowWidth = double.NaN,
            WindowHeight = double.PositiveInfinity
        };
        await store.SaveAsync(nonFinite, CancellationToken.None);
        var repaired = await store.LoadAsync(CancellationToken.None);
        Assert(double.IsFinite(repaired.WindowLeft) &&
               double.IsFinite(repaired.WindowTop) &&
               double.IsFinite(repaired.WindowWidth) &&
               double.IsFinite(repaired.WindowHeight) &&
               new FileInfo(path).Length > 0,
            "Non-finite window coordinates are normalized before atomic settings persistence.");
        var beforeCancelledSave = await File.ReadAllTextAsync(path);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await store.SaveAsync(repaired with { WindowLeft = 777 }, cancelled.Token);
        }
        catch (OperationCanceledException)
        {
        }
        Assert(await File.ReadAllTextAsync(path) == beforeCancelledSave,
            "A cancelled settings save preserves the last valid JSON file.");
        Directory.Delete(temporaryRoot, true);
    }

    private static async Task TestInstanceBoundariesAsync()
    {
        var service = new GameInstanceService();
        var legacy = await service.RefreshAsync(GameInstanceId.Legacy, CancellationToken.None);
        Assert(Path.IsPathFullyQualified(legacy.RootPath) &&
               Directory.Exists(legacy.RootPath),
            "Legacy root is provided dynamically by the instance service.");
        Assert(service.IsPathAllowed(GameInstanceId.Legacy, Path.Combine(legacy.RootPath, "BepInEx", "cache")),
            "BepInEx files are inside the operation boundary.");
        Assert(!service.IsPathAllowed(GameInstanceId.Legacy, Path.Combine(legacy.RootPath, "UserData", "chara")),
            "UserData is excluded from modification operations.");
        Assert(service.IsPathAllowed(
                GameInstanceId.Legacy,
                Path.Combine(legacy.RootPath, "UserData", "chara"),
                allowUserData: true),
            "Typed operations can explicitly opt in to the selected instance UserData.");
        Assert(!service.IsPathAllowed(GameInstanceId.Legacy, @"C:\Windows\notepad.exe"),
            "External paths are rejected.");
    }

    private static async Task TestPortableInstanceConfigurationAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var originalHf4 = ManagerPaths.GetInstanceRoot(GameInstanceId.HF4);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerPortableTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "Portable Pack", "Koikatu");
        Directory.CreateDirectory(Path.Combine(gameRoot, "Koikatu_Data"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "UserData"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "mods"));
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "CharaStudio.exe"),
            new byte[] { 0x4D, 0x5A });
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "Koikatu.exe"),
            new byte[] { 0x4D, 0x5A });
        await File.WriteAllTextAsync(
            Path.Combine(gameRoot, "version"),
            "HF Patch vPortable");
        var configurationPath = Path.Combine(temporaryRoot, "Data", "instances-v1.json");
        try
        {
            var service = new GameInstanceService(configurationPath);
            var candidates = await service.DiscoverAsync(
                new[] { temporaryRoot },
                null,
                CancellationToken.None);
            var candidate = candidates.Single(item =>
                item.RootPath.Equals(gameRoot, StringComparison.OrdinalIgnoreCase));
            Assert(candidate.Flavor == GamePackFlavor.HfPatch &&
                   candidate.HasBepInEx &&
                   candidate.AvailableApplications.Contains(GameApplication.Studio),
                "Portable discovery fingerprints an HF Patch game root.");

            var configured = await service.ConfigureAsync(
                GameInstanceId.Legacy,
                gameRoot,
                CancellationToken.None);
            Assert(configured.RootPath.Equals(gameRoot, StringComparison.OrdinalIgnoreCase) &&
                   File.Exists(configurationPath),
                "Portable instance binding persists an arbitrary absolute game root.");
            Assert(configured.ModRoots.Any(path =>
                    path.Equals(Path.Combine(gameRoot, "mods"),
                        StringComparison.OrdinalIgnoreCase)),
                "Portable instance exposes its own MOD roots.");
        }
        finally
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, originalLegacy);
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.HF4, originalHf4);
            Directory.Delete(temporaryRoot, true);
        }
    }

    private static async Task TestCustomInstancesAndContentPathsAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerCustomInstanceTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "Third Pack");
        var pluginRoot = Path.Combine(temporaryRoot, "Analysis", "Plugins");
        var modRoot = Path.Combine(temporaryRoot, "Analysis", "Mods");
        var femaleRoot = Path.Combine(temporaryRoot, "Analysis", "Female");
        var reshadeRoot = Path.Combine(temporaryRoot, "Analysis", "ReShade");
        var screenshotRoot = Path.Combine(temporaryRoot, "Analysis", "Screenshots");
        foreach (var directory in new[]
                 {
                     Path.Combine(gameRoot, "Koikatu_Data"),
                     Path.Combine(gameRoot, "BepInEx", "plugins"),
                     Path.Combine(gameRoot, "UserData"),
                     pluginRoot,
                     modRoot,
                     femaleRoot,
                     reshadeRoot,
                     screenshotRoot
                 })
        {
            Directory.CreateDirectory(directory);
        }
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "CharaStudio.exe"),
            new byte[] { 0x4D, 0x5A });
        var configurationPath = Path.Combine(
            temporaryRoot,
            "Data",
            "instances-v1.json");
        GameInstanceId customId = default;
        try
        {
            var service = new GameInstanceService(configurationPath);
            var added = await service.AddAsync(
                gameRoot,
                "移动工作包",
                CancellationToken.None);
            customId = added.Id;
            Assert(
                customId != default &&
                service.GetAll().Any(item => item.Id == customId),
                "An arbitrary game pack is added with a stable instance ID.");

            await service.ConfigureContentPathAsync(
                customId,
                InstanceContentPathKind.Plugins,
                pluginRoot,
                CancellationToken.None);
            await service.ConfigureContentPathAsync(
                customId,
                InstanceContentPathKind.Mods,
                modRoot,
                CancellationToken.None);
            await service.ConfigureContentPathAsync(
                customId,
                InstanceContentPathKind.FemaleCharacters,
                femaleRoot,
                CancellationToken.None);
            await service.ConfigureContentPathAsync(
                customId,
                InstanceContentPathKind.ReShade,
                reshadeRoot,
                CancellationToken.None);
            await service.ConfigureContentPathAsync(
                customId,
                InstanceContentPathKind.ReShadeScreenshots,
                screenshotRoot,
                CancellationToken.None);

            var reloaded = new GameInstanceService(configurationPath);
            var descriptor = reloaded.Get(customId);
            Assert(
                descriptor.ContentPaths?.Plugins.Equals(
                    pluginRoot,
                    StringComparison.OrdinalIgnoreCase) == true &&
                descriptor.ModRoots.Contains(
                    modRoot,
                    StringComparer.OrdinalIgnoreCase),
                "Plugin and MOD analysis paths persist per custom instance.");
            Assert(
                descriptor.ContentPaths?.FemaleCharacters.Equals(
                    femaleRoot,
                    StringComparison.OrdinalIgnoreCase) == true &&
                descriptor.ContentPaths.ReShade.Equals(
                    reshadeRoot,
                    StringComparison.OrdinalIgnoreCase) &&
                descriptor.ContentPaths.ReShadeScreenshots.Equals(
                    screenshotRoot,
                    StringComparison.OrdinalIgnoreCase),
                "Character and ReShade analysis paths persist per custom instance.");
            Assert(
                reloaded.IsPathAllowed(customId, pluginRoot) &&
                !reloaded.IsPathAllowed(customId, femaleRoot) &&
                reloaded.IsPathAllowed(customId, femaleRoot, allowUserData: true),
                "Custom analysis roots retain operation and UserData boundaries.");
        }
        finally
        {
            if (customId != default &&
                customId != GameInstanceId.Legacy &&
                customId != GameInstanceId.HF4)
            {
                ManagerPaths.RemoveInstanceRoot(customId);
            }
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacy);
            Directory.Delete(temporaryRoot, true);
        }
    }

    private static async Task TestReShadeCatalogAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var originalHf4 = ManagerPaths.GetInstanceRoot(GameInstanceId.HF4);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerReShadeTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "Koikatu");
        var reshadeRoot = Path.Combine(gameRoot, "ReShade");
        var shaderRoot = Path.Combine(gameRoot, "reshade-shaders", "Shaders");
        Directory.CreateDirectory(Path.Combine(gameRoot, "Koikatu_Data"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "UserData"));
        Directory.CreateDirectory(reshadeRoot);
        Directory.CreateDirectory(shaderRoot);
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "CharaStudio.exe"),
            new byte[] { 0x4D, 0x5A });
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "dxgi.dll"),
            new byte[] { 0x4D, 0x5A });
        var addonPath = Path.Combine(gameRoot, "KKReshade.addon");
        await File.WriteAllBytesAsync(
            addonPath,
            new byte[] { 9, 8, 7, 6 });
        await File.WriteAllTextAsync(
            Path.Combine(gameRoot, "ReShade.log"),
            $"""
             10:53:41:451 | INFO | Loading add-on from '{addonPath}' ...
             10:53:41:452 | INFO | Registered add-on "KK Reshade" v1.0.1 using ReShade API version 18.
             """);
        var presetPath = Path.Combine(reshadeRoot, "Portable.ini");
        await File.WriteAllTextAsync(
            presetPath,
            "Techniques=Tone@Test.fx,Missing@Missing.fx" +
            Environment.NewLine +
            "[Tone@Test.fx]" +
            Environment.NewLine +
            "Strength=1");
        await File.WriteAllTextAsync(
            Path.Combine(shaderRoot, "Test.fx"),
            "// deterministic test shader");
        await File.WriteAllBytesAsync(
            Path.Combine(reshadeRoot, "Portable.png"),
            new byte[] { 1, 2, 3 });
        await File.WriteAllBytesAsync(
            Path.Combine(reshadeRoot, "Portable Before.png"),
            new byte[] { 1, 2, 3 });
        await File.WriteAllBytesAsync(
            Path.Combine(reshadeRoot, "Standalone.png"),
            new byte[] { 4, 5, 6 });
        await File.WriteAllTextAsync(
            Path.Combine(gameRoot, "ReShade.ini"),
            $"""
             [GENERAL]
             PresetPath={presetPath}
             EffectSearchPaths=.\reshade-shaders\Shaders
             TextureSearchPaths=.\reshade-shaders\Textures
             PerformanceMode=0
             SkipLoadingDisabledEffects=0
             [SCREENSHOT]
             SavePath={reshadeRoot}
             SaveBeforeShot=1
             SavePresetFile=1
             """);
        try
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, gameRoot);
            var instances = new GameInstanceService(
                Path.Combine(temporaryRoot, "instances-v1.json"));
            var service = new ReShadeService(instances, new EventBus());
            var snapshot = await service.InspectAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            var preset = snapshot.Presets.Single(item => item.IsActive);
            Assert(snapshot.IsInstalled &&
                   snapshot.Screenshots.Count == 3 &&
                   preset.Techniques.Count == 2,
                "ReShade catalog resolves loader, active preset, effects and screenshots.");
            Assert(preset.MissingEffectFiles.SequenceEqual(
                    new[] { "Missing.fx" },
                    StringComparer.OrdinalIgnoreCase),
                "ReShade catalog distinguishes present and missing effect files.");
            Assert(preset.BeforePreviewPath is not null &&
                   preset.AfterPreviewPath is not null,
                "ReShade catalog pairs Before/After preview images with a preset.");
            var addon = snapshot.Addons?.Single() ??
                        throw new InvalidOperationException("Expected one ReShade Add-on.");
            Assert(addon is
                   {
                       IsLoaded: true,
                       ApiVersion: 18,
                       Version: "1.0.1"
                   } &&
                   snapshot.Configuration is
                   {
                       SaveBeforeShot: true,
                       SavePresetFile: true,
                       SkipLoadingDisabledEffects: false
                   },
                "ReShade inspection resolves configuration flags and loaded Add-on API metadata.");
            var safeLoading = service.BuildEffectLoadingModePlan(
                GameInstanceId.Legacy,
                snapshot,
                loadOnlyEnabledEffects: true);
            var safeLoadingStep = safeLoading.Steps.Single();
            Assert(safeLoading.SupportsRollback &&
                   safeLoading.RequiresGameStopped &&
                   safeLoadingStep.Kind == OperationKind.UpdateIniValue &&
                   safeLoadingStep.IniSection == "GENERAL" &&
                   safeLoadingStep.IniKey == "SkipLoadingDisabledEffects" &&
                   safeLoadingStep.IniValue == "1",
                "ReShade safe startup is expressed as a reversible typed INI update.");
            var quarantine = service.BuildQuarantineAddonPlan(
                GameInstanceId.Legacy,
                addon);
            Assert(quarantine.SupportsRollback &&
                   quarantine.RequiresGameStopped &&
                   quarantine.Steps.Single().Kind == OperationKind.MoveToQuarantine,
                "ReShade Add-on disablement is a game-stopped reversible quarantine plan.");
            var ai = new CodexReShadeAnalysisService(
                instances,
                new EventBus(),
                new AiBackendOptionsProvider());
            var preview = ai.BuildPreview(snapshot, preset);
            Assert(preview.TransmittedFilePaths.Count == 2 &&
                   !preview.RedactedConfiguration.Contains(
                       gameRoot,
                       StringComparison.OrdinalIgnoreCase) &&
                   preview.AddonCount == 1,
                "Codex ReShade preview sends only paired images and a path-redacted configuration summary.");
            var singleScreenshot = snapshot.Screenshots.Single(item =>
                item.FileName.Equals(
                    "Standalone.png",
                    StringComparison.OrdinalIgnoreCase));
            var singlePreview = ai.BuildScreenshotPreview(
                snapshot,
                singleScreenshot);
            Assert(singlePreview.AnalysisMode == "SingleScreenshot" &&
                   singlePreview.TransmittedFilePaths.Count == 1 &&
                   singlePreview.TransmittedFilePaths[0] ==
                   singleScreenshot.Path,
                "Codex active screenshot analysis sends one trusted image without inventing a comparison pair.");
            var availability = ai.GetAvailability();
            var trustedCodexRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenAI",
                "Codex",
                "bin");
            Assert(!availability.IsAvailable ||
                   availability.ExecutablePath!.StartsWith(
                       trustedCodexRoot,
                       StringComparison.OrdinalIgnoreCase),
                "Codex integration only selects the trusted desktop application binary.");
            var portable = service.BuildPortablePathPlan(
                GameInstanceId.Legacy,
                snapshot);
            Assert(portable.SupportsRollback &&
                   portable.Steps.All(step =>
                       step.Kind is OperationKind.UpdateIniValue or
                           OperationKind.CreateDirectory),
                "ReShade path conversion is expressed as a reversible typed plan.");
            if (instances.GetAll().Any(item =>
                    item.Id == GameInstanceId.HF4))
            {
                var crossInstance = service.BuildCopyPresetPlan(
                    preset,
                    GameInstanceId.HF4);
                Assert(crossInstance.Steps.Single().DestinationInstance ==
                       GameInstanceId.HF4,
                    "ReShade presets can be copied through the cross-instance operation boundary.");
            }
            else
            {
                Console.WriteLine(
                    "  - skipping ReShade cross-instance preset copy: HF4 is not configured.");
            }
        }
        finally
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, originalLegacy);
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.HF4, originalHf4);
            Directory.Delete(temporaryRoot, true);
        }
    }

    private static async Task TestApplicationUpdateServiceAsync()
    {
        const string releaseUrl =
            "https://github.com/DevoLutioner/KoikatuManager/releases/tag/v3.8.1";
        const string releaseJson = """
            {
              "tag_name": "v3.8.1",
              "html_url": "https://github.com/DevoLutioner/KoikatuManager/releases/tag/v3.8.1",
              "published_at": "2026-08-09T08:30:00Z"
            }
            """;
        using var client = new HttpClient(
            new StaticApplicationReleaseHandler(releaseJson));
        var service = new ApplicationUpdateService(client);
        var result = await service.CheckAsync("3.8.0", CancellationToken.None);

        Assert(
            result.UpdateAvailable &&
            result.CurrentVersion == "3.8.0" &&
            result.LatestVersion == "3.8.1" &&
            result.ReleaseUrl == releaseUrl &&
            result.PublishedAt == DateTimeOffset.Parse("2026-08-09T08:30:00Z"),
            "Application update checks parse the trusted latest-release response and detect a newer version.");
        Assert(
            !ApplicationUpdateService.IsNewerRelease("3.8.0", "v3.8.0") &&
            ApplicationUpdateService.IsNewerRelease("3.8.0", "v3.9.0"),
            "Application update comparison handles v-prefixed semantic versions.");
    }

    private static async Task TestPluginUpdateWorkflowAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var originalHf4 = ManagerPaths.GetInstanceRoot(GameInstanceId.HF4);
        var originalProfileRoot = ManagerPaths.ProfileRoot;
        var sourcePlugin = Directory.EnumerateFiles(
                Path.Combine(originalLegacy, "BepInEx", "plugins"),
                "KKAPI.dll",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true
                })
            .FirstOrDefault() ??
            throw new FileNotFoundException(
                "The deterministic plugin update test requires KKAPI.dll.");
        var sourceDependency = Directory.EnumerateFiles(
                Path.Combine(originalLegacy, "BepInEx", "plugins"),
                "ExtensibleSaveFormat.dll",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true
                })
            .FirstOrDefault() ??
            throw new FileNotFoundException(
                "The deterministic plugin update test requires ExtensibleSaveFormat.dll.");
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerPluginUpdateTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "Koikatu");
        var pluginRoot = Path.Combine(gameRoot, "BepInEx", "plugins", "KKAPI");
        var scriptRoot = Path.Combine(
            gameRoot,
            "BepInEx",
            "plugins",
            "Console",
            "Lib");
        var profileRoot = Path.Combine(temporaryRoot, "Profiles");
        Directory.CreateDirectory(Path.Combine(gameRoot, "Koikatu_Data"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "UserData"));
        Directory.CreateDirectory(pluginRoot);
        Directory.CreateDirectory(scriptRoot);
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "CharaStudio.exe"),
            new byte[] { 0x4D, 0x5A });
        var localPluginPath = Path.Combine(pluginRoot, "KKAPI.dll");
        File.Copy(sourcePlugin, localPluginPath);
        File.Copy(
            sourceDependency,
            Path.Combine(pluginRoot, "ExtensibleSaveFormat.dll"));
        await File.WriteAllTextAsync(
            Path.Combine(gameRoot, "output_log.txt"),
            $"[Error] marco.kkapi failed near {gameRoot}\\UserData\\scene.png");
        await File.WriteAllTextAsync(
            Path.Combine(scriptRoot, "vngameengine.py"),
            "vnge_version = \"44.1\"\n");
        await File.WriteAllTextAsync(
            Path.Combine(scriptRoot, "mmddirector.py"),
            "from vngameengine import vnge_version\n");
        await File.WriteAllTextAsync(
            Path.Combine(gameRoot, "VNGE Patreon.txt"),
            "VNGE: https://www.patreon.com/KeiPlugins\n");

        byte[] innerPackageBytes;
        using (var packageStream = new MemoryStream())
        {
            using (var archive = new ZipArchive(
                       packageStream,
                       ZipArchiveMode.Create,
                       leaveOpen: true))
            {
                var entry = archive.CreateEntry(
                    "BepInEx/plugins/KKAPI/KKAPI.dll",
                    CompressionLevel.NoCompression);
                await using var target = entry.Open();
                await using var source = new FileStream(
                    sourcePlugin,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite);
                await source.CopyToAsync(target);
            }
            innerPackageBytes = packageStream.ToArray();
        }
        byte[] packageBytes;
        using (var packageStream = new MemoryStream())
        {
            using (var archive = new ZipArchive(
                       packageStream,
                       ZipArchiveMode.Create,
                       leaveOpen: true))
            {
                var entry = archive.CreateEntry(
                    "KK_ModdingAPI_component_v-test.zip",
                    CompressionLevel.NoCompression);
                await using var target = entry.Open();
                await target.WriteAsync(innerPackageBytes);
            }
            packageBytes = packageStream.ToArray();
        }
        var packageHash = Convert.ToHexString(SHA256.HashData(packageBytes));
        const string repository = "IllusionMods/IllusionModdingAPI";
        const string tag = "v-test";
        const string asset = "KK_ModdingAPI_v-test.zip";
        var downloadUrl =
            $"https://github.com/{repository}/releases/download/{tag}/{asset}";
        var releaseJson =
            $$"""
              [
                {
                  "tag_name": "{{tag}}",
                  "name": "Test release",
                  "html_url": "https://github.com/{{repository}}/releases/tag/{{tag}}",
                  "published_at": "2026-07-27T00:00:00Z",
                  "created_at": "2026-07-27T00:00:00Z",
                  "draft": false,
                  "prerelease": false,
                  "body": "Deterministic update test.",
                  "assets": [
                    {
                      "name": "{{asset}}",
                      "browser_download_url": "{{downloadUrl}}",
                      "size": {{packageBytes.Length}},
                      "digest": "sha256:{{packageHash}}"
                    }
                  ]
                }
              ]
              """;
        try
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, gameRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.HF4,
                Path.Combine(temporaryRoot, "UnavailableHF4"));
            ManagerPaths.ConfigureProfileRoot(profileRoot);
            var instances = new GameInstanceService(
                Path.Combine(temporaryRoot, "instances-v1.json"));
            var events = new EventBus();
            var catalogService = new PluginCatalogService(instances, events);
            var snapshot = await catalogService.ScanAsync(
                GameInstanceId.Legacy,
                false,
                null,
                CancellationToken.None);
            var plugin = snapshot.Entries.Single(item =>
                item.Guid.Equals("marco.kkapi", StringComparison.OrdinalIgnoreCase));
            var scriptEntries = snapshot.Entries
                .Where(item =>
                    item.ArtifactKind == PluginArtifactKind.ScriptPlugin)
                .ToArray();
            var vnge = scriptEntries.Single(item =>
                item.Guid.Equals(
                    "script.vnge.core",
                    StringComparison.OrdinalIgnoreCase));
            var mmdd = scriptEntries.Single(item =>
                item.Guid.Equals(
                    "script.vnge.mmddirector",
                    StringComparison.OrdinalIgnoreCase));
            Assert(scriptEntries.Length == 2 &&
                   vnge.Version == "44.1" &&
                   vnge.IsFoundation &&
                   !vnge.CanQuarantine &&
                   mmdd.CanQuarantine,
                "Plugin catalog detects VNGE script entry points, bundle version and dependency safety.");
            var scriptPlan = catalogService.BuildQuarantinePlan(
                GameInstanceId.Legacy,
                mmdd);
            Assert(scriptPlan.SupportsRollback &&
                   scriptPlan.Steps.Single().Kind == OperationKind.MoveToQuarantine &&
                   scriptPlan.Steps.Single().SourcePath.EndsWith(
                       "mmddirector.py",
                       StringComparison.OrdinalIgnoreCase),
                "Leaf VNGE scripts use a typed reversible entry-point quarantine plan.");
            var http = new HttpClient(new StaticPluginReleaseHandler(
                releaseJson,
                downloadUrl,
                packageBytes));
            var updates = new PluginUpdateService(instances, events, http);
            var releases = await updates.GetReleasesAsync(
                GameInstanceId.Legacy,
                plugin,
                true,
                CancellationToken.None);
            Assert(releases.Releases.Count == 1 &&
                   releases.Releases[0].ExpectedSha256 == packageHash,
                "Plugin history uses the whitelisted GitHub release asset and published SHA-256.");

            var downloaded = await updates.DownloadAsync(
                GameInstanceId.Legacy,
                snapshot,
                plugin,
                releases.Releases[0],
                null,
                CancellationToken.None);
            Console.WriteLine(
                $"PLUGIN-UPDATE-TEST canReplace={downloaded.CanReplace} " +
                $"local={plugin.Version} downloaded={downloaded.MatchingPluginVersion}");
            foreach (var finding in downloaded.Findings)
            {
                Console.WriteLine(
                    $"PLUGIN-UPDATE-FINDING {finding.Severity} {finding.Code} " +
                    $"{finding.Title}: {finding.Detail}");
            }
            Assert(downloaded.CanReplace &&
                   downloaded.MatchingPluginVersion == plugin.Version &&
                   downloaded.Assemblies.Single(item =>
                       item.Plugins.Any(candidate =>
                           candidate.Guid.Equals(
                               plugin.Guid,
                               StringComparison.OrdinalIgnoreCase))).Sha256 ==
                   plugin.Sha256,
                "Nested official plugin packs are safely unpacked and inspected by real BepInPlugin GUID before replacement.");
            var plan = updates.BuildReplacePlan(
                GameInstanceId.Legacy,
                plugin,
                downloaded);
            Assert(plan.SupportsRollback &&
                   plan.RequiresGameStopped &&
                   plan.Steps.Single().Kind == OperationKind.ReplaceFile,
                "Plugin replacement is a game-stopped typed plan with hash-backed rollback.");
            var reports = new JsonReportStore();
            var operationEvents = new EventBus();
            var backups = new BackupService(reports, instances);
            var operations = new OperationService(
                instances,
                backups,
                reports,
                operationEvents);
            var restore = new RestoreService(
                reports,
                instances,
                operationEvents);
            var scriptResult = await operations.ExecuteAsync(
                scriptPlan,
                true,
                CancellationToken.None);
            Assert(!File.Exists(Path.Combine(scriptRoot, "mmddirector.py")),
                "Script plugin quarantine disables the selected entry point without deleting shared VNGE files.");
            await restore.RestoreRunAsync(
                GameInstanceId.Legacy,
                scriptResult.RunId,
                true,
                CancellationToken.None);
            Assert(File.Exists(Path.Combine(scriptRoot, "mmddirector.py")) &&
                   File.Exists(Path.Combine(scriptRoot, "vngameengine.py")),
                "Script plugin rollback restores the entry point and preserves the VNGE core.");
            var operationResult = await operations.ExecuteAsync(
                plan,
                true,
                CancellationToken.None);
            Assert(operationResult.Backups.Count == 1 &&
                   File.Exists(localPluginPath),
                "Plugin update executes only after creating one backup of the target DLL.");
            await restore.RestoreRunAsync(
                GameInstanceId.Legacy,
                operationResult.RunId,
                true,
                CancellationToken.None);
            Assert(Convert.ToHexString(SHA256.HashData(
                       await File.ReadAllBytesAsync(localPluginPath))) ==
                   plugin.Sha256 &&
                   File.Exists(Path.Combine(
                       reports.GetRunDirectory(
                           GameInstanceId.Legacy,
                           operationResult.RunId),
                       "restore-result.json")),
                "Plugin update rollback restores the original DLL hash and writes a restore receipt.");

            var ai = new CodexPluginAnalysisService(
                instances,
                events,
                new AiBackendOptionsProvider());
            var preview = ai.BuildPreview(plugin, releases.Releases);
            Assert(preview.ReleaseCount == 1 &&
                   preview.ErrorEvidenceCount == 1 &&
                   !preview.RedactedMetadata.Contains(
                       gameRoot,
                       StringComparison.OrdinalIgnoreCase),
                "Codex plugin preview combines versions and relevant errors while redacting absolute paths.");

            var journal =
                new ExternalPluginChangeJournalService(reports, instances);
            var initialCapture = await journal.CaptureAsync(
                CancellationToken.None);
            Assert(initialCapture.Count == 0 &&
                   File.Exists(Path.Combine(
                       profileRoot,
                       "SafetyVault",
                       GameInstanceId.Legacy.ToString(),
                       "plugin-baseline-v1.json")),
                "External plugin journal creates a content-addressed baseline without a false first-run change.");

            File.Copy(sourceDependency, localPluginPath, true);
            var replacementCapture = await journal.CaptureAsync(
                CancellationToken.None);
            var replacementRun = replacementCapture.Single();
            Assert(replacementRun.Status == "ExternalChangeDetected" &&
                   replacementRun.AppliedCount == 1 &&
                   File.Exists(replacementRun.ReportPath),
                "A script-side DLL replacement creates a standard restorable RunId and manifest.");
            await restore.RestoreRunAsync(
                GameInstanceId.Legacy,
                replacementRun.RunId,
                true,
                CancellationToken.None);
            Assert(Convert.ToHexString(SHA256.HashData(
                       await File.ReadAllBytesAsync(localPluginPath))) ==
                   plugin.Sha256,
                "External DLL replacement rollback restores the safety-vault baseline hash.");
            Assert((await journal.CaptureAsync(CancellationToken.None)).Count == 0,
                "A completed rollback is accepted as a managed reverse transition on the next capture.");

            var externallyAddedPath = Path.Combine(
                pluginRoot,
                "ScriptInstalledPlugin.dll");
            File.Copy(sourceDependency, externallyAddedPath);
            var additionCapture = await journal.CaptureAsync(
                CancellationToken.None);
            var additionRun = additionCapture.Single();
            await restore.RestoreRunAsync(
                GameInstanceId.Legacy,
                additionRun.RunId,
                true,
                CancellationToken.None);
            Assert(!File.Exists(externallyAddedPath),
                "External DLL installation rollback removes only the unchanged newly added file.");
            Assert((await journal.CaptureAsync(CancellationToken.None)).Count == 0,
                "External DLL addition rollback does not generate a duplicate history incident.");
        }
        finally
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, originalLegacy);
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.HF4, originalHf4);
            ManagerPaths.ConfigureProfileRoot(originalProfileRoot);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestAiAnalysisHistoryAsync()
    {
        var originalProfileRoot = ManagerPaths.ProfileRoot;
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerAiHistoryTests",
            Guid.NewGuid().ToString("N"));
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        try
        {
            ManagerPaths.ConfigureProfileRoot(temporaryRoot);
            var pluginDirectory = Path.Combine(
                ManagerPaths.GetPluginAiRoot(GameInstanceId.Legacy),
                "plugin-history-test");
            Directory.CreateDirectory(pluginDirectory);
            var pluginDocument = new PluginAiAnalysisDocument(
                1,
                "Persistent plugin advice",
                "medium",
                "1.2.3",
                88,
                Array.Empty<PluginAiFinding>(),
                Array.Empty<PluginAiDependencyAdvice>(),
                Array.Empty<PluginAiUpdateStep>(),
                "Rollback when Studio validation fails.",
                "Test");
            await File.WriteAllTextAsync(
                Path.Combine(pluginDirectory, "analysis.json"),
                JsonSerializer.Serialize(pluginDocument, jsonOptions));
            await File.WriteAllTextAsync(
                Path.Combine(pluginDirectory, "input-manifest.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        createdAt = DateTimeOffset.Parse(
                            "2026-07-28T10:00:00+08:00"),
                        pluginId = "plugin.test.id",
                        pluginName = "History Test Plugin"
                    },
                    jsonOptions));

            var reshadeDirectory = Path.Combine(
                ManagerPaths.GetReShadeAiRoot(GameInstanceId.Legacy),
                "reshade-history-test");
            Directory.CreateDirectory(reshadeDirectory);
            var reshadeDocument = new ReShadeAiAnalysisDocument(
                1,
                "Persistent screenshot advice",
                new ReShadeAiScoreSet(50, 50, 50, 50, 50, 50),
                Array.Empty<ReShadeAiVisualDifference>(),
                Array.Empty<ReShadeAiIssue>(),
                Array.Empty<ReShadeAiRecommendation>(),
                Array.Empty<ReShadeAiPluginAdvice>(),
                "Test");
            await File.WriteAllTextAsync(
                Path.Combine(reshadeDirectory, "analysis.json"),
                JsonSerializer.Serialize(reshadeDocument, jsonOptions));
            await File.WriteAllTextAsync(
                Path.Combine(reshadeDirectory, "input-manifest.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        createdAt = DateTimeOffset.Parse(
                            "2026-07-28T10:05:00+08:00"),
                        presetName = "Standalone.png",
                        analysisMode = "SingleScreenshot"
                    },
                    jsonOptions));

            var store = new AiAnalysisHistoryStore();
            var pluginHistory = await store.LoadPluginHistoryAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            var reshadeHistory = await store.LoadReShadeHistoryAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            Assert(pluginHistory.Single() is
                   {
                       SubjectId: "plugin.test.id",
                       SubjectName: "History Test Plugin"
                   } &&
                   pluginHistory[0].Document.Confidence == 88,
                "Plugin AI history restores the subject identity and complete structured advice.");
            Assert(reshadeHistory.Single() is
                   {
                       SubjectName: "Standalone.png",
                       AnalysisMode: "SingleScreenshot"
                   },
                "ReShade AI history restores single-image analysis mode across page and process lifetimes.");

            var runDirectory = Path.Combine(
                ManagerPaths.GetRunAiRoot(GameInstanceId.Legacy),
                "run-history-test");
            Directory.CreateDirectory(runDirectory);
            var runDocument = new RunAiAnalysisDocument(
                1,
                "Persistent run advice",
                "Postflight",
                "Plugin compatibility noise",
                62,
                Array.Empty<RunAiFinding>(),
                Array.Empty<RunAiRecommendedAction>(),
                "Only local drafts are executable.",
                "No additional evidence needed.",
                "Test");
            await File.WriteAllTextAsync(
                Path.Combine(runDirectory, "analysis.json"),
                JsonSerializer.Serialize(runDocument, jsonOptions));
            await File.WriteAllTextAsync(
                Path.Combine(runDirectory, "input-manifest.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        createdAt = DateTimeOffset.Parse(
                            "2026-07-28T10:10:00+08:00"),
                        runId = "history-run-001"
                    },
                    jsonOptions));
            var runHistory = await store.LoadRunHistoryAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            Assert(runHistory.Single() is
                   {
                       RunId: "history-run-001"
                   } &&
                   runHistory[0].Document.Confidence == 62,
                "Run AI history restores the originating run id and structured advice.");
        }
        finally
        {
            ManagerPaths.ConfigureProfileRoot(originalProfileRoot);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestResourceProviderAsync()
    {
        var service = new GameInstanceService();
        var provider = new ResourceCapabilityProvider();
        var roots = await provider.DiscoverRootsAsync(service.Get(GameInstanceId.Legacy), CancellationToken.None);
        Assert(roots.Count > 0, "Resource capability probe discovers existing roots.");
        var page = await provider.QueryAsync(
            new ResourceQuery(GameInstanceId.Legacy, null, "CharacterCard", 0, 25),
            CancellationToken.None);
        Assert(page.Items.Count == 0 && !page.HasMore,
            "V1 resource provider exposes capability without indexing UserData.");
    }

    private static async Task TestRuntimeMonitorAsync()
    {
        IGameInstanceService instances = new NonRunningInstanceService();
        var monitor = new RuntimeMonitorService(instances);
        var snapshot = await monitor.CaptureAsync(GameInstanceId.Legacy, CancellationToken.None);
        Assert(snapshot.SystemMemory.TotalBytes > 0,
            "Runtime monitor samples physical memory through the Windows API.");
        Assert(snapshot.ReShade.IsInstalled &&
               !string.IsNullOrWhiteSpace(snapshot.ReShade.PresetPath),
            "Runtime monitor resolves an active ReShade preset, including a zero-effect safe-load preset.");
        Assert(!string.IsNullOrWhiteSpace(snapshot.Scene.Activity),
            "Runtime monitor returns a clearly classified scene observation.");
        Assert(snapshot.Physics is not null,
            "Runtime monitor includes the physics-plugin integration snapshot.");

        var physicsRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManager.PhysicsIntegrationTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var pluginRoot = Path.Combine(physicsRoot, "BepInEx", "plugins");
            Directory.CreateDirectory(Path.Combine(pluginRoot, "ThighPhysicsController"));
            Directory.CreateDirectory(Path.Combine(pluginRoot, "MmdDynamicBoneStabilizer"));
            Directory.CreateDirectory(Path.Combine(pluginRoot, "BreastPhysicsController"));
            File.WriteAllBytes(
                Path.Combine(pluginRoot, "ThighPhysicsController", "ThighPhysicsController.dll"),
                new byte[] { 1, 2, 3 });
            File.WriteAllBytes(
                Path.Combine(pluginRoot, "MmdDynamicBoneStabilizer", "MmdDynamicBoneStabilizer.dll"),
                new byte[] { 4, 5, 6 });
            var conflictingBpc = Path.Combine(
                pluginRoot,
                "BreastPhysicsController",
                "BreastPhysicsController.dll");
            File.WriteAllBytes(conflictingBpc, new byte[] { 7, 8, 9 });
            var physicsLog = string.Join('\n', new[]
            {
                "[Info : BepInEx] Loading [Soma Dynamics 1.0.0.0]",
                "[Info : Soma Dynamics] Soma Dynamics initialized (autoApply=True)",
                "[Info : Unity Log] FPC_PRESET_APPLY level=Medium scope=WholeBody modes=Preserved",
                "[Info : BepInEx] Loading [MMD DynamicBone Stabilizer 1.1.0]",
                "[Info : MMD DynamicBone Stabilizer] MMD DynamicBone stabilization active for Test: hair/clothes=8, ver02=3, unityCloth=1, skirtChains=2, skirtSpheres=4, motionAnchors=3."
            });
            var physics = PhysicsIntegrationInspector.Capture(
                physicsRoot,
                physicsLog,
                processRunning: true,
                Path.Combine(physicsRoot, "BepInEx", "LogOutput.log"));
            Assert(physics.SomaDynamics.IsEnabled && physics.SomaDynamics.IsLoaded &&
                   physics.SomaDynamics.IsActive,
                "Physics integration identifies an active Soma Dynamics session.");
            Assert(physics.MmdDynamicBoneStabilizer.IsEnabled &&
                   physics.MmdDynamicBoneStabilizer.IsLoaded &&
                   physics.MmdDynamicBoneStabilizer.IsActive,
                "Physics integration identifies active MMD stabilization.");
            Assert(physics.ActiveLegacyConflicts.SequenceEqual(
                    new[] { "BreastPhysicsController" }),
                "Physics integration reports only active legacy BPC DLL conflicts.");
            Assert(physics.RecentEvents.Any(line => line.Contains("FPC_PRESET_APPLY")) &&
                   physics.RecentEvents.Any(line => line.Contains("skirtChains=2")),
                "Physics integration exposes compact recent Soma and MMD events.");

            File.Move(conflictingBpc, Path.ChangeExtension(conflictingBpc, ".disabled"));
            var paused = PhysicsIntegrationInspector.Capture(
                physicsRoot,
                physicsLog + "\n[Info : MMD DynamicBone Stabilizer] " +
                "MMD DynamicBone stabilization paused for Test.",
                processRunning: true,
                null);
            Assert(paused.ActiveLegacyConflicts.Count == 0 &&
                   !paused.MmdDynamicBoneStabilizer.IsActive,
                "Disabled BPC files do not conflict and a later pause clears MMD active state.");
        }
        finally
        {
            if (Directory.Exists(physicsRoot))
            {
                Directory.Delete(physicsRoot, recursive: true);
            }
        }

        var runningStudios = Process.GetProcessesByName("CharaStudio");
        try
        {
            if (runningStudios.Length == 1)
            {
                string? studioPath = null;
                try
                {
                    studioPath = runningStudios[0].MainModule?.FileName;
                }
                catch
                {
                    // An elevated Studio may refuse the path query; log recency decides ownership.
                }

                var attributable = instances.GetAll().Any(item =>
                    (!string.IsNullOrWhiteSpace(studioPath) &&
                     studioPath.StartsWith(
                         Path.GetFullPath(item.RootPath).TrimEnd('\\') + "\\",
                         StringComparison.OrdinalIgnoreCase)) ||
                    HasRecentLogActivity(item, runningStudios[0]));
                if (attributable)
                {
                    var hf4 = await monitor.CaptureAsync(
                        GameInstanceId.HF4,
                        CancellationToken.None);
                    Assert(snapshot.Process is not null || hf4.Process is not null,
                        "Runtime monitor recognizes the single active elevated Studio in its owning instance.");
                }
                else
                {
                    Console.WriteLine(
                        "  - skipping single-studio attribution check: the running Studio is not owned by a configured instance.");
                }
            }
        }
        finally
        {
            foreach (var process in runningStudios)
            {
                process.Dispose();
            }
        }
    }

    private static async Task TestCharacterCardsAsync()
    {
        var instances = new GameInstanceService();
        var cards = new CharacterCardService(instances);
        var expectedRoot = Path.Combine(
            instances.Get(GameInstanceId.Legacy).RootPath,
            "UserData",
            "chara") + Path.DirectorySeparatorChar;
        var page = await cards.QueryAsync(
            new CharacterCardQuery(
                GameInstanceId.Legacy,
                CharacterCardKind.All,
                string.Empty,
                0,
                5),
            CancellationToken.None);
        Assert(page.TotalCount > 0 && page.Items.Count is > 0 and <= 5,
            "Character card provider enumerates paged read-only metadata.");
        Assert(page.Items.All(item =>
                item.Path.StartsWith(
                    expectedRoot,
                    StringComparison.OrdinalIgnoreCase)),
            "Character card provider remains inside the selected instance.");
    }

    private static async Task TestResourceLibraryAsync()
    {
        var instances = new GameInstanceService();
        var library = new ResourceLibraryService(instances);
        var expectedRoot = Path.Combine(
            instances.Get(GameInstanceId.Legacy).RootPath,
            "UserData",
            "chara",
            "female") + Path.DirectorySeparatorChar;
        var folders = await library.GetFoldersAsync(
            GameInstanceId.Legacy,
            ManagedResourceKind.FemaleCharacter,
            CancellationToken.None);
        Assert(folders.Count == 1 && folders[0].Children.Count >= 0,
            "Resource library exposes a folder tree rooted in UserData.");
        var page = await library.QueryAsync(
            new ManagedResourceQuery(
                GameInstanceId.Legacy,
                ManagedResourceKind.FemaleCharacter,
                null,
                true,
                null,
                0,
                5),
            CancellationToken.None);
        Assert(page.TotalCount > 0 && page.Items.Count is > 0 and <= 5,
            "Resource library provides paged role-card metadata.");
        Assert(page.Items.All(item =>
                item.FullPath.StartsWith(
                    expectedRoot,
                    StringComparison.OrdinalIgnoreCase)),
            "Resource enumeration stays inside the selected kind root.");
    }

    private static async Task TestReversibleOperationAsync()
    {
        IGameInstanceService instances = new NonRunningInstanceService();
        var events = new EventBus();
        var reports = new JsonReportStore();
        var backups = new BackupService(reports, instances);
        var restore = new RestoreService(reports, instances, events);
        var operations = new OperationService(instances, backups, reports, events);
        var safeRoot = Path.Combine(
            ManagerPaths.GetLibraryRoot(GameInstanceId.Legacy),
            "ContractTests",
            Guid.NewGuid().ToString("N"));
        var destinationRoot = Path.Combine(
            ManagerPaths.GetLibraryRoot(GameInstanceId.HF4),
            "ContractTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(safeRoot);
        Directory.CreateDirectory(destinationRoot);
        var source = Path.Combine(safeRoot, "source.txt");
        var destination = Path.Combine(destinationRoot, "copy.txt");
        await File.WriteAllTextAsync(source, "rollback-contract");
        try
        {
            var result = await operations.ExecuteAsync(
                new OperationPlan(
                    "contract-copy",
                    GameInstanceId.HF4,
                    "tests",
                    "Copy contract",
                    RiskLevel.Low,
                    true,
                    false,
                    true,
                    new[]
                    {
                        new OperationStep(
                            "copy",
                            OperationKind.CopyFile,
                            source,
                            destination,
                            "copy test file",
                            DestinationInstance: GameInstanceId.HF4,
                            SourceInstance: GameInstanceId.Legacy)
                    }),
                true,
                CancellationToken.None);
            Assert(File.Exists(destination), "Typed operation copies without overwriting.");
            Assert(
                result.Backups.Single().SourceInstance == GameInstanceId.Legacy &&
                result.Backups.Single().DestinationInstance == GameInstanceId.HF4,
                "Cross-instance source and destination ownership is preserved in the manifest.");
            await restore.RestoreRunAsync(
                GameInstanceId.HF4,
                result.RunId,
                true,
                CancellationToken.None);
            Assert(!File.Exists(destination) && File.Exists(source),
                "Restore removes the unchanged copy and preserves its source.");

            var failedDestination = Path.Combine(
                destinationRoot,
                "rolled-back-copy.txt");
            var missingSource = Path.Combine(safeRoot, "missing.txt");
            var beforeFailureRuns = (await reports.ListRunsAsync(
                    GameInstanceId.HF4,
                    CancellationToken.None))
                .Select(run => run.RunId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var failed = false;
            try
            {
                await operations.ExecuteAsync(
                    new OperationPlan(
                        "contract-partial-failure",
                        GameInstanceId.HF4,
                        "tests",
                        "Partial failure contract",
                        RiskLevel.Low,
                        true,
                        false,
                        true,
                        new[]
                        {
                            new OperationStep(
                                "copy-before-failure",
                                OperationKind.CopyFile,
                                source,
                                failedDestination,
                                "copy before failure",
                                DestinationInstance: GameInstanceId.HF4,
                                SourceInstance: GameInstanceId.Legacy),
                            new OperationStep(
                                "missing-source",
                                OperationKind.CopyFile,
                                missingSource,
                                Path.Combine(destinationRoot, "never-created.txt"),
                                "force a preparation failure",
                                DestinationInstance: GameInstanceId.HF4,
                                SourceInstance: GameInstanceId.Legacy)
                        }),
                    true,
                    CancellationToken.None);
            }
            catch (FileNotFoundException)
            {
                failed = true;
            }

            var failureRun = (await reports.ListRunsAsync(
                    GameInstanceId.HF4,
                    CancellationToken.None))
                .Single(run => !beforeFailureRuns.Contains(run.RunId));
            Assert(
                failed &&
                !File.Exists(failedDestination) &&
                failureRun.Status == "OperationFailedRolledBack",
                "A later step failure rolls back prior mutations and records the truthful state.");
        }
        finally
        {
            if (safeRoot.StartsWith(
                    Path.Combine(
                        ManagerPaths.GetLibraryRoot(GameInstanceId.Legacy),
                        "ContractTests") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(safeRoot))
            {
                Directory.Delete(safeRoot, true);
            }
            if (destinationRoot.StartsWith(
                    Path.Combine(
                        ManagerPaths.GetLibraryRoot(GameInstanceId.HF4),
                        "ContractTests") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(destinationRoot))
            {
                Directory.Delete(destinationRoot, true);
            }
        }
    }

    private static async Task TestBridgeStatusAsync()
    {
        var instances = new GameInstanceService();
        var bridge = new GameBridgeService(instances);
        var status = await bridge.GetInstallationStatusAsync(
            GameInstanceId.Legacy,
            CancellationToken.None);
        Assert(status.IsBuilt && File.Exists(status.SourcePath),
            "Built-in BepInEx bridge artifact is available for controlled installation.");
    }

    private static async Task TestTypedIniOperationAsync()
    {
        IGameInstanceService instances = new NonRunningInstanceService();
        var events = new EventBus();
        var reports = new JsonReportStore();
        var backups = new BackupService(reports, instances);
        var restore = new RestoreService(reports, instances, events);
        var operations = new OperationService(instances, backups, reports, events);
        var safeRoot = Path.Combine(
            ManagerPaths.GetLibraryRoot(GameInstanceId.Legacy),
            "ContractTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(safeRoot);
        var configPath = Path.Combine(safeRoot, "autosave.cfg");
        await File.WriteAllTextAsync(
            configPath,
            "[Config]\r\nAutosave Enabled = false\r\nAutosave Interval = 15\r\n");
        try
        {
            var result = await operations.ExecuteAsync(
                new OperationPlan(
                    "contract-ini",
                    GameInstanceId.Legacy,
                    "tests",
                    "INI contract",
                    RiskLevel.Low,
                    true,
                    false,
                    true,
                    new[]
                    {
                        new OperationStep(
                            "enable-autosave",
                            OperationKind.UpdateIniValue,
                            configPath,
                            null,
                            "enable test autosave",
                            SourceInstance: GameInstanceId.Legacy,
                            IniSection: "Config",
                            IniKey: "Autosave Enabled",
                            IniValue: "true")
                    }),
                true,
                CancellationToken.None);
            Assert(
                (await File.ReadAllTextAsync(configPath))
                .Contains("Autosave Enabled = true", StringComparison.Ordinal),
                "Typed INI operation changes only the declared key.");
            await restore.RestoreRunAsync(
                GameInstanceId.Legacy,
                result.RunId,
                true,
                CancellationToken.None);
            Assert(
                (await File.ReadAllTextAsync(configPath))
                .Contains("Autosave Enabled = false", StringComparison.Ordinal),
                "Typed INI operation restores the original config through its backup.");
        }
        finally
        {
            if (safeRoot.StartsWith(
                    Path.Combine(
                        ManagerPaths.GetLibraryRoot(GameInstanceId.Legacy),
                        "ContractTests") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(safeRoot))
            {
                Directory.Delete(safeRoot, true);
            }
        }
    }

    private static async Task TestStudioRescueStatusAsync()
    {
        var instances = new GameInstanceService();
        var bridge = new GameBridgeService(instances);
        var rescue = new StudioRescueService(instances, bridge);
        var status = await rescue.InspectAsync(
            GameInstanceId.Legacy,
            CancellationToken.None);
        Assert(
            status.Autosave.ConfigFound &&
            !string.IsNullOrWhiteSpace(status.Autosave.Summary),
            "Studio rescue detects the real Legacy Autosave configuration.");
        var plan = rescue.BuildEnableAutosavePlan(GameInstanceId.Legacy);
        Assert(
            plan.Steps.Count == 1 &&
            plan.Steps[0].Kind == OperationKind.UpdateIniValue &&
            plan.SupportsRollback,
            "Studio rescue exposes Autosave repair as a reversible typed plan.");
    }

    private static async Task TestStudioRescueAcknowledgeAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManager-ack-test-" + Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "game");
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "config"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "plugins"));
        try
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, gameRoot);
            var instances = new GameInstanceService(
                Path.Combine(temporaryRoot, "instances-v1.json"));
            var bridge = new GameBridgeService(instances);
            var rescue = new StudioRescueService(instances, bridge);
            var rescueRoot = ManagerPaths.GetRescueRoot(GameInstanceId.Legacy);
            Directory.CreateDirectory(rescueRoot);
            var sessionPath = Path.Combine(rescueRoot, "session.json");
            await File.WriteAllTextAsync(
                sessionPath,
                """
                {"schemaVersion":1,"sessionId":"ack-test-session","completed":false,"status":"Observing"}
                """);
            File.SetLastWriteTimeUtc(
                sessionPath,
                DateTime.UtcNow.AddMinutes(-10));

            var before = await rescue.InspectAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            Assert(
                before.HasUncleanSession,
                "Unclean session is detected before acknowledgement.");

            var acknowledged = await rescue.AcknowledgeIncidentAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            Assert(
                acknowledged,
                "Acknowledgement marker is written.");

            var after = await rescue.InspectAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            Assert(
                !after.HasUncleanSession && after.IncidentAcknowledged,
                "Acknowledgement clears the unclean session alert.");

            await File.WriteAllTextAsync(
                sessionPath,
                """
                {"schemaVersion":1,"sessionId":"ack-test-stale","completed":false,"status":"Observing"}
                """);
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            File.SetLastWriteTimeUtc(
                sessionPath,
                DateTime.UtcNow - uptime - TimeSpan.FromMinutes(1));
            var stale = await rescue.InspectAsync(
                GameInstanceId.Legacy,
                CancellationToken.None);
            Assert(
                !stale.HasUncleanSession,
                "Sessions from before the last system boot are treated as stale.");
        }
        finally
        {
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacy);
            if (Directory.Exists(temporaryRoot) &&
                temporaryRoot.StartsWith(
                    Path.GetTempPath(),
                    StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestUnexpectedStudioExitEvidenceAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManager-native-exit-test-" + Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "game");
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "config"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "plugins"));
        try
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, gameRoot);
            var instances = new GameInstanceService(
                Path.Combine(temporaryRoot, "instances-v1.json"));
            var bridge = new GameBridgeService(instances);
            var rescue = new StudioRescueService(instances, bridge);
            var rescueRoot = ManagerPaths.GetRescueRoot(GameInstanceId.Legacy);
            Directory.CreateDirectory(rescueRoot);
            const int processId = 2147483000;
            await File.WriteAllTextAsync(
                Path.Combine(rescueRoot, "session.json"),
                $$"""
                  {
                    "schemaVersion": 2,
                    "sessionId": "native-exit-test",
                    "processId": {{processId}},
                    "completed": false,
                    "status": "Observing",
                    "activeOperation": "Studio.Studio.LoadScene",
                    "activeSubject": "X:\\Fixture\\scene.png",
                    "lastSceneSubject": "X:\\Fixture\\scene.png",
                    "operationObjectCount": 1234,
                    "operationLastProgressAt": "2026-07-28T13:33:00+08:00"
                  }
                  """);
            var process = new RuntimeProcessSnapshot(
                processId,
                "CharaStudio",
                "Studio",
                DateTimeOffset.Now.AddSeconds(-40),
                TimeSpan.FromSeconds(40),
                0,
                4_000_000_000,
                5_000_000_000,
                8_000_000_000,
                200,
                900,
                false,
                true);
            var runtimeSnapshot = new RuntimeSnapshot(
                1,
                GameInstanceId.Legacy,
                DateTimeOffset.Now,
                process,
                new SystemMemorySnapshot(32_000_000_000, 8_000_000_000, 75),
                new SceneObservation(
                    @"X:\Fixture\scene.png",
                    DateTimeOffset.Now,
                    "High",
                    "Loading",
                    null,
                    DateTimeOffset.Now),
                new ReShadeObservation(
                    true,
                    null,
                    null,
                    "Test",
                    0,
                    Array.Empty<string>(),
                    false),
                new RenderHealthSnapshot(0, 0, 0, 0, "Test"));
            var incident = await rescue.CaptureUnexpectedProcessExitAsync(
                GameInstanceId.Legacy,
                runtimeSnapshot,
                null,
                CancellationToken.None);
            Assert(incident is not null &&
                   File.Exists(incident) &&
                   (await File.ReadAllTextAsync(incident)).Contains(
                       "\"operationObjectCount\": 1234",
                       StringComparison.Ordinal),
                "Studio rescue immediately records an unclean process exit with load progress evidence.");
            var incidentAi = new CodexStudioIncidentAnalysisService(
                instances,
                new EventBus(),
                new AiBackendOptionsProvider());
            var preview = incidentAi.BuildPreview(
                GameInstanceId.Legacy,
                incident!);
            Assert(
                preview.IncidentKind == "UncleanStudioExit" &&
                preview.EvidenceItemCount > 0 &&
                !preview.RedactedEvidence.Contains(
                    @"X:\Fixture\scene.png",
                    StringComparison.OrdinalIgnoreCase),
                "Studio incident AI preview uses structured, path-redacted local evidence.");
            var outsideIncident = Path.Combine(
                temporaryRoot,
                "outside-incident.json");
            await File.WriteAllTextAsync(outsideIncident, "{}");
            AssertThrows<InvalidOperationException>(
                () => incidentAi.BuildPreview(
                    GameInstanceId.Legacy,
                    outsideIncident),
                "Studio incident AI rejects evidence outside the controlled incident directory.");
            var duplicate = await rescue.CaptureUnexpectedProcessExitAsync(
                GameInstanceId.Legacy,
                runtimeSnapshot,
                null,
                CancellationToken.None);
            Assert(duplicate is null,
                "Studio rescue de-duplicates native exit evidence by process id.");
            var pendingDuplicate = await rescue.CapturePendingSessionEvidenceAsync(
                GameInstanceId.Legacy,
                null,
                CancellationToken.None);
            Assert(pendingDuplicate is null,
                "Studio rescue startup import does not duplicate an incident captured live.");
            await File.WriteAllTextAsync(
                Path.Combine(rescueRoot, "session.json"),
                """
                  {
                    "schemaVersion": 2,
                    "sessionId": "offline-native-exit-test",
                    "processId": 2147483001,
                    "completed": false,
                    "status": "Observing",
                    "activeOperation": "Studio.Studio.ImportScene",
                    "activeSubject": "X:\\Fixture\\offline-scene.png",
                    "operationObjectCount": 4321
                  }
                  """);
            var pendingIncident = await rescue.CapturePendingSessionEvidenceAsync(
                GameInstanceId.Legacy,
                null,
                CancellationToken.None);
            Assert(pendingIncident is not null &&
                   File.Exists(pendingIncident) &&
                   (await File.ReadAllTextAsync(pendingIncident)).Contains(
                       "\"operationObjectCount\": 4321",
                       StringComparison.Ordinal),
                "Studio rescue imports an unclean session captured while the manager was offline.");
            await File.WriteAllTextAsync(
                Path.Combine(rescueRoot, "session.json"),
                """
                  {
                    "schemaVersion": 1,
                    "sessionId": "offline-session-without-pid",
                    "completed": false,
                    "status": "Protected"
                  }
                  """);
            var noPidIncident = await rescue.CapturePendingSessionEvidenceAsync(
                GameInstanceId.Legacy,
                null,
                CancellationToken.None);
            var noPidDuplicate = await rescue.CapturePendingSessionEvidenceAsync(
                GameInstanceId.Legacy,
                null,
                CancellationToken.None);
            Assert(noPidIncident is not null && noPidDuplicate is null,
                "Studio rescue de-duplicates legacy unclean sessions that have no process id.");
        }
        finally
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, originalLegacy);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestIntentionalShutdownMarkerAsync()
    {
        var originalLegacy = ManagerPaths.GetInstanceRoot(GameInstanceId.Legacy);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManager-force-close-test-" + Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "game");
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "config"));
        Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "plugins"));
        try
        {
            ManagerPaths.ConfigureInstanceRoot(GameInstanceId.Legacy, gameRoot);
            var instances = new GameInstanceService(
                Path.Combine(temporaryRoot, "instances-v1.json"));
            var bridge = new GameBridgeService(instances);
            var rescue = new StudioRescueService(instances, bridge);
            var rescueRoot = ManagerPaths.GetRescueRoot(GameInstanceId.Legacy);
            Directory.CreateDirectory(rescueRoot);
            const int processId = 2147483005;
            var sessionPath = Path.Combine(rescueRoot, "session.json");
            await File.WriteAllTextAsync(
                sessionPath,
                $$"""
                  {
                    "schemaVersion": 2,
                    "sessionId": "force-close-session",
                    "processId": {{processId}},
                    "completed": false,
                    "status": "Observing",
                    "activeOperation": "Studio.Studio.LoadScene",
                    "activeSubject": "X:\\Fixture\\scene.png",
                    "operationObjectCount": 88
                  }
                  """);

            await rescue.MarkIntentionalShutdownAsync(
                    GameInstanceId.Legacy,
                    processId,
                    CancellationToken.None)
                .ConfigureAwait(false);
            var markedSession = await File.ReadAllTextAsync(sessionPath);
            Assert(
                markedSession.Contains(
                    "\"completed\": true",
                    StringComparison.Ordinal) &&
                markedSession.Contains(
                    "IntentionalForceClose",
                    StringComparison.Ordinal),
                "Force close marks the session as an intentional shutdown.");

            var pending = await rescue.CapturePendingSessionEvidenceAsync(
                    GameInstanceId.Legacy,
                    null,
                    CancellationToken.None)
                .ConfigureAwait(false);
            Assert(pending is null,
                "Force-closed sessions do not produce unclean-exit incidents.");
        }
        finally
        {
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacy);
            if (Directory.Exists(temporaryRoot) &&
                temporaryRoot.StartsWith(
                    Path.GetTempPath(),
                    StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestRunAnalysisAsync()
    {
        var originalProfileRoot = ManagerPaths.ProfileRoot;
        var originalLegacyRoot = ManagerPaths.GetInstanceRoot(
            GameInstanceId.Legacy);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerRunAnalysisTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "game");
        var configPath = Path.Combine(temporaryRoot, "instances-v1.json");
        try
        {
            ManagerPaths.ConfigureProfileRoot(temporaryRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                gameRoot);
            Directory.CreateDirectory(Path.Combine(gameRoot, "mods"));
            var corruptMod = Path.Combine(
                gameRoot,
                "mods",
                "corrupt-test.zipmod");
            await File.WriteAllTextAsync(
                corruptMod,
                "corrupt test archive");
            var instances = new GameInstanceService(configPath);
            var reports = new JsonReportStore();
            var events = new EventBus();
            const string runId = "contract-run-001";
            var runDirectory = reports.GetRunDirectory(
                GameInstanceId.Legacy,
                runId);
            Directory.CreateDirectory(runDirectory);
            await reports.SaveRunAsync(
                new RunRecord(
                    ManagerApi.ReportSchemaVersion,
                    runId,
                    GameInstanceId.Legacy,
                    GameApplication.Studio,
                    DateTimeOffset.Parse("2026-07-31T10:00:00+08:00"),
                    DateTimeOffset.Parse("2026-07-31T10:05:00+08:00"),
                    "Completed",
                    0,
                    1,
                    0,
                    Path.Combine(runDirectory, "report.json")),
                CancellationToken.None);
            var jsonSafeGameRoot = gameRoot.Replace(
                "\\",
                "\\\\",
                StringComparison.Ordinal);
            await File.WriteAllTextAsync(
                Path.Combine(runDirectory, "report.json"),
                $$"""
                  {
                    "schemaVersion": 1,
                    "runId": "{{runId}}",
                    "instance": "legacy",
                    "application": "Studio",
                    "mode": "Postflight",
                    "status": "Completed",
                    "gameRoot": "{{jsonSafeGameRoot}}",
                    "criticalCount": 0,
                    "warningCount": 1,
                    "appliedCount": 0,
                    "findings": [
                      {
                        "id": "reflection-scan-warning",
                        "ruleId": "known.reflection-scan",
                        "severity": "Info",
                        "category": "Compatibility",
                        "title": "运行时反射扫描兼容噪声",
                        "count": 4,
                        "evidence": "ReflectionTypeLoadException",
                        "actionId": null,
                        "risk": "None",
                        "canApply": false
                      },
                      {
                        "id": "corrupt-zipmods",
                        "ruleId": "sideloader.corrupt-archive",
                        "severity": "Warning",
                        "category": "Mods",
                        "title": "MOD 压缩包无法读取",
                        "count": 1,
                        "evidence": "{{jsonSafeGameRoot}}\\mods\\corrupt-test.zipmod",
                        "actionId": "quarantine-corrupt-zipmods",
                        "risk": "High",
                        "canApply": true,
                        "actionData": {
                          "type": "MoveManyToQuarantine",
                          "paths": [
                            "{{jsonSafeGameRoot}}\\mods\\corrupt-test.zipmod"
                          ],
                          "category": "corrupt_zipmods"
                        }
                      }
                    ],
                    "actions": []
                  }
                  """);
            var runAi = new CodexRunAnalysisService(
                reports,
                instances,
                events,
                new AiBackendOptionsProvider());
            var local = await runAi.AnalyzeLocallyAsync(
                GameInstanceId.Legacy,
                runId,
                CancellationToken.None);
            Assert(
                local.Status == "Completed" &&
                local.CriticalCount == 0 &&
                local.WarningCount == 1 &&
                local.InfoCount == 1 &&
                local.Groups.Count == 2 &&
                local.ActionDrafts.Count == 1,
                "Run analysis merges local rules by rule id and preserves severity counts.");
            Assert(
                local.Groups.Any(group =>
                    group.RuleId.Equals(
                        "sideloader.corrupt-archive",
                        StringComparison.OrdinalIgnoreCase) &&
                    group.Count == 1),
                "Run analysis groups the actionable MOD finding under its stable rule.");
            var draft = local.ActionDrafts.Single();
            Assert(
                draft.DraftId == "quarantine-corrupt-zipmods" &&
                draft.Steps.Count == 1 &&
                draft.Steps[0].Kind == OperationKind.MoveToQuarantine &&
                draft.Steps[0].SourcePath.Equals(
                    corruptMod,
                    StringComparison.OrdinalIgnoreCase) &&
                draft.Steps[0].DestinationPath!.StartsWith(
                    ManagerPaths.GetQuarantineRoot(GameInstanceId.Legacy),
                    StringComparison.OrdinalIgnoreCase),
                "Actionable report data becomes an instance-validated quarantine draft.");

            var preview = await runAi.BuildPreviewAsync(
                GameInstanceId.Legacy,
                runId,
                CancellationToken.None);
            Assert(
                preview.EvidenceItemCount >= 4 &&
                preview.RelevantFindingCount >= 5 &&
                preview.RedactedEvidence.Contains(
                    runId,
                    StringComparison.Ordinal) &&
                !preview.RedactedEvidence.Contains(
                    gameRoot,
                    StringComparison.OrdinalIgnoreCase) &&
                !preview.RedactedEvidence.Contains(
                    "corrupt-test.zipmod",
                    StringComparison.OrdinalIgnoreCase),
                "Run analysis preview redacts absolute paths and keeps structured evidence counts.");

            var plan = runAi.BuildPlan(
                GameInstanceId.Legacy,
                runId,
                draft);
            Assert(
                plan.RequiresConfirmation &&
                plan.RequiresGameStopped &&
                plan.SupportsRollback &&
                plan.Steps.Count == 1 &&
                plan.Steps[0].Kind == OperationKind.MoveToQuarantine,
                "Run analysis maps validated local actions into a reversible manager plan.");
            var backups = new BackupService(reports, instances);
            var operations = new OperationService(
                instances,
                backups,
                reports,
                events);
            var restore = new RestoreService(reports, instances, events);
            var result = await operations.ExecuteAsync(
                plan,
                confirmed: true,
                CancellationToken.None);
            Assert(
                !File.Exists(corruptMod) &&
                result.Backups.Count == 1 &&
                File.Exists(result.Backups[0].DestinationPath),
                "Run analysis plan executes into the instance quarantine directory.");
            await restore.RestoreRunAsync(
                GameInstanceId.Legacy,
                result.RunId,
                confirmed: true,
                CancellationToken.None);
            Assert(
                File.Exists(corruptMod),
                "Run analysis plan restores the quarantined file without overwriting.");

            var missingRejected = false;
            try
            {
                await runAi.BuildPreviewAsync(
                    GameInstanceId.Legacy,
                    "missing-run",
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                missingRejected = true;
            }

            Assert(missingRejected,
                "Run analysis rejects runs that do not exist in the controlled AutoRepair root.");
            var traversalRejected = false;
            try
            {
                await runAi.BuildPreviewAsync(
                    GameInstanceId.Legacy,
                    "..\\escape",
                    CancellationToken.None);
            }
            catch (ArgumentException)
            {
                traversalRejected = true;
            }

            Assert(traversalRejected,
                "Run analysis rejects run ids that escape the AutoRepair directory.");
        }
        finally
        {
            ManagerPaths.ConfigureProfileRoot(originalProfileRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacyRoot);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestResourceDependencySelectionAsync()
    {
        var originalProfileRoot = ManagerPaths.ProfileRoot;
        var originalLegacyRoot = ManagerPaths.GetInstanceRoot(
            GameInstanceId.Legacy);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerResourceDependencyTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "game");
        var configPath = Path.Combine(temporaryRoot, "instances-v1.json");
        try
        {
            ManagerPaths.ConfigureProfileRoot(temporaryRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                gameRoot);
            Directory.CreateDirectory(Path.Combine(gameRoot, "mods"));
            var zipmodPath = Path.Combine(
                gameRoot,
                "mods",
                "test-item-a.zipmod");
            using (var archive = ZipFile.Open(zipmodPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("manifest.xml");
                await using var writer = new StreamWriter(
                    entry.Open(),
                    new UTF8Encoding(false));
                await writer.WriteAsync(
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
                    "<manifest>\r\n" +
                    "<guid>com.test.item_a</guid>\r\n" +
                    "<name>Test Item A</name>\r\n" +
                    "<version>1.0.0</version>\r\n" +
                    "</manifest>");
            }
            var familyZipmodPath = Path.Combine(
                gameRoot,
                "mods",
                "test-ump45.zipmod");
            using (var archive = ZipFile.Open(
                       familyZipmodPath,
                       ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("manifest.xml");
                await using var writer = new StreamWriter(
                    entry.Open(),
                    new UTF8Encoding(false));
                await writer.WriteAsync(
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
                    "<manifest>\r\n" +
                    "<guid>com.test.ump45</guid>\r\n" +
                    "<name>UMP45 Outfit</name>\r\n" +
                    "<version>1.0.0</version>\r\n" +
                    "</manifest>");
            }

            var instances = new GameInstanceService(configPath);
            var events = new EventBus();
            var modIndex = new ModIndexService(instances, events);
            var externalRoot = Path.Combine(temporaryRoot, "external");
            Directory.CreateDirectory(externalRoot);
            var externalScene = Path.Combine(
                externalRoot,
                "external-scene.png");
            await File.WriteAllBytesAsync(
                externalScene,
                BuildPngWithText("scene data com.test.item_a end"));
            var sceneAnalysis = await modIndex.AnalyzeSceneAsync(
                GameInstanceId.Legacy,
                externalScene,
                CancellationToken.None);
            Assert(
                sceneAnalysis.Dependencies.Any(dependency =>
                    dependency.Guid.Equals(
                        "com.test.item_a",
                        StringComparison.OrdinalIgnoreCase) &&
                    dependency.State == DependencyState.Installed),
                "Scene analysis accepts an externally selected scene file and resolves installed dependencies.");

            var externalCard = Path.Combine(
                externalRoot,
                "external-card.png");
            var cardText =
                "RendererName?com.test.item_a?Property?X?" +
                "RendererName?UMP45_body2?Property?W?" +
                "MaterialName?com.test.missing_item?Property?Y?" +
                "com.test.missing_plugin??" +
                "MaterialName?cf_m_body?Property?Z?";
            await File.WriteAllBytesAsync(
                externalCard,
                BuildPngWithText(cardText));
            var cardAnalysis = await modIndex.AnalyzeCharacterCardAsync(
                GameInstanceId.Legacy,
                ManagedResourceKind.FemaleCharacter,
                externalCard,
                CancellationToken.None);
            Assert(
                cardAnalysis.ExtractedTokens.Contains(
                    "com.test.item_a",
                    StringComparer.OrdinalIgnoreCase) &&
                cardAnalysis.ExtractedTokens.Contains(
                    "com.test.missing_item",
                    StringComparer.OrdinalIgnoreCase) &&
                cardAnalysis.ExtractedTokens.Contains(
                    "com.test.missing_plugin",
                    StringComparer.OrdinalIgnoreCase) &&
                cardAnalysis.ExtractedTokens.Contains(
                    "UMP45_body2",
                    StringComparer.OrdinalIgnoreCase),
                "Card analysis extracts RendererName/MaterialName items and dotted plugin identifiers.");
            var cardByGuid = cardAnalysis.Dependencies.ToDictionary(
                dependency => dependency.Guid,
                StringComparer.OrdinalIgnoreCase);
            Assert(
                cardByGuid["com.test.item_a"].State ==
                DependencyState.Installed &&
                cardByGuid["com.test.missing_item"].State ==
                DependencyState.Missing &&
                cardByGuid["com.test.missing_plugin"].State ==
                DependencyState.Missing &&
                cardByGuid["UMP45_body2"].State ==
                DependencyState.Installed,
                "Card analysis resolves installed and missing dependencies.");
            Assert(
                cardByGuid["UMP45_body2"].Evidence.Contains(
                    "UMP45",
                    StringComparison.OrdinalIgnoreCase),
                "Card analysis matches item renderer names to installed MOD packages by family word.");
            Assert(
                cardByGuid.TryGetValue("cf_m_body", out var baseDependency) &&
                baseDependency.IsLikelyBaseGame &&
                baseDependency.State == DependencyState.Missing,
                "Card analysis flags base-game-looking identifiers for optional filtering.");

            var nonPngRejected = false;
            try
            {
                await modIndex.AnalyzeCharacterCardAsync(
                    GameInstanceId.Legacy,
                    ManagedResourceKind.FemaleCharacter,
                    Path.Combine(externalRoot, "not-a-card.txt"),
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                nonPngRejected = true;
            }

            Assert(nonPngRejected,
                "Card analysis rejects non-PNG inputs.");
            var missingCardRejected = false;
            try
            {
                await modIndex.AnalyzeCharacterCardAsync(
                    GameInstanceId.Legacy,
                    ManagedResourceKind.FemaleCharacter,
                    Path.Combine(externalRoot, "missing.png"),
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                missingCardRejected = true;
            }

            Assert(missingCardRejected,
                "Card analysis rejects missing card files.");
            var missingSceneRejected = false;
            try
            {
                await modIndex.AnalyzeSceneAsync(
                    GameInstanceId.Legacy,
                    Path.Combine(externalRoot, "missing-scene.png"),
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                missingSceneRejected = true;
            }

            Assert(missingSceneRejected,
                "Scene analysis rejects missing scene files.");
        }
        finally
        {
            ManagerPaths.ConfigureProfileRoot(originalProfileRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacyRoot);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static byte[] BuildPngWithText(string tailText)
    {
        var bytes = new List<byte>();
        bytes.AddRange(
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        bytes.AddRange(new byte[] { 0, 0, 0, 13 });
        bytes.AddRange(Encoding.ASCII.GetBytes("IHDR"));
        bytes.AddRange(new byte[13]);
        bytes.AddRange(new byte[4]);
        bytes.AddRange(new byte[] { 0, 0, 0, 0 });
        bytes.AddRange(Encoding.ASCII.GetBytes("IEND"));
        bytes.AddRange(new byte[4]);
        bytes.AddRange(Encoding.ASCII.GetBytes(tailText));
        return bytes.ToArray();
    }

    private static async Task TestInstanceDataToolsAsync()
    {
        var originalProfileRoot = ManagerPaths.ProfileRoot;
        var originalLegacyRoot = ManagerPaths.GetInstanceRoot(
            GameInstanceId.Legacy);
        var originalHf4Root = ManagerPaths.GetInstanceRoot(
            GameInstanceId.HF4);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerDataToolsTests",
            Guid.NewGuid().ToString("N"));
        var sourceRoot = Path.Combine(temporaryRoot, "source");
        var targetRoot = Path.Combine(temporaryRoot, "target");
        var configPath = Path.Combine(temporaryRoot, "instances-v1.json");
        var builtInLinkDirectories = new[]
        {
            "chara",
            "coordinate",
            @"studio\scene",
            @"studio\pose"
        };
        try
        {
            ManagerPaths.ConfigureProfileRoot(temporaryRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                sourceRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.HF4,
                targetRoot);

            var sourcePlaylist = Path.Combine(
                sourceRoot,
                "UserData",
                "MaterialEditor",
                "20.txt");
            var targetPlaylist = Path.Combine(
                targetRoot,
                "UserData",
                "MaterialEditor",
                "20.txt");
            var sourceIni = Path.Combine(
                sourceRoot,
                "BepInEx",
                "plugins",
                "Console",
                "Lib",
                "mmddirector.ini");
            var targetIni = Path.Combine(
                targetRoot,
                "BepInEx",
                "plugins",
                "Console",
                "Lib",
                "mmddirector.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePlaylist)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPlaylist)!);
            Directory.CreateDirectory(Path.GetDirectoryName(sourceIni)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetIni)!);
            await File.WriteAllTextAsync(
                sourcePlaylist,
                "[Dance A]\r\nname=A\r\n[Dance B]\r\nname=B\r\n");
            await File.WriteAllTextAsync(targetPlaylist, "old playlist");
            await File.WriteAllTextAsync(
                sourceIni,
                $"[Playlist]\r\nDefaultList={sourcePlaylist}\r\n");
            await File.WriteAllTextAsync(
                targetIni,
                "[Playlist]\r\nDefaultList=old.txt\r\n");

            var sourceStiletto = Path.Combine(
                sourceRoot,
                "BepInEx",
                "config",
                "Stiletto");
            var targetStiletto = Path.Combine(
                targetRoot,
                "BepInEx",
                "config",
                "Stiletto");
            Directory.CreateDirectory(sourceStiletto);
            Directory.CreateDirectory(targetStiletto);
            await File.WriteAllTextAsync(
                Path.Combine(sourceStiletto, "_flags.txt"),
                "source flags");
            await File.WriteAllTextAsync(
                Path.Combine(targetStiletto, "_flags.txt"),
                "target flags");
            await File.WriteAllTextAsync(
                Path.Combine(sourceStiletto, "shoe.txt"),
                "source shoe");
            await File.WriteAllTextAsync(
                Path.Combine(targetStiletto, "shoe.txt"),
                "target shoe");

            var sourceOverlays = Path.Combine(
                sourceRoot,
                "UserData",
                "Overlays");
            var targetOverlays = Path.Combine(
                targetRoot,
                "UserData",
                "Overlays");
            Directory.CreateDirectory(sourceOverlays);
            Directory.CreateDirectory(targetOverlays);
            await File.WriteAllTextAsync(
                Path.Combine(sourceOverlays, "shared.png"),
                "shared overlay");
            await File.WriteAllTextAsync(
                Path.Combine(targetOverlays, "original.png"),
                "original overlay");

            var shaderRoot = Path.Combine(
                targetRoot,
                "reshade-shaders",
                "Shaders");
            var oldShader = Path.Combine(shaderRoot, "Old", "Duplicate.fx");
            var newShader = Path.Combine(shaderRoot, "New", "Duplicate.fx");
            Directory.CreateDirectory(Path.GetDirectoryName(oldShader)!);
            Directory.CreateDirectory(Path.GetDirectoryName(newShader)!);
            await File.WriteAllTextAsync(oldShader, "old shader");
            await File.WriteAllTextAsync(newShader, "new shader");
            File.SetLastWriteTimeUtc(oldShader, new DateTime(2025, 1, 1));
            File.SetLastWriteTimeUtc(newShader, new DateTime(2026, 1, 1));

            var instances = new GameInstanceService(configPath);
            var events = new EventBus();
            var reports = new JsonReportStore();
            var backups = new BackupService(reports, instances);
            var restore = new RestoreService(reports, instances, events);
            var operations = new OperationService(
                instances,
                backups,
                reports,
                events);
            var service = new InstanceDataToolsService(instances);

            var mmd = await service.InspectMmdPlaylistAsync(
                GameInstanceId.Legacy,
                GameInstanceId.HF4,
                CancellationToken.None);
            Assert(
                mmd.DanceCount == 2 &&
                mmd.SourcePlaylistExists &&
                mmd.DestinationPlaylistExists,
                "Data tools inspect MMD playlists without using live game data.");
            var mmdResult = await operations.ExecuteAsync(
                service.BuildMmdPlaylistPlan(
                    GameInstanceId.Legacy,
                    GameInstanceId.HF4,
                    mmd),
                true,
                CancellationToken.None);
            Assert(
                await File.ReadAllTextAsync(targetPlaylist) ==
                await File.ReadAllTextAsync(sourcePlaylist) &&
                (await File.ReadAllTextAsync(targetIni)).Contains(
                    targetPlaylist,
                    StringComparison.OrdinalIgnoreCase),
                "MMD migration applies through the typed operation journal.");
            await restore.RestoreRunAsync(
                GameInstanceId.HF4,
                mmdResult.RunId,
                true,
                CancellationToken.None);
            Assert(
                await File.ReadAllTextAsync(targetPlaylist) == "old playlist",
                "MMD migration rollback restores the original playlist.");

            var stiletto = await service.InspectStilettoAsync(
                GameInstanceId.Legacy,
                GameInstanceId.HF4,
                CancellationToken.None);
            Assert(
                !stiletto.FlagsIdentical &&
                stiletto.FilesToReplace.Count == 2,
                "Data tools detect changed Stiletto files deterministically.");
            var stilettoResult = await operations.ExecuteAsync(
                service.BuildStilettoSyncPlan(
                    GameInstanceId.Legacy,
                    GameInstanceId.HF4,
                    stiletto),
                true,
                CancellationToken.None);
            Assert(
                await File.ReadAllTextAsync(
                    Path.Combine(targetStiletto, "shoe.txt")) == "source shoe",
                "Stiletto synchronization replaces files through the typed operation journal.");
            await restore.RestoreRunAsync(
                GameInstanceId.HF4,
                stilettoResult.RunId,
                true,
                CancellationToken.None);
            Assert(
                await File.ReadAllTextAsync(
                    Path.Combine(targetStiletto, "shoe.txt")) == "target shoe",
                "Stiletto synchronization rollback restores the destination version.");

            var link = await service.InspectUserDataLinkAsync(
                GameInstanceId.HF4,
                GameInstanceId.Legacy,
                "Overlays",
                CancellationToken.None);
            var linkResult = await operations.ExecuteAsync(
                service.BuildUserDataLinkPlan(
                    GameInstanceId.HF4,
                    GameInstanceId.Legacy,
                    link),
                true,
                CancellationToken.None);
            Assert(
                (new DirectoryInfo(targetOverlays).Attributes &
                 FileAttributes.ReparsePoint) != 0 &&
                File.Exists(Path.Combine(targetOverlays, "shared.png")),
                "UserData linking is a reversible typed junction operation.");
            await restore.RestoreRunAsync(
                GameInstanceId.HF4,
                linkResult.RunId,
                true,
                CancellationToken.None);
            Assert(
                File.Exists(Path.Combine(targetOverlays, "original.png")) &&
                (new DirectoryInfo(targetOverlays).Attributes &
                 FileAttributes.ReparsePoint) == 0,
                "UserData link rollback restores the original physical directory.");

            var dedupe = await service.InspectReShadeDedupeAsync(
                GameInstanceId.HF4,
                CancellationToken.None);
            Assert(
                dedupe.DuplicateGroups == 1 &&
                dedupe.Groups.Single().Kept.RelativePath.EndsWith(
                    @"New\Duplicate.fx",
                    StringComparison.OrdinalIgnoreCase),
                "ReShade dedupe keeps the newest differing effect in a hermetic test.");
            var dedupeResult = await operations.ExecuteAsync(
                service.BuildReShadeDedupePlan(
                    GameInstanceId.HF4,
                    dedupe),
                true,
                CancellationToken.None);
            Assert(
                !File.Exists(oldShader) && File.Exists(newShader),
                "ReShade dedupe quarantines only the selected older duplicate.");
            await restore.RestoreRunAsync(
                GameInstanceId.HF4,
                dedupeResult.RunId,
                true,
                CancellationToken.None);
            Assert(
                File.Exists(oldShader) && File.Exists(newShader),
                "ReShade dedupe rollback restores the quarantined effect.");
        }
        finally
        {
            ManagerPaths.ConfigureProfileRoot(originalProfileRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacyRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.HF4,
                originalHf4Root);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static async Task TestInstanceLinkServiceAsync()
    {
        var builtInLinkDirectories = new[]
        {
            "chara",
            "coordinate",
            @"studio\scene",
            @"studio\pose"
        };
        var originalProfileRoot = ManagerPaths.ProfileRoot;
        var originalLegacyRoot = ManagerPaths.GetInstanceRoot(
            GameInstanceId.Legacy);
        var originalHf4Root = ManagerPaths.GetInstanceRoot(
            GameInstanceId.HF4);
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerInstanceLinkTests",
            Guid.NewGuid().ToString("N"));
        var sharedRoot = Path.Combine(temporaryRoot, "shared");
        var targetRoot = Path.Combine(temporaryRoot, "target");
        var configPath = Path.Combine(temporaryRoot, "instances-v1.json");
        try
        {
            ManagerPaths.ConfigureProfileRoot(temporaryRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                sharedRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.HF4,
                targetRoot);
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "chara",
                "female"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    sharedRoot,
                    "UserData",
                    "chara",
                    "female",
                    "shared-f.png"),
                "shared female");
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "chara",
                "male"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    sharedRoot,
                    "UserData",
                    "chara",
                    "male",
                    "shared-m.png"),
                "shared male");
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "coordinate"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    sharedRoot,
                    "UserData",
                    "coordinate",
                    "shared.crd"),
                "shared coordinate");
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "studio",
                "scene"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    sharedRoot,
                    "UserData",
                    "studio",
                    "scene",
                    "shared-scene.png"),
                "shared scene");
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "studio",
                "pose"));
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "Overlays"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    sharedRoot,
                    "UserData",
                    "Overlays",
                    "shared-overlay.png"),
                "shared overlay");
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "MaterialEditor"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    sharedRoot,
                    "UserData",
                    "MaterialEditor",
                    "shared-material.dat"),
                "shared material");
            Directory.CreateDirectory(Path.Combine(
                sharedRoot,
                "UserData",
                "CustomExtra"));

            Directory.CreateDirectory(Path.Combine(
                targetRoot,
                "UserData",
                "chara",
                "female"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    targetRoot,
                    "UserData",
                    "chara",
                    "female",
                    "target-f.png"),
                "target female");
            Directory.CreateDirectory(Path.Combine(
                targetRoot,
                "UserData",
                "coordinate"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    targetRoot,
                    "UserData",
                    "coordinate",
                    "target.crd"),
                "target coordinate");
            Directory.CreateDirectory(Path.Combine(
                targetRoot,
                "UserData",
                "studio",
                "scene"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    targetRoot,
                    "UserData",
                    "studio",
                    "scene",
                    "target-scene.png"),
                "target scene");
            Directory.CreateDirectory(Path.Combine(
                targetRoot,
                "UserData",
                "studio",
                "pose"));
            Directory.CreateDirectory(Path.Combine(
                targetRoot,
                "UserData",
                "MaterialEditor"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    targetRoot,
                    "UserData",
                    "MaterialEditor",
                    "target-material.dat"),
                "target material");
            Directory.CreateDirectory(Path.Combine(
                targetRoot,
                "UserData",
                "CustomExtra"));
            await File.WriteAllTextAsync(
                Path.Combine(
                    targetRoot,
                    "UserData",
                    "CustomExtra",
                    "target-extra.dat"),
                "target extra");

            var instances = new GameInstanceService(configPath);
            var events = new EventBus();
            var reports = new JsonReportStore();
            var backups = new BackupService(reports, instances);
            var restore = new RestoreService(reports, instances, events);
            var operations = new OperationService(
                instances,
                backups,
                reports,
                events);
            var links = new InstanceLinkService(
                instances,
                operations,
                restore);
            var externalLinkPlan = new OperationPlan(
                "existing-overlay-link",
                GameInstanceId.HF4,
                "test-existing-link",
                "Create a pre-existing external-style UserData link",
                RiskLevel.High,
                true,
                true,
                true,
                new[]
                {
                    new OperationStep(
                        "existing-overlay-link",
                        OperationKind.CreateJunction,
                        Path.Combine(targetRoot, "UserData", "Overlays"),
                        Path.Combine(sharedRoot, "UserData", "Overlays"),
                        "Create pre-existing overlay junction",
                        AllowUserData: true,
                        DestinationInstance: GameInstanceId.Legacy,
                        SourceInstance: GameInstanceId.HF4)
                });
            await operations.ExecuteAsync(
                externalLinkPlan,
                true,
                CancellationToken.None);
            var before = await links.InspectAsync(
                GameInstanceId.HF4,
                null,
                CancellationToken.None);
            Assert(
                before.LinkedCount == 1 &&
                before.Links.Single(link => link.Name == "Overlays") is
                {
                    IsLinked: true,
                    IsDiscovered: true,
                    TargetExists: true
                } existingOverlay &&
                existingOverlay.TargetPath!.StartsWith(
                    sharedRoot,
                    StringComparison.OrdinalIgnoreCase) &&
                before.Links
                    .Where(link => builtInLinkDirectories.Contains(
                        link.Name,
                        StringComparer.OrdinalIgnoreCase))
                    .All(link => link.HasPhysicalData),
                "Instance link inspection discovers and resolves a pre-existing UserData junction.");

            Assert(
                links.NormalizeRelativeDirectory(@"UserData\MaterialEditor") ==
                "MaterialEditor",
                "Custom link directories normalize relative to UserData.");
            AssertThrows<ArgumentException>(
                () => links.NormalizeRelativeDirectory(@"..\outside"),
                "Custom link directories reject traversal outside UserData.");
            AssertThrows<ArgumentException>(
                () => links.NormalizeRelativeDirectory("CON.txt"),
                "Custom link directories reject Windows reserved names.");
            await links.SetCustomDirectoriesAsync(
                GameInstanceId.HF4,
                new[] { "MaterialEditor", "CustomExtra" },
                CancellationToken.None);
            var withCustom = await links.InspectAsync(
                GameInstanceId.HF4,
                null,
                CancellationToken.None);
            Assert(
                withCustom.Links.Single(link => link.Name == "MaterialEditor").IsCustom &&
                withCustom.Links.Single(link => link.Name == "CustomExtra").IsCustom,
                "Custom UserData directories persist and appear in inspection.");

            var firstSelection = builtInLinkDirectories
                .Append("MaterialEditor")
                .ToArray();

            var confirmationRejected = false;
            try
            {
                await links.SyncAsync(
                    GameInstanceId.HF4,
                    GameInstanceId.Legacy,
                    firstSelection,
                    confirmed: false,
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                confirmationRejected = true;
            }

            Assert(confirmationRejected,
                "Instance data sync requires explicit confirmation.");
            var sameInstanceRejected = false;
            try
            {
                await links.SyncAsync(
                    GameInstanceId.HF4,
                    GameInstanceId.HF4,
                    firstSelection,
                    confirmed: true,
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                sameInstanceRejected = true;
            }

            Assert(sameInstanceRejected,
                "Instance data sync refuses identical source and target.");

            var sync = await links.SyncAsync(
                GameInstanceId.HF4,
                GameInstanceId.Legacy,
                firstSelection,
                confirmed: true,
                CancellationToken.None);
            var secondSync = await links.SyncAsync(
                GameInstanceId.HF4,
                GameInstanceId.Legacy,
                new[] { "CustomExtra" },
                confirmed: true,
                CancellationToken.None);
            var after = await links.InspectAsync(
                GameInstanceId.HF4,
                null,
                CancellationToken.None);
            Assert(
                after.LinkedCount == 7 &&
                after.Links.All(link =>
                    link.IsLinked &&
                    link.TargetPath is not null &&
                    link.TargetPath.StartsWith(
                        sharedRoot,
                        StringComparison.OrdinalIgnoreCase)),
                "Instance data sync preserves an existing junction and creates built-in plus custom links.");
            Assert(
                after.Links.Where(link => link.Name != "Overlays")
                    .All(link => link.PreservedExists) &&
                sync.PreservedDirectories.Count == 5 &&
                secondSync.PreservedDirectories.Count == 1 &&
                Directory.Exists(sync.PreservedDirectories[0]),
                "Instance data sync preserves every replaced built-in and custom directory.");
            Assert(
                after.FemaleCount == 1 &&
                after.SceneCount == 1,
                "Linked instance reads shared character and scene counts.");
            Assert(
                !File.Exists(Path.Combine(
                    targetRoot,
                    "UserData",
                    "chara",
                    "female",
                    "target-f.png")),
                "Instance data sync moves original files out of the game directory.");

            var restoreRejected = false;
            try
            {
                await links.RestoreAsync(
                    GameInstanceId.HF4,
                    confirmed: false,
                    CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                restoreRejected = true;
            }

            Assert(restoreRejected,
                "Instance data restore requires explicit confirmation.");
            await links.RestoreAsync(
                GameInstanceId.HF4,
                confirmed: true,
                CancellationToken.None);
            var restored = await links.InspectAsync(
                GameInstanceId.HF4,
                null,
                CancellationToken.None);
            Assert(
                restored.LinkedCount == 1 &&
                restored.Links.Single(link => link.Name == "Overlays").IsLinked &&
                File.Exists(Path.Combine(
                    targetRoot,
                    "UserData",
                    "chara",
                    "female",
                    "target-f.png")) &&
                File.Exists(Path.Combine(
                    targetRoot,
                    "UserData",
                    "studio",
                    "scene",
                    "target-scene.png")) &&
                File.Exists(Path.Combine(
                    targetRoot,
                    "UserData",
                    "MaterialEditor",
                    "target-material.dat")) &&
                File.Exists(Path.Combine(
                    targetRoot,
                    "UserData",
                    "CustomExtra",
                    "target-extra.dat")),
                "Instance data restore reverses multiple managed link runs and leaves pre-existing links untouched.");
        }
        finally
        {
            ManagerPaths.ConfigureProfileRoot(originalProfileRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.Legacy,
                originalLegacyRoot);
            ManagerPaths.ConfigureInstanceRoot(
                GameInstanceId.HF4,
                originalHf4Root);
            foreach (var relativeDirectory in new[]
                     {
                         @"studio\scene",
                         @"studio\pose",
                         "MaterialEditor",
                         "CustomExtra",
                         "Overlays",
                         "coordinate",
                         "chara"
                     })
            {
                var linkPath = Path.Combine(
                    targetRoot,
                    "UserData",
                    relativeDirectory);
                if (Directory.Exists(linkPath) &&
                    (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(linkPath);
                }
            }

            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, true);
            }
        }
    }

    private static bool HasRecentLogActivity(
        GameInstanceDescriptor descriptor,
        Process process)
    {
        DateTime processStartUtc;
        try
        {
            processStartUtc = process.StartTime.ToUniversalTime();
        }
        catch
        {
            return false;
        }

        var candidates = new[]
        {
            Path.Combine(descriptor.BepInExPath, "LogOutput.log"),
            Path.Combine(descriptor.RootPath, "output_log.txt")
        };
        return candidates.Any(path =>
        {
            try
            {
                return File.Exists(path) &&
                       File.GetLastWriteTimeUtc(path) >=
                       processStartUtc.AddMinutes(-2);
            }
            catch
            {
                return false;
            }
        });
    }

    private static void TestWindowsPowerShellLocator()
    {
        var executable = WindowsPowerShellLocator.GetExecutablePath();
        Assert(
            Path.IsPathFullyQualified(executable) &&
            File.Exists(executable) &&
            Path.GetFileName(executable).Equals(
                "powershell.exe",
                StringComparison.OrdinalIgnoreCase),
            "PowerShell adapters use an existing absolute Windows PowerShell path.");
    }

    private static async Task TestBepInExEnvironmentAsync()
    {
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "KoikatuManagerBepInExTests",
            Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(temporaryRoot, "Game");
        var kitRoot = Path.Combine(gameRoot, "Tools", "BepInExKit");
        Directory.CreateDirectory(Path.Combine(gameRoot, "Koikatu_Data"));
        await File.WriteAllBytesAsync(
            Path.Combine(gameRoot, "CharaStudio.exe"),
            new byte[] { 0x4D, 0x5A });

        var kitFiles = new Dictionary<string, byte[]>
        {
            ["winhttp.dll"] = CreateRandomBytes(32),
            ["doorstop_config.ini"] = Encoding.UTF8.GetBytes(
                "[General]\r\nenabled = true\r\n"),
            ["BepInEx/core/BepInEx.Preloader.dll"] = CreateRandomBytes(32),
            ["BepInEx/core/BepInEx.dll"] = CreateRandomBytes(32),
            ["BepInEx/core/0Harmony.dll"] = CreateRandomBytes(32),
            ["BepInEx/core/Mono.Cecil.dll"] = CreateRandomBytes(32),
            ["BepInEx/core/MonoMod.Utils.dll"] = CreateRandomBytes(32),
            ["BepInEx/patchers/BepInEx.IPAHarmonyShimmer.dll"] =
                CreateRandomBytes(32),
            ["BepInEx/patchers/BepInEx.IPAVirtualizer.dll"] =
                CreateRandomBytes(32),
            ["BepInEx/patchers/KK_ExtensibleSaveFormat_Patcher.dll"] =
                CreateRandomBytes(32),
            ["BepInEx/plugins/BepInEx.IPALoader.dll"] = CreateRandomBytes(32)
        };

        var manifestFiles = new List<object>();
        foreach (var pair in kitFiles)
        {
            var target = Path.Combine(kitRoot, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, pair.Value);
            manifestFiles.Add(new
            {
                path = pair.Key,
                size = pair.Value.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(pair.Value)),
                required = true,
                purpose = "test"
            });
        }

        var kitManifest = new
        {
            schemaVersion = 1,
            kitVersion = "test",
            bepinexVersion = "5.4.23.5",
            components = Array.Empty<object>(),
            files = manifestFiles
        };
        await File.WriteAllTextAsync(
            Path.Combine(kitRoot, "kit.json"),
            JsonSerializer.Serialize(kitManifest));

        var instances = new BepInExTestInstanceService(gameRoot);
        var service = new BepInExService(instances, kitRoot);
        var kit = await service.GetKitStatusAsync(CancellationToken.None);
        Assert(
            kit.Complete &&
            kit.BepInExVersion == "5.4.23.5" &&
            kit.MissingFiles.Count == 0 &&
            kit.CorruptFiles.Count == 0,
            "BepInEx kit status verifies the manifest and every bundled file hash.");

        var before = await service.InspectAsync(
            GameInstanceId.Legacy,
            CancellationToken.None);
        Assert(
            !before.HasBepInExFolder &&
            !before.Healthy &&
            before.Issues.Count > 0,
            "An empty game root is reported as a missing BepInEx environment.");

        var plan = service.BuildInstallPlan(GameInstanceId.Legacy);
        Assert(
            plan.RequiresGameStopped &&
            plan.SupportsRollback &&
            plan.RequiresConfirmation &&
            plan.Steps.Count == kitFiles.Count &&
            plan.Steps.All(step =>
                step.Kind is OperationKind.CopyFile or OperationKind.ReplaceFile),
            "BepInEx install plan is reversible, game-stopped, and covers every kit file.");

        var reports = new JsonReportStore();
        var backups = new BackupService(reports, instances);
        var events = new EventBus();
        var operations = new OperationService(instances, backups, reports, events);
        var result = await operations.ExecuteAsync(
            plan,
            confirmed: true,
            CancellationToken.None);
        Assert(
            result.Succeeded &&
            File.Exists(Path.Combine(gameRoot, "winhttp.dll")) &&
            File.Exists(Path.Combine(
                gameRoot,
                "BepInEx",
                "plugins",
                "BepInEx.IPALoader.dll")),
            "BepInEx install operation writes the framework and IPA compatibility files.");

        var after = await service.InspectAsync(
            GameInstanceId.Legacy,
            CancellationToken.None);
        Assert(
            after.HasBepInExFolder &&
            after.CoreComplete &&
            after.HasIpaLoader &&
            after.HasHarmonyShimmer &&
            after.HasVirtualizer &&
            after.HasExtensibleSavePatcher &&
            after.Healthy,
            "Installed BepInEx kit is recognized as a healthy Koikatu environment. Issues: " +
            string.Join(" | ", after.Issues));

        var restore = new RestoreService(reports, instances, events);
        var restored = await restore.RestoreRunAsync(
            GameInstanceId.Legacy,
            result.RunId,
            confirmed: true,
            CancellationToken.None);
        Assert(
            restored.Succeeded &&
            !File.Exists(Path.Combine(gameRoot, "winhttp.dll")) &&
            !File.Exists(Path.Combine(
                gameRoot,
                "BepInEx",
                "plugins",
                "BepInEx.IPALoader.dll")) &&
            !File.Exists(Path.Combine(
                gameRoot,
                "BepInEx",
                "patchers",
                "BepInEx.IPAHarmonyShimmer.dll")),
            "BepInEx install rollback removes every created framework file.");

        Directory.Delete(temporaryRoot, true);
    }

    private static byte[] CreateRandomBytes(int count)
    {
        var bytes = new byte[count];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
        _passed++;
        Console.WriteLine("  ✓ " + message);
    }

    private static void AssertThrows<TException>(Action action, string message)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            Assert(true, message);
            return;
        }
        throw new InvalidOperationException(message);
    }

    private sealed class FakeModule(string id, int apiVersion) : IGameManagementModule
    {
        public ModuleDescriptor Descriptor { get; } = new(
            id,
            id,
            new Version(1, 0),
            apiVersion,
            new HashSet<GameInstanceId>
            {
                GameInstanceId.Legacy,
                GameInstanceId.HF4
            },
            new HashSet<GameApplication>(Enum.GetValues<GameApplication>()),
            new HashSet<string>(),
            new[] { new NavigationDefinition(id, id, string.Empty, 100) });

        public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task OnInstanceChangedAsync(GameInstanceDescriptor instance, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task OnGameStartedAsync(GameStartedEvent gameEvent, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task OnGameExitedAsync(GameExitedEvent gameEvent, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task ShutdownAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record AiBackendBindingHost(
        KoikatuManager.App.ViewModels.AiBackendSettingsViewModel AiBackend);

    private sealed record FakeDedupeItem(
        string Guid,
        string? Version,
        DateTimeOffset ModifiedAt,
        bool IsCorrupt,
        string Path);

    private sealed class StaticPluginReleaseHandler(
        string releasesJson,
        string downloadUrl,
        byte[] packageBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (uri.Contains("/releases?per_page=100", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        releasesJson,
                        Encoding.UTF8,
                        "application/json")
                });
            }
            if (uri.Equals(downloadUrl, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packageBytes)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StaticApplicationReleaseHandler(
        string releaseJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri ==
                ApplicationUpdateService.LatestReleaseApiUrl)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        releaseJson,
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class BepInExTestInstanceService(
        string rootPath) : IGameInstanceService
    {
        private readonly GameInstanceDescriptor _descriptor = Build(rootPath);

        public string ConfigurationPath =>
            Path.Combine(Path.GetTempPath(), "bepinex-test-instances.json");

        public string ProfileRoot => Path.GetTempPath();

        public GameInstanceDescriptor Get(GameInstanceId id) =>
            id == GameInstanceId.Legacy
                ? _descriptor
                : throw new KeyNotFoundException(id.ToString());

        public IReadOnlyList<GameInstanceDescriptor> GetAll() =>
            new[] { _descriptor };

        public Task<GameInstanceDescriptor> RefreshAsync(
            GameInstanceId id,
            CancellationToken cancellationToken) =>
            Task.FromResult(Get(id));

        public Task<IReadOnlyList<GamePackCandidate>> DiscoverAsync(
            IReadOnlyList<string>? additionalSearchRoots,
            IProgress<ScanProgressEvent>? progress,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GamePackCandidate>>(
                Array.Empty<GamePackCandidate>());

        public Task<GameInstanceDescriptor> ConfigureAsync(
            GameInstanceId id,
            string rootPath,
            CancellationToken cancellationToken) =>
            Task.FromResult(Get(id));

        public Task<GameInstanceDescriptor> AddAsync(
            string rootPath,
            string? displayName,
            CancellationToken cancellationToken) =>
            Task.FromResult(Get(GameInstanceId.Legacy));

        public Task RemoveAsync(
            GameInstanceId id,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<GameInstanceDescriptor> ConfigureContentPathAsync(
            GameInstanceId id,
            InstanceContentPathKind kind,
            string? path,
            CancellationToken cancellationToken) =>
            Task.FromResult(Get(id));

        public GameInstanceDescriptor? GetAlternative(GameInstanceId id) =>
            null;

        public bool IsPathAllowed(
            GameInstanceId id,
            string path,
            bool allowUserData = false)
        {
            if (id != GameInstanceId.Legacy ||
                string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(_descriptor.RootPath)
                .TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
            return full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                   full.StartsWith(
                       root + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }

        public bool IsGameRunning(GameInstanceId id) => false;

        private static GameInstanceDescriptor Build(string rootPath)
        {
            var root = Path.GetFullPath(rootPath);
            return new GameInstanceDescriptor(
                GameInstanceId.Legacy,
                "BepInEx Test",
                root,
                Path.Combine(root, "BepInEx"),
                new[] { Path.Combine(root, "output_log.txt") },
                new[] { Path.Combine(root, "mods") },
                new Dictionary<GameApplication, string>
                {
                    [GameApplication.Studio] =
                        Path.Combine(root, "CharaStudio.exe"),
                    [GameApplication.Game] =
                        Path.Combine(root, "Koikatu.exe")
                },
                Directory.Exists(root) &&
                File.Exists(Path.Combine(root, "CharaStudio.exe")),
                Array.Empty<string>());
        }
    }

    private sealed class NonRunningInstanceService : IGameInstanceService
    {
        private readonly GameInstanceService _inner = new();

        public string ConfigurationPath => _inner.ConfigurationPath;
        public string ProfileRoot => _inner.ProfileRoot;
        public GameInstanceDescriptor Get(GameInstanceId id) => _inner.Get(id);
        public IReadOnlyList<GameInstanceDescriptor> GetAll() => _inner.GetAll();
        public Task<GameInstanceDescriptor> RefreshAsync(
            GameInstanceId id,
            CancellationToken cancellationToken) =>
            _inner.RefreshAsync(id, cancellationToken);
        public Task<IReadOnlyList<GamePackCandidate>> DiscoverAsync(
            IReadOnlyList<string>? additionalSearchRoots,
            IProgress<ScanProgressEvent>? progress,
            CancellationToken cancellationToken) =>
            _inner.DiscoverAsync(additionalSearchRoots, progress, cancellationToken);
        public Task<GameInstanceDescriptor> ConfigureAsync(
            GameInstanceId id,
            string rootPath,
            CancellationToken cancellationToken) =>
            _inner.ConfigureAsync(id, rootPath, cancellationToken);
        public Task<GameInstanceDescriptor> AddAsync(
            string rootPath,
            string? displayName,
            CancellationToken cancellationToken) =>
            _inner.AddAsync(rootPath, displayName, cancellationToken);
        public Task RemoveAsync(
            GameInstanceId id,
            CancellationToken cancellationToken) =>
            _inner.RemoveAsync(id, cancellationToken);
        public Task<GameInstanceDescriptor> ConfigureContentPathAsync(
            GameInstanceId id,
            InstanceContentPathKind kind,
            string? path,
            CancellationToken cancellationToken) =>
            _inner.ConfigureContentPathAsync(id, kind, path, cancellationToken);
        public GameInstanceDescriptor? GetAlternative(GameInstanceId id) =>
            _inner.GetAlternative(id);
        public bool IsPathAllowed(
            GameInstanceId id,
            string path,
            bool allowUserData = false) =>
            _inner.IsPathAllowed(id, path, allowUserData);
        public bool IsGameRunning(GameInstanceId id) => false;
    }
}
