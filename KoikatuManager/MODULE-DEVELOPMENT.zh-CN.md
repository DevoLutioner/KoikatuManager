# 内置模块开发接口

管理器核心 API 当前版本为 `1`。扩展仅采用项目内、编译期注册，不扫描外部 DLL。

## 注册模块

1. 在 `KoikatuManager.Modules` 中实现 `IGameManagementModule`。
2. 声明稳定 ID、版本、`RequiredApiVersion`、支持实例/程序、能力和导航。
3. 在 `BuiltInModules.Create()` 中显式注册。
4. WPF App 为成功注册的导航 ID 提供 ViewModel 与 DataTemplate。

重复 ID 或不兼容 API 会在启动时拒绝。

## ModuleContext 公共服务

- `IGameInstanceService`：提供根目录、BepInEx、日志、MOD 目录、整合包发现、
  实例绑定与进程归属；模块不得硬编码游戏路径。
- `IOperationService`：执行类型化计划并统一处理路径边界、风险、确认、实例锁和进程门槛。
- `IBackupService` / `IRestoreService`：SHA-256、备份、无覆盖恢复和跨实例回滚。
- `IReportStore`：保存诊断和文件操作运行记录。
- `IToolRegistry`：只允许调用编译期注册的固定适配器。
- `IEventBus`：实例、游戏、操作、MOD 索引和桥接快照事件。
- `IRuntimeMonitorService`：Windows 进程、系统内存、ReShade、场景观察和渲染健康。
- `IGameBridgeService`：内置 BepInEx 桥接安装、快照和固定命令。
- `IResourceLibraryService`：角色卡/场景的目录树、分页、分析和操作计划。
- `IModIndexService`：zipmod/plugin 元数据、冲突和场景依赖。
- `IPluginCatalogService`：插件元数据、依赖关系和安全隔离计划。
- `IReShadeService`：预设、Shader 依赖、截图、跨实例复制与相对路径计划。
- `IOfficialModSourceService`：内置白名单的搜索、暂存、校验和安装计划。

## OperationPlan 约束

- 所有源和目标路径都由实例服务重新校验。
- `UserData` 步骤必须显式 `AllowUserData: true`。
- 跨实例步骤必须准确填写 `SourceInstance` 和 `DestinationInstance`；
  报告仍保存在 `OperationPlan.Instance` 对应的 RunId 目录。
- 不提供删除操作；使用 `MoveToQuarantine`。
- `CopyFile`、`MoveFile`、`MoveDirectory`、`ReplaceFile`、`CreateDirectory`
  必须拒绝意外覆盖。
- 可修改计划应支持回滚；恢复时再次验证当前文件与操作后 SHA-256。
- 需要停止游戏的跨实例计划必须检查两个实例。

## 资源模块

`IResourceLibraryService` 当前实现女性角色、男性角色和 Studio 场景。新增姿势、
服装预设等资源时，应继续返回稳定描述符并把修改交给操作服务。ReShade
已有独立服务，预设修改同样只能提交 `OperationPlan`。

`IResourceProvider`、`IResourceIndex` 和 `IThumbnailProvider` 仍作为更通用的后续索引接口：

- 查询必须分页并支持取消。
- 枚举跳过重解析点并忽略无权限目录。
- 不在查询期间修改文件。
- 缩略图与全文索引不得改变原始资源。

## 工具和联网

- `IToolAdapter` 固定可执行文件、参数结构、工作目录和操作名。
- 不能把 TextBox 内容变成命令、参数列表或可执行文件路径。
- 联网提供器必须验证 HTTPS 主机、仓库和发布下载路径。
- 下载先进入管理器暂存目录，限制总大小和解压数量，只允许声明的扩展名。
- 第三方程序集可解析 PE/metadata，但不得 `Assembly.Load` 后执行。

## 桥接协议

- 插件目标为游戏兼容的 .NET Framework 3.5 / BepInEx 5。
- 快照和命令使用当前实例
  `BepInEx\cache\KoikatuManager\Bridge`，不得写死管理器所在盘符。
- `BridgeRuntimeSnapshot.SchemaVersion` 与桥接版本独立。
- 命令枚举当前只有 `CaptureSnapshot`、`CollectGarbage`、
  `UnloadUnusedAssets`；不得加入任意反射调用或脚本执行。

## 协议与迁移

模块 API、设置、报告、索引、桥接和 PowerShell JSON Lines 协议分别携带版本。
新增字段应保持向后兼容；不兼容变更必须提升版本并提供迁移器。
