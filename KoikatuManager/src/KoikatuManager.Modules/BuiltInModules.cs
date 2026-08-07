using KoikatuManager.Core;

namespace KoikatuManager.Modules;

public static class BuiltInModules
{
    public static IReadOnlyList<IGameManagementModule> Create() =>
        new IGameManagementModule[]
        {
            new LaunchHealthModule(),
            new StudioRescueModule(),
            new RuntimeMonitorModule(),
            new BepInExManagementModule(),
            new ReShadeManagementModule(),
            new CharacterManagementModule(),
            new PluginManagementModule(),
            new ModDependencyModule(),
            new InstanceLinksModule(),
            new RunHistoryModule(),
            new BackupRestoreModule(),
            new DataToolsModule()
        };
}

public abstract class BuiltInModuleBase : IGameManagementModule
{
    protected ModuleContext? Context { get; private set; }
    public abstract ModuleDescriptor Descriptor { get; }

    public virtual Task InitializeAsync(
        ModuleContext context,
        CancellationToken cancellationToken)
    {
        Context = context;
        return Task.CompletedTask;
    }

    public virtual Task OnInstanceChangedAsync(
        GameInstanceDescriptor instance,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual Task OnGameStartedAsync(
        GameStartedEvent gameEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual Task OnGameExitedAsync(
        GameExitedEvent gameEvent,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual Task ShutdownAsync(
        CancellationToken cancellationToken) => Task.CompletedTask;

    protected static IReadOnlySet<GameInstanceId> AllInstances() =>
        new HashSet<GameInstanceId>
        {
            GameInstanceId.Legacy,
            GameInstanceId.HF4
        };

    protected static IReadOnlySet<GameApplication> AllApplications() =>
        new HashSet<GameApplication>(Enum.GetValues<GameApplication>());
}

public sealed class LaunchHealthModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "launch-health",
        "启动与健康",
        new Version(1, 1, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "game.launch",
            "health.scan",
            "repair.apply",
            "version.check"
        },
        new[] { new NavigationDefinition("launch-health", "启动与健康", "\uE768", 10) });
}

public sealed class StudioRescueModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "studio-rescue",
        "工作室急救",
        new Version(4, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        new HashSet<GameApplication> { GameApplication.Studio },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "rescue.autosave-health",
            "rescue.pre-operation-checkpoint",
            "rescue.heartbeat",
            "rescue.incident-detection",
            "rescue.recovery-vault"
        },
        new[] { new NavigationDefinition("studio-rescue", "工作室急救", "\uE90F", 12) });
}

public sealed class RuntimeMonitorModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "runtime-monitor",
        "实时监控",
        new Version(1, 1, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "runtime.process",
            "runtime.memory",
            "runtime.scene-observation",
            "runtime.reshade",
            "runtime.render-health",
            "runtime.game-bridge",
            "runtime.unload-unused-assets"
        },
        new[] { new NavigationDefinition("runtime-monitor", "实时监控", "\uE9D9", 15) });
}

public sealed class BepInExManagementModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "bepinex-management",
        "BepInEx 环境",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bepinex.inspect",
            "bepinex.kit-status",
            "bepinex.install",
            "bepinex.repair"
        },
        new[] { new NavigationDefinition("bepinex-management", "BepInEx 环境", "\uE950", 17) });
}

public sealed class ReShadeManagementModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "reshade-management",
        "ReShade 管理",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "reshade.inspect",
            "reshade.preset.activate",
            "reshade.effect-dependency",
            "reshade.screenshot-preview",
            "reshade.before-after",
            "reshade.cross-instance-copy",
            "reshade.portable-path"
        },
        new[] { new NavigationDefinition("reshade-management", "ReShade 管理", "\uE790", 18) });
}

public sealed class RunHistoryModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "run-history",
        "运行记录",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "report.list",
            "report.open"
        },
        new[] { new NavigationDefinition("run-history", "运行记录", "\uE81C", 20) });
}

public sealed class DataToolsModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "data-tools",
        "数据整理",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "data.mmd-playlist",
            "data.userdata-link",
            "data.stiletto-sync",
            "data.reshade-dedupe"
        },
        new[] { new NavigationDefinition("data-tools", "数据整理", "\uE8B7", 23) });
}

public sealed class CharacterManagementModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "character-management",
        "角色与场景",
        new Version(1, 1, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        new HashSet<GameApplication> { GameApplication.Studio, GameApplication.Game },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "resource.folder-tree",
            "resource.query",
            "resource.preview",
            "resource.hash",
            "resource.move",
            "resource.cross-instance-copy",
            "resource.quarantine"
        },
        new[] { new NavigationDefinition("character-management", "角色与场景", "\uE77B", 25) });
}

public sealed class ModDependencyModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "mod-dependency",
        "MOD 与依赖",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mod.index",
            "mod.guid-conflict",
            "scene.dependency-analysis",
            "mod.cross-instance-copy",
            "mod.quarantine",
            "mod.official-source"
        },
        new[] { new NavigationDefinition("mod-dependency", "MOD 与依赖", "\uE74C", 28) });
}

public sealed class InstanceLinksModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "instance-links",
        "实例数据共享",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "instance.links.inspect",
            "instance.links.sync",
            "instance.links.restore"
        },
        new[] { new NavigationDefinition("instance-links", "实例数据共享", "\uE8B7", 29) });
}

public sealed class PluginManagementModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "plugin-management",
        "插件管理",
        new Version(1, 0, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "plugin.catalog",
            "plugin.metadata",
            "plugin.dependency-graph",
            "plugin.official-whitelist",
            "plugin.safe-quarantine",
            "plugin.rollback"
        },
        new[] { new NavigationDefinition("plugin-management", "插件管理", "\uEA86", 27) });
}

public sealed class BackupRestoreModule : BuiltInModuleBase
{
    public override ModuleDescriptor Descriptor { get; } = new(
        "backup-restore",
        "备份与回滚",
        new Version(1, 1, 0),
        ManagerApi.ModuleApiVersion,
        AllInstances(),
        AllApplications(),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "backup.inspect",
            "restore.apply",
            "quarantine.restore"
        },
        new[] { new NavigationDefinition("backup-restore", "备份与回滚", "\uE777", 30) });
}
