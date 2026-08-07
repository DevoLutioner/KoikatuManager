param(
    [string]$InstanceRoot,

    [string]$SharedRoot,

    [string]$ManifestRoot = '',

    [switch]$Force,

    [switch]$Restore
)

$ErrorActionPreference = 'Stop'

function Assert-NoGameProcess {
    param([string]$RootPath)
    $root = [IO.Path]::GetFullPath($RootPath).TrimEnd('\') + '\'
    $running = @()
    foreach ($name in @('Koikatu', 'KoikatuVR', 'CharaStudio', 'InitSetting', 'InitSettingCN')) {
        foreach ($proc in (Get-Process -Name $name -ErrorAction SilentlyContinue)) {
            try { $path = $proc.Path } catch { $path = '' }
            if ($path -and $path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
                $running += [pscustomobject]@{ Name = $name; Id = $proc.Id; Path = $path }
            }
        }
    }
    if ($running.Count -gt 0) {
        throw "Game processes are still running from $RootPath; stop them before linking UserData."
    }
}

if ([string]::IsNullOrWhiteSpace($InstanceRoot)) {
    throw "InstanceRoot is required."
}
$instanceRoot = [IO.Path]::GetFullPath($InstanceRoot).TrimEnd('\')
if (-not (Test-Path -LiteralPath $instanceRoot -PathType Container)) {
    throw "Instance root does not exist: $instanceRoot"
}
if ([string]::IsNullOrWhiteSpace($ManifestRoot)) {
    $profileRoot = $env:KOIKATU_PROFILE_ROOT
    if ([string]::IsNullOrWhiteSpace($profileRoot)) {
        $profileRoot = Join-Path $env:LOCALAPPDATA 'KoikatuManager\Data\InstanceLinks'
    }
    $ManifestRoot = Join-Path $profileRoot (Split-Path -Leaf $instanceRoot)
}

Assert-NoGameProcess -RootPath $instanceRoot

$linkNames = @('chara', 'coordinate', 'studio\scene', 'studio\pose')
$manifestPath = Join-Path $ManifestRoot 'profile-links-manifest.json'

if ($Restore) {
    $existingManifest = $null
    if (Test-Path -LiteralPath $manifestPath) {
        try { $existingManifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json } catch { $existingManifest = $null }
    }
    foreach ($name in $linkNames) {
        $link = [IO.Path]::GetFullPath((Join-Path $instanceRoot ("UserData\" + $name))).TrimEnd('\')
        if (Test-Path -LiteralPath $link) {
            $existing = Get-Item -LiteralPath $link -Force
            $isReparse = ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0
            if ($isReparse) {
                [IO.Directory]::Delete($link, $false)
                Write-Host "Removed link: $link"
            }
        }
        $preserved = $null
        if ($existingManifest) {
            $known = @($existingManifest.Links | Where-Object { [string]$_.Name -eq $name } | Select-Object -First 1)
            if ($known.Count -gt 0 -and $known[0].PreservedPath -and
                (Test-Path -LiteralPath ([string]$known[0].PreservedPath) -PathType Container)) {
                $preserved = [string]$known[0].PreservedPath
            }
        }
        if (-not $preserved) {
            $preservedParent = Join-Path $instanceRoot 'Backup\PreservedUserData'
            if (Test-Path -LiteralPath $preservedParent -PathType Container) {
                $newest = Get-ChildItem -LiteralPath $preservedParent -Directory -Force -ErrorAction SilentlyContinue |
                    Sort-Object Name -Descending |
                    Select-Object -First 1
                if ($newest) {
                    $candidate = Join-Path $newest.FullName $name
                    if (Test-Path -LiteralPath $candidate -PathType Container) {
                        $preserved = $candidate
                    }
                }
            }
        }
        if ($preserved) {
            Move-Item -LiteralPath $preserved -Destination $link
            Write-Host "Restored: $link"
        }
    }
    if ($existingManifest) {
        $updated = [ordered]@{}
        foreach ($property in $existingManifest.PSObject.Properties) {
            $updated[$property.Name] = $property.Value
        }
        $updated.Status = 'Restored'
        $updated.RestoredAt = (Get-Date).ToString('o')
        New-Item -ItemType Directory -Path $ManifestRoot -Force | Out-Null
        $updated | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        Write-Host "Manifest updated: $manifestPath"
    }
    exit 0
}

if ([string]::IsNullOrWhiteSpace($SharedRoot)) {
    throw "SharedRoot is required unless -Restore is specified."
}
$sharedRoot = [IO.Path]::GetFullPath($SharedRoot).TrimEnd('\')
if ($instanceRoot.Equals($sharedRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "InstanceRoot and SharedRoot must be different."
}
if (-not (Test-Path -LiteralPath $sharedRoot -PathType Container)) {
    throw "Shared root does not exist: $sharedRoot"
}

$timestamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$backupRoot = Join-Path $instanceRoot "Backup\PreservedUserData\$timestamp"
$links = @(
    @{
        Name       = 'chara'
        LinkPath   = "$instanceRoot\UserData\chara"
        TargetPath = "$sharedRoot\UserData\chara"
        Preserved  = "$backupRoot\chara"
    },
    @{
        Name       = 'coordinate'
        LinkPath   = "$instanceRoot\UserData\coordinate"
        TargetPath = "$sharedRoot\UserData\coordinate"
        Preserved  = "$backupRoot\coordinate"
    },
    @{
        Name       = 'studio\scene'
        LinkPath   = "$instanceRoot\UserData\studio\scene"
        TargetPath = "$sharedRoot\UserData\studio\scene"
        Preserved  = "$backupRoot\studio\scene"
    },
    @{
        Name       = 'studio\pose'
        LinkPath   = "$instanceRoot\UserData\studio\pose"
        TargetPath = "$sharedRoot\UserData\studio\pose"
        Preserved  = "$backupRoot\studio\pose"
    }
)

$createdLinks = @()
$moved = @()
$existingManifest = $null
if (Test-Path -LiteralPath $manifestPath) {
    try {
        $existingManifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    }
    catch {
        $existingManifest = $null
    }
}
$existingBackupRoot = $null
if ($existingManifest -and $existingManifest.BackupRoot -and
    (Test-Path -LiteralPath ([string]$existingManifest.BackupRoot) -PathType Container)) {
    $existingBackupRoot = [string]$existingManifest.BackupRoot
}
if (-not $existingBackupRoot) {
    $preservedParent = Join-Path $instanceRoot 'Backup\PreservedUserData'
    if (Test-Path -LiteralPath $preservedParent -PathType Container) {
        $newest = Get-ChildItem -LiteralPath $preservedParent -Directory -Force -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            Select-Object -First 1
        if ($newest) {
            $existingBackupRoot = $newest.FullName
        }
    }
}
try {
    foreach ($item in $links) {
        $link = [IO.Path]::GetFullPath($item.LinkPath).TrimEnd('\')
        $target = [IO.Path]::GetFullPath($item.TargetPath).TrimEnd('\')
        $preserved = [IO.Path]::GetFullPath($item.Preserved).TrimEnd('\')
        if (-not (Test-Path -LiteralPath $target -PathType Container)) {
            throw "Link target does not exist: $target"
        }

        if (Test-Path -LiteralPath $link) {
            $existing = Get-Item -LiteralPath $link -Force
            $isReparse = ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0
            if ($isReparse) {
                Write-Host "Already linked, skipped: $link -> $($existing.Target)"
                if ($existingManifest) {
                    $known = @($existingManifest.Links | Where-Object {
                        [string]$_.Name -eq [string]$item.Name
                    } | Select-Object -First 1)
                    if ($known.Count -gt 0 -and $known[0].PreservedPath -and
                        (Test-Path -LiteralPath ([string]$known[0].PreservedPath) -PathType Container)) {
                        $item.Preserved = [string]$known[0].PreservedPath
                    } elseif ($existingBackupRoot) {
                        $item.Preserved = Join-Path $existingBackupRoot $item.Name
                    }
                }
                continue
            }
            if (-not $Force) {
                throw "Link path contains a real directory and -Force was not specified: $link"
            }
            $destinationParent = Split-Path -Parent $preserved
            New-Item -ItemType Directory -Path $destinationParent -Force | Out-Null
            Move-Item -LiteralPath $link -Destination $preserved
            $moved += [pscustomobject]@{ Link = $link; Preserved = $preserved }
            Write-Host "Preserved: $link -> $preserved"
        }

        New-Item -ItemType Junction -Path $link -Target $target | Out-Null
        $createdLinks += [pscustomobject]@{ Link = $link; Target = $target }
        Write-Host "Linked: $link -> $target"
    }

    $effectiveBackupRoot = $backupRoot
    if ($moved.Count -eq 0 -and $existingBackupRoot) {
        $effectiveBackupRoot = $existingBackupRoot
    }
    $manifest = [ordered]@{
        Status       = 'Applied'
        AppliedAt    = (Get-Date).ToString('o')
        InstanceRoot = $instanceRoot
        SharedRoot   = $sharedRoot
        BackupRoot   = $effectiveBackupRoot
        Links        = @($links | ForEach-Object {
            [ordered]@{
                Name          = $_.Name
                LinkPath      = $_.LinkPath
                TargetPath    = $_.TargetPath
                PreservedPath = $_.Preserved
            }
        })
    }
    New-Item -ItemType Directory -Path $ManifestRoot -Force | Out-Null
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    Write-Host "Manifest written: $manifestPath"
    Write-Host "Backup root: $backupRoot"
    exit 0
}
catch {
    Write-Host ('Error: ' + $_.Exception.Message)
    Write-Host 'Rolling back...'
    for ($index = $createdLinks.Count - 1; $index -ge 0; $index--) {
        $created = $createdLinks[$index]
        $existing = Get-Item -LiteralPath $created.Link -Force -ErrorAction SilentlyContinue
        if ($existing -and (($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            [IO.Directory]::Delete($created.Link, $false)
            Write-Host "Removed link: $($created.Link)"
        }
    }
    for ($index = $moved.Count - 1; $index -ge 0; $index--) {
        $item = $moved[$index]
        if (Test-Path -LiteralPath $item.Preserved) {
            Move-Item -LiteralPath $item.Preserved -Destination $item.Link
            Write-Host "Restored: $($item.Link)"
        }
    }
    exit 1
}
