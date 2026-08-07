# KoikatuManager 公开版工程

KoikatuManager 是面向 Windows x64 的 Koikatu 多实例管理工具。它支持实例发现、
启动配置、运行监控、角色卡与资源索引、插件/MOD/ReShade 管理、Studio 急救、
实例数据同步以及可回滚文件操作。

## 隐私与发布边界

- 公开发行包不携带 `Data`、用户配置、报告、日志、备份、隔离文件或游戏资源。
- 程序默认把运行数据写到 `%LOCALAPPDATA%\KoikatuManager\Data`，不会污染发行目录。
- 游戏实例没有内置盘符；首次运行由用户选择或自动发现。
- 构建只在一次性暂存目录中组包，并在压缩前后执行公开发布审计。
- `dist` 中的原始 ZIP 可以公开转发；不要重新压缩已经运行过的旧便携目录。

## 构建

需要 .NET 8 SDK、Windows PowerShell 5.1，以及一个仅用于编译桥接 DLL 的本地
Koikatu/BepInEx 环境。通过参数或环境变量提供游戏根目录：

```powershell
$env:KOIKATU_BUILD_GAME_ROOT = '<你的游戏根目录>'
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-KoikatuManager.ps1
```

默认输出：

- `dist\KoikatuManager-3.7.0-win-x64\`
- `dist\KoikatuManager-3.7.0-win-x64.zip`
- `dist\KoikatuManager-3.7.0-win-x64.zip.sha256`
- `dist\KoikatuManager-3.7.0-source.zip`

重复构建时使用 `-Force` 替换已有产物。发布目录和源代码包均经过
`Test-PublicRelease.ps1` 的路径、数据文件、开发标识与归档一致性检查。

## 目录结构

```text
KoikatuManager\           工作源码仓库
FleshPhysicsController\   躯体肉感物理控制器插件（独立工程：源码/构建/发行包/交接文档）
releases\                 历史发布目录与 ZIP（含 3.5 / 3.6 的 win-x64 与 source 包；最新 3.7 产物在 dist\）
Build-KoikatuManager.ps1  管理器构建脚本（输出到 dist\）
Test-PublicRelease.ps1    公开发布审计
其余 .ps1                 实例启动 / 自动修复 / 数据同步等维护脚本
```

## 插件工程（FleshPhysicsController）

躯体肉感物理控制器（原 Thigh Physics Controller）已独立为
`FleshPhysicsController\`，构建与打包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\FleshPhysicsController\tools\Build-ThighPhysicsController.ps1
```

开发交接请看 `FleshPhysicsController\DEVELOPMENT.md`。

## 开发约定

- 所有写操作使用 `OperationPlan`，并保留回滚记录与 SHA-256 校验。
- 路径通过 `IGameInstanceService` 解析，不写死用户盘符。
- 联网只访问内置官方白名单。
- AI 分析只发送用户确认过的脱敏材料，并使用只读沙箱。
- 构建必须通过 C# 合同测试、PowerShell 后端测试和公开发布审计。

本项目是非官方社区工具，不包含 Koikatu、HF Patch、插件、MOD 或用户数据。
