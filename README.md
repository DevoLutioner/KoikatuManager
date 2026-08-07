# KoikatuManager

Koikatu 多实例管理工具（Windows x64 · 非官方社区工具）。

一键管理多个 Koikatu / KoikatuVR 实例：实例发现与启动、运行监控、角色卡与资源索引、插件/MOD/ReShade 管理、Studio 急救、实例数据同步、可回滚文件操作，以及基于 AI 的插件 / ReShade / 运行记录 / Studio 事故分析。

## 功能特性

- **多实例管理**：自动发现游戏根目录，支持自定义实例与便携目录，实例间数据同步
- **插件管理**：读取真实 BepInEx 元数据与依赖，官方历史版本下载、兼容性预检、可回滚替换
- **ReShade 管理**：预设管理、对照截图、配置诊断与 Add-on 管理，支持截图分析获得调参建议
- **Studio 急救**：VNGE 启动竞态修复、异常退出证据分析、事故报告
- **运行记录分析**：本地规则归并 → 脱敏预览 → AI 分析 → 可回滚修复计划
- **资源库**：角色卡 / Studio 场景索引，分页只读浏览
- **可回滚操作**：所有写操作带 SHA-256 校验与回滚记录

## AI 分析后端

三种后端可选，在左侧「AI 分析后端」面板切换（左侧栏底部）：

| 后端 | 说明 | 要求 |
| --- | --- | --- |
| Codex 桌面版 | 调用本机 Codex 桌面版内置 CLI，临时会话 + 只读沙箱 | 已安装并登录 Codex 桌面版 |
| DeepSeek API | 调用官方 `chat/completions`，JSON 输出模式 | 填写 API Key（可选模型） |
| opencode CLI | 调用本机 opencode CLI，非交互 run + 结构化输出 | 已安装 opencode CLI 并登录模型提供方 |

所有后端都只发送**脱敏提示词**；Codex 使用只读沙箱，opencode 非交互会话会**自动拒绝工具请求**。

### 配置 opencode CLI（新增）

1. 安装命令行程序（任选其一）：

   ```powershell
   npm install -g opencode-ai
   # 或
   scoop install opencode
   ```

2. 在 opencode 中配置并登录模型提供方（`opencode auth login` 或环境变量）。
3. 在左侧「AI 分析后端」选择 **opencode CLI**。
4. 「模型」可选填，格式 `provider/model`（如 `opencode-go/deepseek-v4-flash`）；留空使用 opencode 默认模型。
5. 点「保存并应用」，底部状态栏会显示就绪状态；找不到 CLI 时会提示安装命令。

> 注意：opencode 没有 `--ephemeral`，每次分析会在本机保留会话记录，可在 opencode 侧清理。

## 快速开始

1. 到 [Releases](https://github.com/DevoLutioner/KoikatuManager/releases) 下载 `KoikatuManager-<版本>-win-x64.zip`。
2. 解压到一个全新文件夹（自包含，无需安装 .NET）。
3. 运行 `KoikatuManager.exe`。
4. 首次运行：在仪表盘选择或自动发现你的游戏根目录（包含 `Koikatu_Data` 的目录）。
5. 通过左侧导航进入各功能页。

> 运行数据默认写入 `%LOCALAPPDATA%\KoikatuManager\Data`，不会污染游戏目录，也不会写入发布目录。

## 构建

需要 .NET 8 SDK、Windows PowerShell 5.1，以及一个仅用于编译桥接 DLL 的本地 Koikatu/BepInEx 环境：

```powershell
$env:KOIKATU_BUILD_GAME_ROOT = '<你的游戏根目录>'
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-KoikatuManager.ps1
```

输出到 `dist\`：win-x64 自包含包 + `.zip` + `.sha256`，以及 `-source.zip` 源码包。构建全程执行契约测试、PowerShell 后端测试与公开发布审计。

## 隐私与安全

- 公开发行包不携带 `Data`、用户配置、报告、日志、备份、隔离文件或游戏资源。
- 程序默认把运行数据写到 `%LOCALAPPDATA%\KoikatuManager\Data`。
- AI 分析只发送用户确认过的脱敏材料，并使用只读沙箱 / 自动拒绝工具请求。
- 联网只访问内置官方白名单。

## 免责声明

本项目是非官方社区工具，与游戏官方及发行商无关，不包含 Koikatu、HF Patch、插件、MOD 或用户数据。相关仓库：[FleshPhysicsController](https://github.com/DevoLutioner/FleshPhysicsController)。
