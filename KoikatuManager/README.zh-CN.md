# Koikatu 一站式管理器 3.8.1

这是一个 Windows x64 多实例管理器，面向不同位置、不同版本的 Koikatu 整合包。
首次启动时选择游戏根目录或使用自动发现；程序不假设固定盘符，也不附带任何
游戏文件、插件、MOD、角色卡、场景或用户配置。

## 主要能力

- 添加、发现、重命名和切换任意数量的游戏实例。
- 使用独立注册表启动配置运行 Studio、游戏本体或 VR。
- 监控运行状态、日志、内存、场景载入和 ReShade 状态。
- 在“实时监控”中联动显示 Soma Dynamics 与 MMD DynamicBone Stabilizer 的安装版本、
  当前会话加载状态、MMD 活动、最近结构化日志，并检测仍启用的旧 BPC 冲突。
- 索引角色卡、场景、插件、MOD 和资源依赖。
- 检查插件依赖与官方版本，并以可回滚方式更新或隔离。
- 检测并一键安装/修复 Koikatu 完整 BepInEx 环境（官方核心 + IPA 兼容层 + KK 专用 patcher），内置离线套件且所有改动可回滚。
- 管理 ReShade 预设、截图、重复效果和 Add-on。
- 建立游戏内桥接，保存 Studio 急救证据与恢复点。
- 在已配置实例间同步 MMD、Overlay、MaterialEditor 和 Stiletto 数据。
- 自动识别 UserData 中已有的 Junction/符号链接并显示真实目标；可添加、勾选任意相对目录进行共享。
- 识别 VNGE/Unity Console 在 Studio 场景切换期触发的后台线程原生崩溃，并提供可回滚的稳定等待修复。
- 所有文件修改统一使用操作计划、备份、哈希验证和回滚。
- 可选的 OpenAI Codex 分析只使用经过确认的脱敏预览。
- 新增“关于”页面，展示作者与项目入口，并在启动后自动检查 GitHub Releases 更新。
- 推荐作者维护的 Soma Dynamics、MMD DynamicBone Stabilizer 与 Maker Fullscreen Cam；
  链接固定指向公开 GitHub 仓库。

## 数据位置

公开版默认把本机数据写入：

```text
%LOCALAPPDATA%\KoikatuManager\Data
```

发行目录和官方 ZIP 始终不含 `Data`、实例配置、报告、日志、备份、隔离文件、
缓存或游戏资源。高级用户可自行创建 `portable.flag` 启用便携数据模式，但不得把
运行后的目录当作干净发行包再次发布。

可使用环境变量覆盖默认位置：

- `KOIKATU_PROFILE_ROOT`：管理器数据根目录。
- `KOIKATU_LEGACY_ROOT`、`KOIKATU_HF4_ROOT`：可选的预配置实例根目录。
- `KOIKATU_MAINTENANCE_ROOT`：开发环境中的后端脚本目录。

## 构建与测试

在仓库根目录设置桥接编译依赖并运行：

```powershell
$env:KOIKATU_BUILD_GAME_ROOT = '<你的游戏根目录>'
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-KoikatuManager.ps1
```

构建要求 .NET 8 SDK 和 Windows PowerShell 5.1。流程会锁定 NuGet 依赖，运行 C#
合同测试与 PowerShell 后端测试，在一次性暂存目录中发布，然后执行路径/数据泄漏
扫描、生成逐文件清单、ZIP 和 SHA-256。默认产物位于 `dist`。

BepInEx 内置套件位于 `packaging/BepInExKit`，由官方 BepInEx 5.4.23.5、
IPALoaderX 1.2.4、BepisPlugins r21.1.3 的 Extended Save 补丁和 KK_VR v2.7 的
主游戏 VR 补丁组成；每个文件的 SHA-256 记录在 `kit.json`。重新生成套件请运行
`tools\Build-BepInExKit.ps1`（需要联网下载上述四个上游发布包）。

开发模块接口参见 `MODULE-DEVELOPMENT.zh-CN.md`。

本项目是非官方社区工具，不包含或授权分发 Koikatu、HF Patch、插件、MOD 及其素材。
