# 版本说明

## 3.8.1（2026-08-09）

- “运行监控”新增“形体物理联动”面板，统一显示 Soma Dynamics 与 MMD DynamicBone Stabilizer 的安装位置、文件版本、加载状态和最近运行事件。
- 自动读取当前游戏实例的本地 BepInEx 日志，区分 Soma 已初始化、预设应用、原生物理写入以及 MMD 防抖激活/暂停状态。
- 自动提示仍在启用的 BPC、BpcAutoDefault 与 DisableHipDynamicBones，帮助定位重复控制和碰撞抖动风险。
- 提供一键打开当前日志、Soma Dynamics 发行页和 MMD 防抖插件发行页；“关于”页面同步采用统一项目命名与推荐入口。
- 联动只读取本机插件元数据与日志，不接管或修改物理参数，也不上传游戏路径、角色、配置或日志。
- 完整构建通过 202 项管理器合同测试、PowerShell 后端测试与公开发布隐私审计，编译为 0 警告、0 错误。
- 版本号、窗口标题、联网 User-Agent、构建脚本与发布审计统一升级到 3.8.1。

## 3.8.0（2026-08-09）

- 新增“关于”页面，集中展示作者 `DevoLutioner`、GitHub 主页与项目仓库。
- 启动后自动检查 `DevoLutioner/KoikatuManager` 的最新 GitHub Release，也支持手动重试。
- 明确显示当前版本、最新版本、发布日期与更新状态；发现新版本后可直接打开下载页。
- 网络超时、离线或 GitHub 暂不可用时保持管理器正常运行，并给出可恢复提示。
- 新增作者维护项目推荐：Flesh Physics Controller 与 Koikatu Maker Fullscreen Cam。
- 修复 3.7.0 打开“插件管理”时因只读 AI 后端标签被错误 TwoWay 绑定而闪退的问题，并同步修复历史与 ReShade 页的同类隐患。
- 发布、审计与自动修复脚本改用内置 .NET SHA-256，兼容未导出 `Get-FileHash` 的 Windows PowerShell 环境。
- 更新检查仅访问公开 GitHub Releases API，不上传游戏路径、配置、角色卡、日志或其他本机数据。
- 版本号、窗口标题、联网 User-Agent、发行说明、构建脚本与发布审计统一升级到 3.8.0。

## 3.7.0

- 完善公开插件管理、BepInEx 环境修复、实例数据共享与安全回滚能力。
- 强化发行包隐私审计、逐文件清单与 SHA-256 校验。
