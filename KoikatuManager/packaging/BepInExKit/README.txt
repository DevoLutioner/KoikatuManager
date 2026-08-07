Koikatu BepInEx 安装套件
========================

本目录是 Koikatu / Koikatsu Party（含 CharaStudio）的完整 BepInEx 环境套件，
由管理器内置并用于“安装 / 修复 BepInEx”。它由以下开源组件组成：

1. BepInEx 5.4.23.5（官方 win-x64 通用核心）
   https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5
   - BepInEx/core/*、winhttp.dll、doorstop_config.ini、.doorstop_version

2. IPALoaderX v1.2.4（IPA 插件兼容层）
   https://github.com/BepInEx/IPALoaderX/releases/tag/v1.2.4
   - BepInEx/plugins/BepInEx.IPALoader.dll
   - BepInEx/patchers/BepInEx.IPAHarmonyShimmer.dll
   - BepInEx/patchers/BepInEx.IPAVirtualizer.dll

3. BepisPlugins r21.1.3 中的 Extended Save 补丁
   https://github.com/IllusionMods/BepisPlugins/releases/tag/r21.1.3
   - BepInEx/patchers/KK_ExtensibleSaveFormat_Patcher.dll

4. KK_VR v2.7 中的主游戏 VR 原生补丁
   https://github.com/IllusionMods/KKS_VR/releases/tag/v2.7
   - BepInEx/patchers/KK_MainGameVR_Patcher/native_patcher.dll
   - BepInEx/patchers/KK_MainGameVR_Patcher/PatcherLoader.dll

版本和每个文件的 SHA-256 见 kit.json。

重新生成套件（需联网下载以上四个发布包）：

    powershell -File tools\Build-BepInExKit.ps1 `
        -OfficialZip <BepInEx_win_x64_5.4.23.5.zip> `
        -IpaZip <BepInEx.IPALoader.v1.2.4.zip> `
        -BepisPluginsZip <KK_BepisPlugins_r21.1.3.zip> `
        -VrZip <KK_VR_v2.7.zip>

许可信息以各上游项目为准；本套件只按原样打包分发，不修改二进制。
