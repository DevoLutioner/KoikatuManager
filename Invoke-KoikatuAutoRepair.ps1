param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Preflight', 'Apply', 'Postflight', 'Scan')]
    [string]$Mode,

    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')]
    [string]$Instance,

    [ValidateSet('Studio', 'Game', 'VR')]
    [string]$App = 'Studio',

    [ValidateSet('Balanced', 'DetectOnly')]
    [string]$RepairMode = 'Balanced',

    [string]$RunId = '',
    [string]$ActionIds = '',
    [int]$ExitCode = 0,
    [double]$DurationSeconds = 0,
    [switch]$SkipOnlineCheck,

    [string]$GameRoot = '',
    [string]$ProfilesRoot = '',

    [ValidateSet('JsonLines')]
    [string]$OutputFormat = 'JsonLines'
)

$ErrorActionPreference = 'Stop'
$script:SchemaVersion = 1
$script:MaintenanceRoot = $PSScriptRoot
$script:ProfilesRoot = if ([string]::IsNullOrWhiteSpace($ProfilesRoot)) {
    Join-Path `
        ([Environment]::GetFolderPath(
            [Environment+SpecialFolder]::LocalApplicationData)) `
        'KoikatuManager\Data\AutoRepair'
} else {
    [IO.Path]::GetFullPath($ProfilesRoot)
}
$script:GameRoot = if ([string]::IsNullOrWhiteSpace($GameRoot)) {
    throw "GameRoot is required for instance '$Instance'."
} else {
    [IO.Path]::GetFullPath($GameRoot)
}
$script:BepInExRoot = Join-Path $script:GameRoot 'BepInEx'
$script:RunRoot = Join-Path (Join-Path $script:ProfilesRoot $Instance) $RunId
$script:StartedAt = Get-Date

function Write-BackendEvent {
    param([string]$Type, [object]$Data)
    $eventObject = [ordered]@{
        schemaVersion = $script:SchemaVersion
        type = $Type
        timestamp = (Get-Date).ToString('o')
        data = $Data
    }
    Write-Output ($eventObject | ConvertTo-Json -Depth 12 -Compress)
}

function Write-LogEvent {
    param([string]$Message, [string]$Level = 'info')
    Write-BackendEvent -Type 'log' -Data ([ordered]@{ level = $Level; message = $Message })
}

function Save-JsonFile {
    param([string]$Path, [object]$Value, [int]$Depth = 12)
    $directory = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
    $Value | ConvertTo-Json -Depth $Depth | Set-Content -LiteralPath $Path -Encoding UTF8
}

function Get-Sha256 {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    $stream = [IO.File]::OpenRead($Path)
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString(
            $sha256.ComputeHash($stream)).Replace('-', '')
    }
    finally {
        $sha256.Dispose()
        $stream.Dispose()
    }
}

function Test-PathWithin {
    param([string]$Path, [string]$Root)
    $fullPath = [IO.Path]::GetFullPath($Path)
    $fullRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    return $fullPath.Equals($fullRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $fullPath.StartsWith($fullRoot + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Assert-SafeGamePath {
    param([string]$Path, [string[]]$AdditionalRoots = @())
    $full = [IO.Path]::GetFullPath($Path)
    if (Test-PathWithin -Path $full -Root (Join-Path $script:GameRoot 'UserData')) {
        throw "UserData is outside the repair boundary: $full"
    }
    $allowed = @($script:GameRoot, (Join-Path $script:ProfilesRoot $Instance)) + $AdditionalRoots
    if (-not ($allowed | Where-Object { Test-PathWithin -Path $full -Root $_ } | Select-Object -First 1)) {
        throw "Path is outside the repair boundary: $full"
    }
    return $full
}

function Get-TargetExecutable {
    $name = switch ($App) {
        'Studio' { 'CharaStudio.exe' }
        'Game' { 'Koikatu.exe' }
        'VR' { 'KoikatuVR.exe' }
    }
    return Join-Path $script:GameRoot $name
}

function Get-TargetProcesses {
    $rootPrefix = [IO.Path]::GetFullPath($script:GameRoot).TrimEnd('\') + '\'
    return @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        if ($_.ProcessName -notin @('Koikatu', 'KoikatuVR', 'CharaStudio', 'InitSetting', 'InitSettingCN')) {
            return $false
        }
        try {
            return $_.Path.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)
        } catch {
            # 读不到进程路径时不再默认归属当前实例（避免提权/残留/僵尸进程
            # 造成“实例正在运行”误报）。仅当该进程启动后有对应游戏日志活动时
            # 才判定属于当前实例，与 C# 侧的回退规则保持一致。
            try {
                $processStart = $_.StartTime
                if (-not $processStart) {
                    return $false
                }
                foreach ($logPath in Get-LogPaths) {
                    if ((Get-Item -LiteralPath $logPath).LastWriteTime -ge
                        $processStart.AddMinutes(-2)) {
                        return $true
                    }
                }
            } catch {
                return $false
            }
            return $false
        }
    })
}

function Get-TargetApplicationProcesses {
    $targetProcessName = [IO.Path]::GetFileNameWithoutExtension((Get-TargetExecutable))
    return @(Get-TargetProcesses | Where-Object {
        $_.ProcessName.Equals($targetProcessName, [StringComparison]::OrdinalIgnoreCase)
    })
}

function Get-ModRoots {
    $roots = [Collections.Generic.List[string]]::new()
    $defaultRoot = Join-Path $script:GameRoot 'mods'
    if (Test-Path -LiteralPath $defaultRoot -PathType Container) {
        $roots.Add([IO.Path]::GetFullPath($defaultRoot))
    }
    $sideloaderConfig = Join-Path $script:BepInExRoot 'config\com.bepis.bepinex.sideloader.cfg'
    if (Test-Path -LiteralPath $sideloaderConfig -PathType Leaf) {
        foreach ($line in Get-Content -LiteralPath $sideloaderConfig) {
            if ($line -match '^\s*Additional mods directory\s*=\s*(.+?)\s*$') {
                $candidate = $matches[1].Trim()
                if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Container)) {
                    $full = [IO.Path]::GetFullPath($candidate)
                    if (-not $roots.Contains($full)) { $roots.Add($full) }
                }
            }
        }
    }
    return @($roots)
}

function Resolve-ModPath {
    param([string]$LoggedPath, [string[]]$ModRoots)
    if (-not $LoggedPath) { return $null }
    $clean = $LoggedPath.Trim().Trim('"') -replace '/', '\'
    if ([IO.Path]::IsPathRooted($clean)) {
        if ((Test-Path -LiteralPath $clean -PathType Leaf) -and
            ($ModRoots | Where-Object { Test-PathWithin -Path $clean -Root $_ } | Select-Object -First 1)) {
            return [IO.Path]::GetFullPath($clean)
        }
        return $null
    }
    $clean = $clean -replace '^(?i)mods\\', ''
    foreach ($root in $ModRoots) {
        $candidate = Join-Path $root $clean
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return [IO.Path]::GetFullPath($candidate)
        }
    }
    return $null
}

function Get-LogPaths {
    $paths = @(
        (Join-Path $script:BepInExRoot 'LogOutput.log'),
        (Join-Path $script:GameRoot 'output_log.txt')
    )
    return @($paths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -Unique)
}

function Get-LogCursors {
    return @(Get-LogPaths | ForEach-Object {
        $item = Get-Item -LiteralPath $_
        [ordered]@{
            path = $item.FullName
            length = $item.Length
            lastWriteTime = $item.LastWriteTime.ToString('o')
        }
    })
}

function Read-LogSegment {
    param([string]$Path, [long]$Offset = 0)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return '' }
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        if ($Offset -gt 0 -and $Offset -le $stream.Length) {
            [void]$stream.Seek($Offset, [IO.SeekOrigin]::Begin)
        } elseif ($stream.Length -gt 32MB) {
            [void]$stream.Seek(-32MB, [IO.SeekOrigin]::End)
        }
        $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8, $true, 4096, $true)
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally {
        $stream.Dispose()
    }
}

function Get-CurrentLogText {
    $parts = @(Get-LogPaths | ForEach-Object { Read-LogSegment -Path $_ })
    return $parts -join "`n"
}

function Get-PostflightLogText {
    $cursorPath = Join-Path $script:RunRoot 'log-cursors.json'
    if (-not (Test-Path -LiteralPath $cursorPath -PathType Leaf)) {
        return Get-CurrentLogText
    }
    $saved = @(Get-Content -LiteralPath $cursorPath -Raw -Encoding UTF8 | ConvertFrom-Json)
    $parts = [Collections.Generic.List[string]]::new()
    foreach ($path in Get-LogPaths) {
        $cursor = $saved | Where-Object path -eq $path | Select-Object -First 1
        $item = Get-Item -LiteralPath $path
        $offset = if ($cursor -and $item.Length -ge [long]$cursor.length) { [long]$cursor.length } else { 0 }
        $parts.Add((Read-LogSegment -Path $path -Offset $offset))
    }
    return @($parts) -join "`n"
}

function New-Finding {
    param(
        [string]$Id,
        [string]$RuleId,
        [ValidateSet('Info', 'Warning', 'Critical')]
        [string]$Severity,
        [string]$Category,
        [string]$Title,
        [string]$Description,
        [int]$Count = 1,
        [string]$Evidence = '',
        [string]$ActionId = '',
        [ValidateSet('None', 'Low', 'Medium', 'High')]
        [string]$Risk = 'None',
        [bool]$CanApply = $false,
        [object]$ActionData = $null
    )
    return [pscustomobject][ordered]@{
        id = $Id
        ruleId = $RuleId
        severity = $Severity
        category = $Category
        title = $Title
        description = $Description
        count = $Count
        evidence = $Evidence
        actionId = if ($ActionId) { $ActionId } else { $null }
        risk = $Risk
        canApply = $CanApply
        actionData = $ActionData
    }
}

function Add-Finding {
    param([Collections.Generic.List[object]]$List, [object]$Finding)
    $List.Add($Finding)
}

function Get-PreflightFindings {
    $findings = [Collections.Generic.List[object]]::new()
    $exe = Get-TargetExecutable
    $criticalFiles = @(
        [pscustomobject]@{ Name = '游戏可执行文件'; Path = $exe },
        [pscustomobject]@{ Name = 'BepInEx 引导器'; Path = (Join-Path $script:GameRoot 'winhttp.dll') },
        [pscustomobject]@{ Name = 'Doorstop 配置'; Path = (Join-Path $script:GameRoot 'doorstop_config.ini') },
        [pscustomobject]@{ Name = 'BepInEx 核心'; Path = (Join-Path $script:BepInExRoot 'core\BepInEx.dll') }
    )
    foreach ($item in $criticalFiles) {
        if (-not (Test-Path -LiteralPath $item.Path -PathType Leaf) -or (Get-Item -LiteralPath $item.Path).Length -eq 0) {
            Add-Finding $findings (New-Finding -Id ('missing-' + ($item.Name -replace '\s', '-')) `
                -RuleId 'preflight.critical-file' -Severity Critical -Category 'Preflight' `
                -Title "$($item.Name)缺失或无效" -Description '这是启动模组环境所需的关键文件。' `
                -Evidence $item.Path)
        }
    }
    $bepinexDll = Join-Path $script:BepInExRoot 'core\BepInEx.dll'
    if (Test-Path -LiteralPath $bepinexDll -PathType Leaf) {
        try { [void][Reflection.AssemblyName]::GetAssemblyName($bepinexDll) }
        catch {
            Add-Finding $findings (New-Finding -Id 'invalid-bepinex-core' -RuleId 'preflight.invalid-assembly' `
                -Severity Critical -Category 'Preflight' -Title 'BepInEx 核心无法读取' `
                -Description 'BepInEx.dll 不是有效程序集或已经损坏。' -Evidence $_.Exception.Message)
        }
    }
    $running = @(Get-TargetApplicationProcesses)
    if ($running.Count -gt 0) {
        Add-Finding $findings (New-Finding -Id 'instance-already-running' -RuleId 'preflight.running-process' `
            -Severity Critical -Category 'Preflight' -Title '所选程序已在运行' `
            -Description '同一个程序仍禁止重复启动；Koikatu 本体与 Studio 工作室可以并行运行。' `
            -Evidence (($running | ForEach-Object { "$($_.ProcessName) ($($_.Id))" }) -join ', '))
    }
    $otherRunning = @(Get-TargetProcesses | Where-Object { $_.Id -notin @($running.Id) })
    if ($otherRunning.Count -gt 0) {
        Add-Finding $findings (New-Finding -Id 'concurrent-application-running' -RuleId 'preflight.concurrent-process' `
            -Severity Info -Category 'Preflight' -Title '并行启动模式' `
            -Description '检测到同一整合包的其他程序正在运行。本次只做只读体检，不自动修改共享插件或配置。' `
            -Evidence (($otherRunning | ForEach-Object { "$($_.ProcessName) ($($_.Id))" }) -join ', '))
    }
    return $findings
}

function Get-TextOccurrenceCount {
    param([string]$Text, [string]$Pattern)
    return [regex]::Matches(
        $Text,
        $Pattern,
        [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor
        [Text.RegularExpressions.RegexOptions]::Multiline).Count
}

function Get-UniqueMatchingLineCount {
    param([string]$Text, [string]$Pattern)
    return @(
        [regex]::Matches(
            $Text,
            $Pattern,
            [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor
            [Text.RegularExpressions.RegexOptions]::Multiline) |
            ForEach-Object { $_.Value.Trim() } |
            Sort-Object -Unique
    ).Count
}

function Get-LocalPluginVersion {
    param([string]$Guid, [string]$Name, [string]$LogText)
    $listName = if ($App -eq 'Studio') { 'CharaStudio_PluginList.json' } else { 'Koikatu_PluginList.json' }
    $listPath = Join-Path $script:BepInExRoot $listName
    if (Test-Path -LiteralPath $listPath -PathType Leaf) {
        try {
            $plugins = @(Get-Content -LiteralPath $listPath -Raw -Encoding UTF8 | ConvertFrom-Json)
            $match = $plugins | Where-Object GUID -eq $Guid | Select-Object -First 1
            if ($match) { return [string]$match.Version }
        } catch {}
    }
    $escaped = [regex]::Escape($Name)
    $match = [regex]::Match($LogText, "(?im)Loading \[$escaped\s+([0-9][0-9A-Za-z_.-]*)\]")
    if ($match.Success) { return $match.Groups[1].Value }
    return $null
}

function Convert-ToVersion {
    param([string]$Value)
    if (-not $Value) { return $null }
    $clean = ($Value -replace '^[^0-9]*', '') -replace '[^0-9.].*$', ''
    $parts = @($clean.Split('.') | Where-Object { $_ -ne '' })
    while ($parts.Count -lt 4) { $parts += '0' }
    if ($parts.Count -gt 4) { $parts = $parts[0..3] }
    try { return [version]($parts -join '.') } catch { return $null }
}

function Add-VersionFindings {
    param([Collections.Generic.List[object]]$Findings, [string]$LogText)
    $sourcePath = Join-Path $script:MaintenanceRoot 'maintenance-sources.json'
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) { return }
    $sources = Get-Content -LiteralPath $sourcePath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($target in $sources.testedTargets) {
        $local = $null
        if ($target.localKind -eq 'assembly') {
            $path = Join-Path $script:GameRoot ([string]$target.path -replace '/', '\')
            if (Test-Path -LiteralPath $path -PathType Leaf) {
                try { $local = [Reflection.AssemblyName]::GetAssemblyName($path).Version.ToString() }
                catch { $local = (Get-Item -LiteralPath $path).VersionInfo.FileVersion }
            }
        } elseif ($target.localKind -eq 'plugin') {
            $local = Get-LocalPluginVersion -Guid ([string]$target.guid) -Name ([string]$target.name) -LogText $LogText
        }
        $localVersion = Convert-ToVersion $local
        $targetVersion = Convert-ToVersion ([string]$target.target)
        if ($localVersion -and $targetVersion -and $localVersion -lt $targetVersion) {
            Add-Finding $Findings (New-Finding -Id ('outdated-' + (([string]$target.name) -replace '[^A-Za-z0-9]', '-')) `
                -RuleId 'version.below-tested-baseline' -Severity Info -Category 'Updates' `
                -Title "$($target.name) 可更新" -Description '本地版本低于当前维护工具记录的测试基线；只报告，不自动下载。' `
                -Evidence "本地 $local；测试基线 $($target.target)")
        }
    }
}

function Get-DiagnosticFindings {
    param([string]$LogText)
    $findings = [Collections.Generic.List[object]]::new()
    $modRoots = @(Get-ModRoots)

    $vmdCount = Get-TextOccurrenceCount $LogText 'NullReferenceException[\s\S]{0,1200}applyFocusCorrection'
    if ($vmdCount -gt 0) {
        $path = Join-Path $script:BepInExRoot 'plugins\Console\Lib\vmdlib.py'
        $expected = '            pBND = self.focusTargetTransform.position'
        $replacement = @'
            focusTarget = self.focusTargetTransform
            try:
                pBND = focusTarget.position
            except:
                self.focusTargetTransform = None
                return cpos, crot, cdst
'@
        $canApply = $false
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            $raw = [IO.File]::ReadAllText($path)
            $canApply = ([regex]::Matches($raw, [regex]::Escape($expected)).Count -eq 1)
        }
        Add-Finding $findings (New-Finding -Id 'vmd-focus-null-reference' -RuleId 'known.vmd-focus-null' `
            -Severity Warning -Category 'Plugin' -Title 'VMD 镜头焦点对象失效' `
            -Description '镜头焦点 Transform 在帧间被销毁，导致持续空引用。可添加竞态保护。' `
            -Count $vmdCount -Evidence 'vmdlib.applyFocusCorrection' -ActionId 'patch-vmd-focus' `
            -Risk Medium -CanApply $canApply -ActionData ([ordered]@{
                type = 'PatchText'; path = $path; expected = $expected; replacement = $replacement
            }))
    }

    $mmddCount = Get-TextOccurrenceCount $LogText 'DivideByZeroException[\s\S]{0,800}hook_update'
    if ($mmddCount -gt 0) {
        $path = Join-Path $script:BepInExRoot 'plugins\Console\Lib\mmddirector.py'
        $expected = '    game.gdata.mmdd_fps = 1 / Time.deltaTime'
        $replacement = '    game.gdata.mmdd_fps = 1 / Time.deltaTime if Time.deltaTime > 0 else 0'
        $canApply = $false
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            $raw = [IO.File]::ReadAllText($path)
            $canApply = ([regex]::Matches($raw, [regex]::Escape($expected)).Count -eq 1)
        }
        Add-Finding $findings (New-Finding -Id 'mmdd-delta-time-zero' -RuleId 'known.mmdd-divide-zero' `
            -Severity Warning -Category 'Plugin' -Title 'MMDD 帧率计算发生除零' `
            -Description 'Unity 在退出或切换状态时可能给出零 deltaTime。可使用零值保护。' `
            -Count $mmddCount -Evidence 'mmddirector.hook_update' -ActionId 'patch-mmdd-delta-time' `
            -Risk Medium -CanApply $canApply -ActionData ([ordered]@{
                type = 'PatchText'; path = $path; expected = $expected; replacement = $replacement
            }))
    }

    $reflectionCount = Get-TextOccurrenceCount $LogText 'ReflectionTypeLoadException'
    $videoExportCount = Get-UniqueMatchingLineCount $LogText `
        '^\[Warning:XUnity\.Common\].*scanning assembly:\s*VideoExport[^\r\n]*\r?$'
    if ($videoExportCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'videoexport-translation-scan' `
            -RuleId 'known.videoexport-translation-scan' -Severity Warning `
            -Category 'Compatibility' -Title 'VideoExport 被翻译器反射扫描失败' `
            -Description 'VideoExport 本身已加载；失败发生在 AutoTranslator 枚举旧版插件类型时。单独替换 DLL 会牵涉自定义 KKAPI，当前只报告并等待整套兼容更新。' `
            -Count $videoExportCount -Evidence 'XUnity AutoTranslator -> VideoExport 1.7')
    }
    $otherReflectionCount = [Math]::Max(0, $reflectionCount - $videoExportCount)
    if ($otherReflectionCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'reflection-scan-warning' `
            -RuleId 'known.reflection-scan' -Severity Info -Category 'Compatibility' `
            -Title '运行时反射扫描兼容噪声' `
            -Description '旧 Unity/Mono 运行时扫描 Microsoft.Dynamic 等程序集时会跳过部分类型；未观察到插件加载中断。' `
            -Count $otherReflectionCount -Evidence 'ReflectionTypeLoadException（已排除 VideoExport 专项）')
    }

    $jetPackVngeCount = Get-UniqueMatchingLineCount $LogText `
        '^\[Warning:\s*JetPack\]\s+un-patched VNGE version detected[^\r\n]*\r?$'
    if ($jetPackVngeCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'jetpack-vnge-compatibility' `
            -RuleId 'plugin.jetpack-vnge-compatibility' -Severity Warning -Category 'Plugin' `
            -Title 'JetPack 与当前 VNGE 补丁级别不匹配' `
            -Description 'JetPack 已加载，但其 VNGE 专项兼容修复不会生效。当前 VNGE 含大量工作流脚本，不能仅凭这一行日志安全覆盖。' `
            -Count $jetPackVngeCount -Evidence 'JetPack: un-patched VNGE version detected')
    }

    $quickAccessInvalidCount = Get-UniqueMatchingLineCount $LogText `
        '^\[Warning:KK_QuickAccessBox\].*Invalid group number[^\r\n]*\r?$'
    if ($quickAccessInvalidCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'quickaccess-invalid-content-groups' `
            -RuleId 'content.quickaccess-invalid-group' -Severity Info -Category 'Content' `
            -Title 'QuickAccessBox 已跳过越界资源条目' `
            -Description '问题位于 zipmod 的列表编号，插件已安全跳过；已归并显示，不改写原始资源包。' `
            -Count $quickAccessInvalidCount -Evidence 'KK_QuickAccessBox: Invalid group number')
    }

    $consoleStreamCount = Get-UniqueMatchingLineCount $LogText `
        '^IOError:\s*System\.IO\.IOException:\s*Writing to the stream failed\s*$'
    if ($consoleStreamCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'vnge-console-stream-closed' `
            -RuleId 'shutdown.vnge-console-stream' -Severity Info -Category 'Shutdown' `
            -Title 'VNGE 控制台输出流在退出时关闭' `
            -Description '异常出现在控制台/进程关闭阶段，不代表场景保存或插件加载失败；已折叠为一次退出事件。' `
            -Count $consoleStreamCount -Evidence 'UnityConsole / IronPython output stream closed')
    }

    $vngeNativeCrash =
        $LogText.Contains('Unity.Python.Modules.UtilityModule:clean_behaviors') -and
        $LogText.Contains('Unity.ConsoleK.BepInEx.ConsolePlugin:RunThread') -and
        $LogText.Contains('Crash!!!')
    if ($vngeNativeCrash) {
        $path = Join-Path $script:BepInExRoot 'plugins\Console\Lib\vngameengine.py'
        $expected = @(
            '        if SceneManager.GetActiveScene().name.lower() == "studio":',
            '            vngame_window_autogames_uni_1init()',
            '            return'
        ) -join [Environment]::NewLine
        $replacement = @(
            '        if SceneManager.GetActiveScene().name.lower() == "studio":',
            '            # Let Unity finish the Studio scene transition before VNGE scans objects.',
            '            Thread.Sleep(15000)',
            '            if SceneManager.GetActiveScene().name.lower() == "studio":',
            '                vngame_window_autogames_uni_1init()',
            '                return'
        ) -join [Environment]::NewLine
        $canApply = $false
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            $raw = [IO.File]::ReadAllText($path)
            $canApply = ([regex]::Matches($raw, [regex]::Escape($expected)).Count -eq 1)
        }
        Add-Finding $findings (New-Finding -Id 'vnge-studio-startup-race' `
            -RuleId 'crash.vnge-background-unity-api' -Severity Critical -Category 'Plugin' `
            -Title 'VNGE 后台线程触发 Unity 原生崩溃' `
            -Description 'Unity Console 在 Studio 场景刚变为活动状态时从后台线程扫描 Unity 对象，可能触发 0xc0000005。可加入 15 秒场景稳定等待；修改会完整备份并可回滚。' `
            -Evidence 'clean_behaviors -> FindObjectsOfType -> ConsolePlugin.RunThread' `
            -ActionId 'patch-vnge-studio-startup-race' -Risk Medium -CanApply $canApply `
            -ActionData ([ordered]@{
                type = 'PatchText'; path = $path; expected = $expected; replacement = $replacement
            }))
    }

    $materialCount = Get-TextOccurrenceCount $LogText '\[Error\s+:Material Editor\]\s+Color value is out of range'
    if ($materialCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'material-color-out-of-range' -RuleId 'content.material-color' `
            -Severity Warning -Category 'Content' -Title '场景材质颜色超出范围' `
            -Description '这是场景或角色资源数据问题；管理器不会改写场景或角色卡。' `
            -Count $materialCount -Evidence 'Material Editor: Color value is out of range')
    }

    $boneCount = Get-TextOccurrenceCount $LogText 'mis-config BoneImplantProcess Component'
    if ($boneCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'dynamic-bone-content-misconfig' -RuleId 'content.dynamic-bone' `
            -Severity Warning -Category 'Content' -Title '服装动态骨骼资源配置异常' `
            -Description '错误来自具体服装资源；不会自动编辑 zipmod。' `
            -Count $boneCount -Evidence 'Accessory Clothes Dynamic Bone Support')
    }

    $missingDependencyCount = Get-TextOccurrenceCount $LogText 'because (?:it has|of) missing dependenc'
    if ($missingDependencyCount -gt 0) {
        Add-Finding $findings (New-Finding -Id 'plugin-missing-dependency' -RuleId 'plugin.missing-dependency' `
            -Severity Warning -Category 'Plugin' -Title '插件缺少依赖' `
            -Description '日志未必能安全映射到单个 DLL，因此首版只报告，不自动隔离。' `
            -Count $missingDependencyCount -Evidence 'BepInEx missing dependency')
    }

    $duplicatePaths = [Collections.Generic.List[string]]::new()
    foreach ($match in [regex]::Matches($LogText, '(?im)Multiple versions detected, only "[^"]+" will be loaded\. Skipped versions: (.+)$')) {
        foreach ($pathMatch in [regex]::Matches($match.Groups[1].Value, '"([^"]+)"')) {
            $resolved = Resolve-ModPath -LoggedPath $pathMatch.Groups[1].Value -ModRoots $modRoots
            if ($resolved -and -not $duplicatePaths.Contains($resolved)) { $duplicatePaths.Add($resolved) }
        }
    }
    if ($duplicatePaths.Count -gt 0) {
        Add-Finding $findings (New-Finding -Id 'duplicate-zipmods' -RuleId 'sideloader.duplicate-guid' `
            -Severity Warning -Category 'Mods' -Title 'Sideloader 已跳过重复 MOD' `
            -Description '可将日志明确跳过的副本移入本次运行的隔离区。' `
            -Count $duplicatePaths.Count -Evidence (@($duplicatePaths | Select-Object -First 3) -join ' | ') `
            -ActionId 'quarantine-duplicate-zipmods' -Risk High -CanApply $true `
            -ActionData ([ordered]@{ type = 'MoveManyToQuarantine'; paths = @($duplicatePaths); category = 'duplicate_zipmods' }))
    }

    $corruptPaths = [Collections.Generic.List[string]]::new()
    foreach ($match in [regex]::Matches($LogText, '(?im)Failed to load archive\s+"([^"]+)"')) {
        $resolved = Resolve-ModPath -LoggedPath $match.Groups[1].Value -ModRoots $modRoots
        if ($resolved -and -not $corruptPaths.Contains($resolved)) { $corruptPaths.Add($resolved) }
    }
    if ($corruptPaths.Count -gt 0) {
        Add-Finding $findings (New-Finding -Id 'corrupt-zipmods' -RuleId 'sideloader.corrupt-archive' `
            -Severity Warning -Category 'Mods' -Title 'MOD 压缩包无法读取' `
            -Description '可将日志明确识别的损坏压缩包移入隔离区。' `
            -Count $corruptPaths.Count -Evidence (@($corruptPaths | Select-Object -First 3) -join ' | ') `
            -ActionId 'quarantine-corrupt-zipmods' -Risk High -CanApply $true `
            -ActionData ([ordered]@{ type = 'MoveManyToQuarantine'; paths = @($corruptPaths); category = 'corrupt_zipmods' }))
    }

    $cacheCorrupt = Get-TextOccurrenceCount $LogText '(cache).{0,120}(corrupt|failed to deserialize|invalid cache)'
    if ($cacheCorrupt -gt 0) {
        $cacheRoot = Join-Path $script:BepInExRoot 'cache'
        $cacheFiles = @(
            'chainloader_typeloader.dat',
            'bepinex4_chainloader_typeloader.dat',
            'harmony_interop_cache.dat',
            'sideloader_zipmod_cache.bin.0',
            'sideloader_zipmod_cache.bin.1',
            'sideloader_zipmod_cache.bin.2',
            'sideloader_zipmod_cache.bin.3',
            'sideloader_zipmod_cache.bin.4',
            'sideloader_zipmod_cache.bin.5',
            'sideloader_zipmod_cache.bin.6',
            'sideloader_zipmod_cache.bin.ver'
        ) | ForEach-Object { Join-Path $cacheRoot $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
        if ($cacheFiles.Count -gt 0) {
            Add-Finding $findings (New-Finding -Id 'regenerable-cache-corruption' -RuleId 'cache.corrupt' `
                -Severity Warning -Category 'Cache' -Title '可再生缓存损坏' `
                -Description '可安全移走对应 BepInEx/Sideloader 缓存，并由下次启动重建。' `
                -Count $cacheCorrupt -Evidence '日志明确包含缓存损坏或反序列化失败' `
                -ActionId 'rebuild-regenerable-cache' -Risk Low -CanApply $true `
                -ActionData ([ordered]@{ type = 'MoveManyToQuarantine'; paths = @($cacheFiles); category = 'regenerable_cache'; autoApplySafe = $true }))
        }
    }

    $covered = @('NullReferenceException', 'DivideByZeroException', 'ReflectionTypeLoadException')
    $exceptionGroups = @([regex]::Matches($LogText, '(?im)^(?<name>[A-Za-z0-9_.]+Exception)(?::.*)?$') |
        ForEach-Object { $_.Groups['name'].Value } | Group-Object | Sort-Object Count -Descending)
    foreach ($group in $exceptionGroups | Select-Object -First 8) {
        if ($group.Name -in $covered -or $group.Count -lt 3) { continue }
        Add-Finding $findings (New-Finding -Id ('unknown-' + $group.Name.ToLowerInvariant()) `
            -RuleId 'exception.unclassified' -Severity Warning -Category 'Unknown' `
            -Title "重复异常：$($group.Name)" `
            -Description '未命中安全修复规则，已按异常类型归并；不会猜测修复。' `
            -Count $group.Count -Evidence $group.Name)
    }

    Add-VersionFindings -Findings $findings -LogText $LogText
    return $findings
}

function Save-Findings {
    param([object[]]$Findings)
    Save-JsonFile -Path (Join-Path $script:RunRoot 'findings.json') -Value @($Findings)
}

function Get-ExistingActions {
    $path = Join-Path $script:RunRoot 'actions.json'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return @() }
    try { return Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { return @() }
}

function Invoke-FindingActions {
    param([object[]]$Findings, [string[]]$SelectedActionIds)
    $running = @(Get-TargetProcesses)
    if ($running.Count -gt 0) { throw 'Close the selected Koikatu instance before applying repairs.' }
    $records = [Collections.Generic.List[object]]::new()
    foreach ($existing in Get-ExistingActions) { $records.Add($existing) }
    $modRoots = @(Get-ModRoots)

    foreach ($finding in $Findings) {
        if (-not $finding.canApply -or -not $finding.actionId -or $finding.actionId -notin $SelectedActionIds) {
            continue
        }
        $action = $finding.actionData
        if (-not $action) { continue }
        if ($action.type -eq 'PatchText') {
            $path = Assert-SafeGamePath -Path ([string]$action.path) -AdditionalRoots $modRoots
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Patch target is missing: $path" }
            $raw = [IO.File]::ReadAllText($path)
            $expected = [string]$action.expected
            if ([regex]::Matches($raw, [regex]::Escape($expected)).Count -ne 1) {
                throw "Patch precondition failed for $path"
            }
            $backupDirectory = Join-Path $script:RunRoot (Join-Path 'backup' ([string]$finding.actionId))
            New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
            $backupPath = Join-Path $backupDirectory (Split-Path -Leaf $path)
            if (Test-Path -LiteralPath $backupPath) { throw "Backup already exists: $backupPath" }
            Copy-Item -LiteralPath $path -Destination $backupPath
            $beforeHash = Get-Sha256 $path
            $updated = $raw.Replace($expected, [string]$action.replacement)
            [IO.File]::WriteAllText($path, $updated, [Text.UTF8Encoding]::new($false))
            $records.Add([pscustomobject][ordered]@{
                actionId = [string]$finding.actionId
                type = 'ModifiedFile'
                originalPath = $path
                backupPath = $backupPath
                quarantinePath = $null
                sha256Before = $beforeHash
                sha256After = Get-Sha256 $path
                sizeBytes = (Get-Item -LiteralPath $path).Length
                appliedAt = (Get-Date).ToString('o')
                restoredAt = $null
            })
        } elseif ($action.type -eq 'MoveManyToQuarantine') {
            $category = [string]$action.category
            $index = 0
            foreach ($sourceValue in @($action.paths)) {
                $source = Assert-SafeGamePath -Path ([string]$sourceValue) -AdditionalRoots $modRoots
                if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { continue }
                $index++
                $rootMatch = @($modRoots | Where-Object { Test-PathWithin -Path $source -Root $_ } |
                    Select-Object -First 1)
                $relative = if ($rootMatch.Count -gt 0) {
                    $source.Substring($rootMatch[0].TrimEnd('\').Length).TrimStart('\')
                } else {
                    Split-Path -Leaf $source
                }
                $destination = Join-Path $script:RunRoot (Join-Path 'quarantine' (Join-Path $category $relative))
                if (Test-Path -LiteralPath $destination) {
                    throw "Quarantine destination already exists: $destination"
                }
                New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
                $beforeHash = Get-Sha256 $source
                $size = (Get-Item -LiteralPath $source).Length
                Move-Item -LiteralPath $source -Destination $destination
                $records.Add([pscustomobject][ordered]@{
                    actionId = [string]$finding.actionId
                    type = 'MovedFile'
                    originalPath = $source
                    backupPath = $null
                    quarantinePath = $destination
                    sha256Before = $beforeHash
                    sha256After = $beforeHash
                    sizeBytes = $size
                    appliedAt = (Get-Date).ToString('o')
                    restoredAt = $null
                })
            }
        } else {
            throw "Unsupported allow-listed action type: $($action.type)"
        }
    }
    Save-JsonFile -Path (Join-Path $script:RunRoot 'actions.json') -Value @($records)
    return @($records)
}

function Get-OnlineReleaseReport {
    if ($SkipOnlineCheck) { return @() }
    $sourcePath = Join-Path $script:MaintenanceRoot 'maintenance-sources.json'
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) { return @() }
    $cachePath = Join-Path $script:ProfilesRoot 'online-cache.json'
    if (Test-Path -LiteralPath $cachePath -PathType Leaf) {
        try {
            $cache = Get-Content -LiteralPath $cachePath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ((Get-Date) - [datetime]$cache.generatedAt -lt [timespan]::FromHours(24)) {
                return @($cache.releases)
            }
        } catch {}
    }
    $sources = Get-Content -LiteralPath $sourcePath -Raw -Encoding UTF8 | ConvertFrom-Json
    $headers = @{ 'User-Agent' = 'Koikatu-OneStop-Manager'; 'Accept' = 'application/vnd.github+json' }
    $rows = [Collections.Generic.List[object]]::new()
    foreach ($repository in $sources.officialRepositories) {
        try {
            $release = Invoke-RestMethod -Headers $headers `
                -Uri ("https://api.github.com/repos/" + $repository.repo + "/releases/latest") `
                -TimeoutSec 5
            $rows.Add([pscustomobject][ordered]@{
                name = [string]$repository.name
                repository = [string]$repository.repo
                latestTag = [string]$release.tag_name
                published = [string]$release.published_at
                url = [string]$release.html_url
                error = $null
            })
        } catch {
            $rows.Add([pscustomobject][ordered]@{
                name = [string]$repository.name
                repository = [string]$repository.repo
                latestTag = $null
                published = $null
                url = $null
                error = $_.Exception.Message
            })
        }
    }
    Save-JsonFile -Path $cachePath -Value ([ordered]@{
        schemaVersion = 1
        generatedAt = (Get-Date).ToString('o')
        releases = @($rows)
    })
    return @($rows)
}

function Save-RunReport {
    param(
        [object[]]$Findings,
        [string]$Status,
        [object[]]$Actions = @(),
        [object[]]$OnlineReleases = @()
    )
    $critical = @($Findings | Where-Object severity -eq 'Critical').Count
    $warnings = @($Findings | Where-Object severity -eq 'Warning').Count
    $applied = @($Actions | Where-Object { -not $_.restoredAt }).Count
    $reportPath = Join-Path $script:RunRoot 'report.json'
    $runRecordPath = Join-Path $script:RunRoot 'run-record.json'
    $startedAt = $script:StartedAt.ToString('o')
    if (Test-Path -LiteralPath $runRecordPath -PathType Leaf) {
        try {
            $existingRecord = Get-Content -LiteralPath $runRecordPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($existingRecord.startedAt) { $startedAt = [string]$existingRecord.startedAt }
        } catch {
            # A malformed old record must not prevent the current report from being written.
        }
    }
    $completedAt = (Get-Date).ToString('o')
    $report = [ordered]@{
        schemaVersion = 1
        runId = $RunId
        instance = $Instance
        application = $App
        mode = $Mode
        repairMode = $RepairMode
        startedAt = $startedAt
        completedAt = $completedAt
        status = $Status
        gameRoot = $script:GameRoot
        exitCode = $ExitCode
        durationSeconds = $DurationSeconds
        criticalCount = $critical
        warningCount = $warnings
        appliedCount = $applied
        findings = @($Findings)
        actions = @($Actions)
        onlineReleases = @($OnlineReleases)
    }
    Save-JsonFile -Path $reportPath -Value $report
    $runRecord = [ordered]@{
        schemaVersion = 1
        runId = $RunId
        instance = $Instance
        application = $App
        startedAt = $startedAt
        completedAt = $completedAt
        status = $Status
        criticalCount = $critical
        warningCount = $warnings
        appliedCount = $applied
        reportPath = $reportPath
    }
    Save-JsonFile -Path $runRecordPath -Value $runRecord
    $summary = @(
        "Koikatu 一站式管理器报告",
        "RunId: $RunId",
        "实例: $Instance / $App",
        "状态: $Status",
        "致命: $critical",
        "警告: $warnings",
        "已应用动作: $applied",
        "",
        "发现："
    ) + @($Findings | ForEach-Object { "[$($_.severity)] $($_.title) × $($_.count)" })
    $summary | Set-Content -LiteralPath (Join-Path $script:RunRoot 'report.txt') -Encoding UTF8
    return [pscustomobject]@{
        reportPath = $reportPath
        criticalCount = $critical
        warningCount = $warnings
        appliedCount = $applied
    }
}

function New-RunIdentifier {
    return ((Get-Date -Format 'yyyyMMdd_HHmmss') + '_' + ([guid]::NewGuid().ToString('N').Substring(0, 8)))
}

try {
    if (-not $RunId) {
        if ($Mode -in @('Apply', 'Postflight')) {
            throw "$Mode requires -RunId."
        }
        $RunId = New-RunIdentifier
        $script:RunRoot = Join-Path (Join-Path $script:ProfilesRoot $Instance) $RunId
    }
    if ($RunId -match '[\\/:*?"<>|]' -or $RunId.Contains('..')) {
        throw 'RunId contains invalid characters.'
    }
    $script:RunRoot = Join-Path (Join-Path $script:ProfilesRoot $Instance) $RunId
    New-Item -ItemType Directory -Path $script:RunRoot -Force | Out-Null
    Write-BackendEvent -Type 'status' -Data ([ordered]@{
        message = "正在执行 $Mode"
        runId = $RunId
        instance = $Instance
        application = $App
    })

    if ($Mode -in @('Scan', 'Preflight')) {
        $cursors = @(Get-LogCursors)
        Save-JsonFile -Path (Join-Path $script:RunRoot 'log-cursors.json') -Value $cursors
        $allFindings = [Collections.Generic.List[object]]::new()
        foreach ($finding in Get-PreflightFindings) {
            $allFindings.Add($finding)
            Write-BackendEvent -Type 'finding' -Data $finding
        }
        $logText = Get-CurrentLogText
        foreach ($finding in Get-DiagnosticFindings -LogText $logText) {
            $allFindings.Add($finding)
            Write-BackendEvent -Type 'finding' -Data $finding
        }
        Save-Findings -Findings @($allFindings)
        $actions = @()
        if ($Mode -eq 'Preflight' -and $RepairMode -eq 'Balanced' -and
            @($allFindings | Where-Object severity -eq 'Critical').Count -eq 0 -and
            @(Get-TargetProcesses).Count -eq 0) {
            $safeIds = @($allFindings | Where-Object {
                $_.canApply -and $_.risk -eq 'Low' -and $_.actionData.autoApplySafe
            } | ForEach-Object actionId)
            if ($safeIds.Count -gt 0) {
                $actions = @(Invoke-FindingActions -Findings @($allFindings) -SelectedActionIds $safeIds)
            }
        }
        $status = if ($Mode -eq 'Scan') {
            'Scanned'
        } elseif (@($allFindings | Where-Object severity -eq 'Critical').Count -gt 0) {
            'Blocked'
        } else {
            'Ready'
        }
        $reportInfo = Save-RunReport -Findings @($allFindings) -Status $status -Actions $actions
        Write-BackendEvent -Type 'complete' -Data ([ordered]@{
            runId = $RunId
            reportPath = $reportInfo.reportPath
            blocked = ($status -eq 'Blocked')
            criticalCount = $reportInfo.criticalCount
            warningCount = $reportInfo.warningCount
            appliedCount = $reportInfo.appliedCount
        })
    } elseif ($Mode -eq 'Apply') {
        $findingPath = Join-Path $script:RunRoot 'findings.json'
        if (-not (Test-Path -LiteralPath $findingPath -PathType Leaf)) {
            throw "Findings file is missing for run $RunId."
        }
        # Windows PowerShell 5 returns a JSON array as one Object[] value. Wrapping it
        # in @() creates a nested array and turns every property access into Object[].
        $findings = Get-Content -LiteralPath $findingPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $selected = @($ActionIds.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        if ($selected.Count -eq 0) { throw 'Apply requires at least one ActionId.' }
        $allowed = @(
            $findings |
                Where-Object { $_.canApply -and -not [string]::IsNullOrWhiteSpace([string]$_.actionId) } |
                ForEach-Object { [string]$_.actionId }
        )
        foreach ($id in $selected) {
            if ($id -notin $allowed) { throw "Action is not present or not applicable in this run: $id" }
        }
        $actions = @(Invoke-FindingActions -Findings $findings -SelectedActionIds $selected)
        Write-LogEvent -Message "已完成 $($actions.Count) 个受控文件动作。"
        $reportInfo = Save-RunReport -Findings $findings -Status 'RepairsApplied' -Actions $actions
        Write-BackendEvent -Type 'complete' -Data ([ordered]@{
            runId = $RunId
            reportPath = $reportInfo.reportPath
            blocked = $false
            criticalCount = $reportInfo.criticalCount
            warningCount = $reportInfo.warningCount
            appliedCount = $reportInfo.appliedCount
        })
    } elseif ($Mode -eq 'Postflight') {
        $findings = @(Get-DiagnosticFindings -LogText (Get-PostflightLogText))
        foreach ($finding in $findings) {
            Write-BackendEvent -Type 'finding' -Data $finding
        }
        Save-Findings -Findings $findings
        $actions = @(Get-ExistingActions)
        Write-LogEvent -Message '正在刷新官方版本报告。'
        $online = @(Get-OnlineReleaseReport)
        $status = if ($ExitCode -eq 0) { 'Completed' } else { 'GameOrLauncherFailed' }
        $reportInfo = Save-RunReport -Findings $findings -Status $status -Actions $actions -OnlineReleases $online
        Write-BackendEvent -Type 'complete' -Data ([ordered]@{
            runId = $RunId
            reportPath = $reportInfo.reportPath
            blocked = $false
            criticalCount = $reportInfo.criticalCount
            warningCount = $reportInfo.warningCount
            appliedCount = $reportInfo.appliedCount
        })
    }
} catch {
    Write-BackendEvent -Type 'error' -Data ([ordered]@{
        message = $_.Exception.Message
        detail = $_.ScriptStackTrace
        runId = $RunId
    })
    Write-BackendEvent -Type 'complete' -Data ([ordered]@{
        runId = $RunId
        reportPath = $null
        blocked = $true
        criticalCount = 1
        warningCount = 0
        appliedCount = 0
    })
    exit 1
}
