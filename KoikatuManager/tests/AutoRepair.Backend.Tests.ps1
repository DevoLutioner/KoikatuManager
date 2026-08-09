$ErrorActionPreference = 'Stop'
$maintenanceRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$backend = Join-Path $maintenanceRoot 'Invoke-KoikatuAutoRepair.ps1'
$restore = Join-Path $maintenanceRoot 'Restore-KoikatuAutoRepair.ps1'
$launcher = Join-Path $maintenanceRoot 'Start-KoikatuProfile.ps1'
$windowsPowerShell = Join-Path `
    ([Environment]::GetFolderPath([Environment+SpecialFolder]::System)) `
    'WindowsPowerShell\v1.0\powershell.exe'

function Get-TestSha256([string]$Path) {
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

Describe 'Koikatu auto-repair backend' {
    It 'has valid PowerShell syntax' {
        foreach ($path in @($backend, $restore, $launcher)) {
            $tokens = $null
            $errors = $null
            [void][Management.Automation.Language.Parser]::ParseFile(
                $path,
                [ref]$tokens,
                [ref]$errors)
            $errors.Count | Should Be 0
        }
    }

    It 'uses an extensible but path-safe instance id contract in every backend' {
        foreach ($path in @($backend, $restore, $launcher)) {
            $source = Get-Content -LiteralPath $path -Raw -Encoding UTF8
            $source | Should Match 'ValidatePattern'
            $source | Should Not Match 'ValidateSet\([^\r\n]*Legacy'
            $source | Should Match 'GameRoot is required for instance'
        }
    }

    foreach ($instance in @('Legacy', 'HF4')) {
        It "scans $instance without modifying fixture files" {
            $gameRoot = Join-Path $TestDrive ("Game-" + $instance)
            $libraryRoot = Join-Path $gameRoot 'BepInEx\plugins\Console\Lib'
            New-Item -ItemType Directory -Path $libraryRoot -Force | Out-Null
            Set-Content `
                -LiteralPath (Join-Path $libraryRoot 'vmdlib.py') `
                -Value '# public test fixture' `
                -Encoding UTF8
            Set-Content `
                -LiteralPath (Join-Path $libraryRoot 'mmddirector.py') `
                -Value '# public test fixture' `
                -Encoding UTF8
            $profilesRoot = Join-Path $TestDrive ("Profiles-" + $instance)
            $watched = @(
                (Join-Path $gameRoot 'BepInEx\plugins\Console\Lib\vmdlib.py'),
                (Join-Path $gameRoot 'BepInEx\plugins\Console\Lib\mmddirector.py')
            ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
            $before = @{}
            foreach ($path in $watched) {
                $before[$path] = Get-TestSha256 $path
            }

            $lines = @(& $windowsPowerShell -NoLogo -NoProfile -ExecutionPolicy Bypass -File $backend `
                -Mode Scan -Instance $instance -App Studio -RepairMode DetectOnly `
                -GameRoot $gameRoot -ProfilesRoot $profilesRoot `
                -SkipOnlineCheck -OutputFormat JsonLines)
            $events = @($lines | ForEach-Object { $_ | ConvertFrom-Json })
            @($events | Where-Object type -eq 'complete').Count | Should Be 1
            ($events | Where-Object type -eq 'complete').data.blocked | Should Be $false
            @($events | Where-Object type -eq 'finding').Count | Should BeGreaterThan 0

            foreach ($path in $watched) {
                (Get-TestSha256 $path) | Should Be $before[$path]
            }
        }
    }

    It 'accepts a safe custom instance id when an explicit game root is supplied' {
        $profilesRoot = Join-Path $TestDrive 'CustomProfiles'
        $gameRoot = Join-Path $TestDrive 'CustomGame'
        New-Item -ItemType Directory -Path $gameRoot -Force | Out-Null
        $lines = @(& $windowsPowerShell -NoLogo -NoProfile -ExecutionPolicy Bypass -File $backend `
            -Mode Scan -Instance 'pack-regression' -App Studio -RepairMode DetectOnly `
            -GameRoot $gameRoot -ProfilesRoot $profilesRoot `
            -SkipOnlineCheck -OutputFormat JsonLines)
        $events = @($lines | ForEach-Object { $_ | ConvertFrom-Json })

        @($events | Where-Object type -eq 'complete').Count | Should Be 1
        ($events | Where-Object type -eq 'status').data.instance | Should Be 'pack-regression'
        Test-Path -LiteralPath (Join-Path $profilesRoot 'pack-regression') |
            Should Be $true
    }

    It 'detects, patches and restores the VNGE Studio startup race' {
        $instance = 'pack-vnge-crash'
        $gameRoot = Join-Path $TestDrive 'VngeCrashGame'
        $profilesRoot = Join-Path $TestDrive 'VngeCrashProfiles'
        $libraryRoot = Join-Path $gameRoot 'BepInEx\plugins\Console\Lib'
        New-Item -ItemType Directory -Path $libraryRoot -Force | Out-Null
        $vngePath = Join-Path $libraryRoot 'vngameengine.py'
        @(
            'def studio_wait_for_load():',
            '    from System.Threading import Thread',
            '    for i in range(0,300):',
            '        Thread.Sleep(1000)',
            '        if SceneManager.GetActiveScene().name.lower() == "studio":',
            '            vngame_window_autogames_uni_1init()',
            '            return'
        ) | Set-Content -LiteralPath $vngePath -Encoding UTF8
        @(
            'Crash!!!',
            'Unity.Python.Modules.UtilityModule:clean_behaviors',
            'UnityEngine.Object:FindObjectsOfType<object> ()',
            'Unity.ConsoleK.BepInEx.ConsolePlugin:RunThread ()'
        ) | Set-Content -LiteralPath (Join-Path $gameRoot 'output_log.txt') -Encoding UTF8
        $originalHash = Get-TestSha256 $vngePath

        $scanLines = @(& $windowsPowerShell -NoLogo -NoProfile -ExecutionPolicy Bypass -File $backend `
            -Mode Scan -Instance $instance -App Studio -RepairMode DetectOnly `
            -GameRoot $gameRoot -ProfilesRoot $profilesRoot `
            -SkipOnlineCheck -OutputFormat JsonLines)
        $scanEvents = @($scanLines | ForEach-Object { $_ | ConvertFrom-Json })
        $runId = [string](($scanEvents | Where-Object type -eq 'status' | Select-Object -First 1).data.runId)
        $finding = $scanEvents | Where-Object {
            $_.type -eq 'finding' -and $_.data.ruleId -eq 'crash.vnge-background-unity-api'
        } | Select-Object -First 1
        $finding.data.canApply | Should Be $true
        $finding.data.actionId | Should Be 'patch-vnge-studio-startup-race'

        $applyLines = @(& $windowsPowerShell -NoLogo -NoProfile -ExecutionPolicy Bypass -File $backend `
            -Mode Apply -Instance $instance -App Studio -RunId $runId `
            -ActionIds 'patch-vnge-studio-startup-race' `
            -GameRoot $gameRoot -ProfilesRoot $profilesRoot `
            -SkipOnlineCheck -OutputFormat JsonLines)
        $applyEvents = @($applyLines | ForEach-Object { $_ | ConvertFrom-Json })
        ($applyEvents | Where-Object type -eq 'complete').data.appliedCount | Should Be 1
        [IO.File]::ReadAllText($vngePath) | Should Match 'Thread\.Sleep\(15000\)'
        (Get-TestSha256 $vngePath) | Should Not Be $originalHash

        $restoreLines = @(& $windowsPowerShell -NoLogo -NoProfile -ExecutionPolicy Bypass -File $restore `
            -Instance $instance -RunId $runId -ConfirmRestore `
            -GameRoot $gameRoot -ProfilesRoot $profilesRoot -OutputFormat JsonLines)
        $restoreEvents = @($restoreLines | ForEach-Object { $_ | ConvertFrom-Json })
        ($restoreEvents | Where-Object type -eq 'complete').data.restoredCount | Should Be 1
        (Get-TestSha256 $vngePath) | Should Be $originalHash
    }
}
