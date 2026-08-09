param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')]
    [string]$Instance,

    [Parameter(Mandatory = $true)]
    [string]$RunId,

    [switch]$ConfirmRestore,

    [string]$GameRoot = '',
    [string]$ProfilesRoot = '',

    [ValidateSet('JsonLines')]
    [string]$OutputFormat = 'JsonLines'
)

$ErrorActionPreference = 'Stop'
$schemaVersion = 1
$profilesRoot = if ([string]::IsNullOrWhiteSpace($ProfilesRoot)) {
    Join-Path `
        ([Environment]::GetFolderPath(
            [Environment+SpecialFolder]::LocalApplicationData)) `
        'KoikatuManager\Data\AutoRepair'
} else {
    [IO.Path]::GetFullPath($ProfilesRoot)
}
$gameRoot = if ([string]::IsNullOrWhiteSpace($GameRoot)) {
    throw "GameRoot is required for instance '$Instance'."
} else {
    [IO.Path]::GetFullPath($GameRoot)
}
$runRoot = Join-Path (Join-Path $profilesRoot $Instance) $RunId

function Write-BackendEvent {
    param([string]$Type, [object]$Data)
    Write-Output ([ordered]@{
        schemaVersion = $schemaVersion
        type = $Type
        timestamp = (Get-Date).ToString('o')
        data = $Data
    } | ConvertTo-Json -Depth 10 -Compress)
}

function Get-Sha256([string]$Path) {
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

function Test-PathWithin([string]$Path, [string]$Root) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    $fullRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    return $fullPath.Equals($fullRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $fullPath.StartsWith($fullRoot + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Assert-RestorePath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (-not (Test-PathWithin $full $gameRoot)) { throw "Restore path is outside the game root: $full" }
    if (Test-PathWithin $full (Join-Path $gameRoot 'UserData')) {
        throw "UserData cannot be restored by the repair backend: $full"
    }
    return $full
}

try {
    if (-not $ConfirmRestore) { throw 'Restore requires -ConfirmRestore.' }
    if ($RunId -match '[\\/:*?"<>|]' -or $RunId.Contains('..')) { throw 'Invalid RunId.' }
    $actionsPath = Join-Path $runRoot 'actions.json'
    if (-not (Test-Path -LiteralPath $actionsPath -PathType Leaf)) {
        throw "No repair actions are recorded for run $RunId."
    }
    $running = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $_.ProcessName -in @('Koikatu', 'KoikatuVR', 'CharaStudio', 'InitSetting', 'InitSettingCN')
    })
    if ($running.Count -gt 0) { throw 'Close all Koikatu applications before restoring.' }
    # Windows PowerShell 5 already returns a JSON array as Object[]. Wrapping the
    # result in @() creates a nested array and breaks per-action property access.
    $actions = Get-Content -LiteralPath $actionsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $pending = @($actions | Where-Object { -not $_.restoredAt })
    $findingsPath = Join-Path $runRoot 'findings.json'
    $findings = if (Test-Path -LiteralPath $findingsPath -PathType Leaf) {
        Get-Content -LiteralPath $findingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } else {
        @()
    }

    foreach ($action in $pending) {
        $original = Assert-RestorePath ([string]$action.originalPath)
        if ($action.type -eq 'ModifiedFile') {
            if (-not (Test-Path -LiteralPath $action.backupPath -PathType Leaf)) {
                throw "Backup is missing: $($action.backupPath)"
            }
            if (-not (Test-Path -LiteralPath $original -PathType Leaf)) {
                throw "Modified target is missing: $original"
            }
            if ((Get-Sha256 $original) -ne [string]$action.sha256After) {
                $finding = $findings |
                    Where-Object { [string]$_.actionId -eq [string]$action.actionId } |
                    Select-Object -First 1
                $patch = $finding.actionData
                $semanticMatch = $false
                if ($patch -and [string]$patch.type -eq 'PatchText') {
                    $currentText = [IO.File]::ReadAllText($original)
                    $backupText = [IO.File]::ReadAllText([string]$action.backupPath)
                    $replacement = [string]$patch.replacement
                    $expected = [string]$patch.expected
                    if (-not [string]::IsNullOrEmpty($replacement) -and
                        [regex]::Matches(
                            $currentText,
                            [regex]::Escape($replacement)).Count -eq 1) {
                        $semanticMatch = $currentText.Replace($replacement, $expected) -ceq $backupText
                    }
                }
                if (-not $semanticMatch) {
                    throw "Modified target changed after repair; refusing overwrite: $original"
                }
            }
        } elseif ($action.type -eq 'MovedFile') {
            if (-not (Test-Path -LiteralPath $action.quarantinePath -PathType Leaf)) {
                throw "Quarantined file is missing: $($action.quarantinePath)"
            }
            if (Test-Path -LiteralPath $original) {
                throw "Restore target already exists; refusing overwrite: $original"
            }
            if ((Get-Sha256 ([string]$action.quarantinePath)) -ne [string]$action.sha256Before) {
                throw "Quarantined file hash changed: $($action.quarantinePath)"
            }
        } else {
            throw "Unsupported recorded action type: $($action.type)"
        }
    }

    for ($actionIndex = $pending.Count - 1; $actionIndex -ge 0; $actionIndex--) {
        $action = $pending[$actionIndex]
        $original = [string]$action.originalPath
        New-Item -ItemType Directory -Path (Split-Path -Parent $original) -Force | Out-Null
        if ($action.type -eq 'ModifiedFile') {
            Copy-Item -LiteralPath $action.backupPath -Destination $original -Force
        } else {
            Move-Item -LiteralPath $action.quarantinePath -Destination $original
        }
        $action.restoredAt = (Get-Date).ToString('o')
        Write-BackendEvent -Type 'log' -Data ([ordered]@{
            level = 'info'
            message = "已恢复：$original"
        })
    }
    $actions | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $actionsPath -Encoding UTF8
    $restoredAt = (Get-Date).ToString('o')
    $runRecordPath = Join-Path $runRoot 'run-record.json'
    if (Test-Path -LiteralPath $runRecordPath -PathType Leaf) {
        $runRecord = Get-Content -LiteralPath $runRecordPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $runRecord.status = 'Restored'
        $runRecord.completedAt = $restoredAt
        $runRecord.appliedCount = 0
        $runRecord | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $runRecordPath -Encoding UTF8
    }
    $reportPath = Join-Path $runRoot 'report.json'
    if (Test-Path -LiteralPath $reportPath -PathType Leaf) {
        $report = Get-Content -LiteralPath $reportPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $report.status = 'Restored'
        $report.completedAt = $restoredAt
        $report.appliedCount = 0
        $report.actions = @($actions)
        $report | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $reportPath -Encoding UTF8
    }
    Write-BackendEvent -Type 'complete' -Data ([ordered]@{
        runId = $RunId
        reportPath = $reportPath
        blocked = $false
        restoredCount = $pending.Count
    })
} catch {
    Write-BackendEvent -Type 'error' -Data ([ordered]@{
        message = $_.Exception.Message
        runId = $RunId
    })
    Write-BackendEvent -Type 'complete' -Data ([ordered]@{
        runId = $RunId
        reportPath = $null
        blocked = $true
        restoredCount = 0
    })
    exit 1
}
