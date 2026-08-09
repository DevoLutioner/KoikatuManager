param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$SkipTests,

    [string]$BridgeGameRoot = '',

    [string]$PublishDirectory = '',

    [string]$ArchivePath = '',

    [string]$SourceArchivePath = '',

    [switch]$SkipSourceArchive,

    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$version = '3.8.0'
$runtime = 'win-x64'
$solutionRoot = Join-Path $PSScriptRoot 'KoikatuManager'
$solution = Join-Path $solutionRoot 'KoikatuManager.sln'
$appProject = Join-Path $solutionRoot 'src\KoikatuManager.App\KoikatuManager.App.csproj'
$testProject = Join-Path $solutionRoot 'tests\KoikatuManager.Tests\KoikatuManager.Tests.csproj'
$bridgeSource = Join-Path $solutionRoot 'bridge\KoikatuManager.Bridge\BridgePlugin.cs'
$bridgeOutputDirectory = Join-Path $solutionRoot 'bridge\KoikatuManager.Bridge\bin'
$bridgeOutput = Join-Path $bridgeOutputDirectory 'KoikatuManager.Bridge.dll'
$frameworkCompiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v3.5\csc.exe'
$auditScript = Join-Path $PSScriptRoot 'Test-PublicRelease.ps1'
$distRoot = Join-Path $PSScriptRoot 'dist'

if ([string]::IsNullOrWhiteSpace($BridgeGameRoot)) {
    $BridgeGameRoot = $env:KOIKATU_BUILD_GAME_ROOT
}
if ([string]::IsNullOrWhiteSpace($BridgeGameRoot)) {
    throw 'BridgeGameRoot is required. Pass -BridgeGameRoot or set KOIKATU_BUILD_GAME_ROOT.'
}
if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
    $PublishDirectory = Join-Path $distRoot "KoikatuManager-$version-$runtime"
}
if ([string]::IsNullOrWhiteSpace($ArchivePath)) {
    $ArchivePath = Join-Path $distRoot "KoikatuManager-$version-$runtime.zip"
}
if ([string]::IsNullOrWhiteSpace($SourceArchivePath)) {
    $SourceArchivePath = Join-Path $distRoot "KoikatuManager-$version-source.zip"
}

$resolvedBridgeRoot = [IO.Path]::GetFullPath($BridgeGameRoot).TrimEnd('\')
$resolvedPublishDirectory = [IO.Path]::GetFullPath($PublishDirectory).TrimEnd('\')
$resolvedArchivePath = [IO.Path]::GetFullPath($ArchivePath)
$resolvedSourceArchivePath = [IO.Path]::GetFullPath($SourceArchivePath)
$bepInExReference = Join-Path $resolvedBridgeRoot 'BepInEx\core\BepInEx.dll'
$harmonyReference = Join-Path $resolvedBridgeRoot 'BepInEx\core\0Harmony.dll'
$unityReference = Join-Path $resolvedBridgeRoot 'Koikatu_Data\Managed\UnityEngine.dll'
$forbiddenBuildMarkers = @(
    [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\'),
    $resolvedBridgeRoot,
    [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique

function Get-Sha256([string]$Path) {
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

function Assert-SafeDirectoryTarget([string]$Path) {
    $resolved = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $root = [IO.Path]::GetPathRoot($resolved).TrimEnd('\')
    $forbidden = @(
        $root,
        [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\'),
        [IO.Path]::GetFullPath($solutionRoot).TrimEnd('\'),
        $resolvedBridgeRoot
    )
    if ($forbidden -contains $resolved) {
        throw "Refusing unsafe directory target: $resolved"
    }
}

function Remove-ExistingFile([string]$Path, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }
    if (-not $Force) {
        throw "$Label already exists. Use -Force to replace it: $Path"
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Label target is not a file: $Path"
    }
    Remove-Item -LiteralPath $Path -Force
}

function Copy-PublicSourceFile(
    [string]$SourceRoot,
    [string]$SourcePath,
    [string]$DestinationRoot) {
    $resolvedSource = [IO.Path]::GetFullPath($SourcePath)
    $resolvedRoot = [IO.Path]::GetFullPath($SourceRoot).TrimEnd('\')
    if (-not $resolvedSource.StartsWith(
            $resolvedRoot + '\',
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Source file is outside its declared root: $resolvedSource"
    }
    $relative = $resolvedSource.Substring($resolvedRoot.Length).TrimStart('\')
    $destination = Join-Path $DestinationRoot $relative
    $parent = Split-Path -Parent $destination
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    Copy-Item -LiteralPath $resolvedSource -Destination $destination -Force
}

if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) {
    throw '.NET 8 SDK is required to build KoikatuManager.'
}
foreach ($requiredPath in @(
    $solution,
    $bridgeSource,
    $frameworkCompiler,
    $auditScript,
    $bepInExReference,
    $harmonyReference,
    $unityReference
)) {
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "Build dependency is missing: $requiredPath"
    }
}

Assert-SafeDirectoryTarget $resolvedPublishDirectory
if (Test-Path -LiteralPath $resolvedPublishDirectory) {
    if (-not $Force) {
        throw "Publish directory already exists. Use -Force to replace it: $resolvedPublishDirectory"
    }
    if (-not (Test-Path -LiteralPath $resolvedPublishDirectory -PathType Container)) {
        throw "Publish target is not a directory: $resolvedPublishDirectory"
    }
    Remove-Item -LiteralPath $resolvedPublishDirectory -Recurse -Force
}
Remove-ExistingFile $resolvedArchivePath 'Archive'
Remove-ExistingFile ($resolvedArchivePath + '.sha256') 'Archive checksum'
if (-not $SkipSourceArchive) {
    Remove-ExistingFile $resolvedSourceArchivePath 'Source archive'
    Remove-ExistingFile ($resolvedSourceArchivePath + '.sha256') 'Source archive checksum'
}

$temporaryRoot = Join-Path `
    ([IO.Path]::GetTempPath()) `
    ('KoikatuManager-PublicBuild-' + [Guid]::NewGuid().ToString('N'))
$stagingDirectory = Join-Path $temporaryRoot 'release'
$sourceStagingDirectory = Join-Path $temporaryRoot "KoikatuManager-$version-source"
New-Item -ItemType Directory -Path $stagingDirectory -Force | Out-Null

try {
    New-Item -ItemType Directory -Path $bridgeOutputDirectory -Force | Out-Null
    & $frameworkCompiler /nologo /target:library /optimize+ `
        "/out:$bridgeOutput" `
        "/reference:$bepInExReference" `
        "/reference:$harmonyReference" `
        "/reference:$unityReference" `
        $bridgeSource
    if ($LASTEXITCODE -ne 0) { throw 'BepInEx bridge build failed.' }

    & dotnet.exe build $solution `
        -c $Configuration `
        -p:Platform=x64 `
        -p:RestoreLockedMode=true
    if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }

    if (-not $SkipTests) {
        $previousLegacyRoot = $env:KOIKATU_LEGACY_ROOT
        $previousHf4Root = $env:KOIKATU_HF4_ROOT
        $previousProfileRoot = $env:KOIKATU_PROFILE_ROOT
        try {
            $env:KOIKATU_LEGACY_ROOT = $resolvedBridgeRoot
            $env:KOIKATU_HF4_ROOT = $resolvedBridgeRoot
            $env:KOIKATU_PROFILE_ROOT = Join-Path $temporaryRoot 'contract-test-profile'
            & dotnet.exe run --project $testProject -c $Configuration --no-build
            if ($LASTEXITCODE -ne 0) { throw 'Manager contract tests failed.' }
        }
        finally {
            $env:KOIKATU_LEGACY_ROOT = $previousLegacyRoot
            $env:KOIKATU_HF4_ROOT = $previousHf4Root
            $env:KOIKATU_PROFILE_ROOT = $previousProfileRoot
        }

        $pester = Get-Module -ListAvailable Pester |
            Sort-Object Version -Descending |
            Select-Object -First 1
        if (-not $pester) {
            throw 'Pester is required for the public release test gate.'
        }
        Import-Module $pester.Path
        $result = Invoke-Pester `
            -Script (Join-Path $solutionRoot 'tests\AutoRepair.Backend.Tests.ps1') `
            -PassThru
        if ($result.FailedCount -gt 0) {
            throw 'PowerShell backend tests failed.'
        }
    }

    & dotnet.exe publish $appProject `
        -c $Configuration `
        -r $runtime `
        --no-restore `
        --self-contained true `
        -p:Platform=x64 `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -o $stagingDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }

    $toolsDirectory = Join-Path $stagingDirectory 'Tools'
    New-Item -ItemType Directory -Path $toolsDirectory -Force | Out-Null
    foreach ($toolName in @(
        'Invoke-KoikatuAutoRepair.ps1',
        'Restore-KoikatuAutoRepair.ps1',
        'Start-KoikatuProfile.ps1',
        'Sync-KoikatuSharedUserData.ps1',
        'maintenance-sources.json'
    )) {
        Copy-Item `
            -LiteralPath (Join-Path $PSScriptRoot $toolName) `
            -Destination (Join-Path $toolsDirectory $toolName) `
            -Force
    }
    Copy-Item `
        -LiteralPath $bridgeOutput `
        -Destination (Join-Path $toolsDirectory 'KoikatuManager.Bridge.dll') `
        -Force
    Copy-Item `
        -LiteralPath (Join-Path $solutionRoot 'packaging\PUBLIC-README.zh-CN.txt') `
        -Destination (Join-Path $stagingDirectory 'README.zh-CN.txt') `
        -Force
    Copy-Item `
        -LiteralPath (Join-Path $PSScriptRoot 'CHANGELOG.zh-CN.md') `
        -Destination (Join-Path $stagingDirectory 'CHANGELOG.zh-CN.md') `
        -Force

    $executable = Join-Path $stagingDirectory 'KoikatuManager.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw "Published executable is missing: $executable"
    }

    $releaseManifestPath = Join-Path $stagingDirectory 'release-manifest.json'
    $payloadFiles = Get-ChildItem -LiteralPath $stagingDirectory -Recurse -File |
        Where-Object { $_.FullName -ne $releaseManifestPath } |
        Sort-Object FullName
    $manifest = [ordered]@{
        schemaVersion = 2
        product = 'KoikatuManager'
        version = $version
        runtime = $runtime
        selfContained = $true
        distributionMode = 'installed'
        dataStorage = '%LOCALAPPDATA%\KoikatuManager\Data'
        includesUserData = $false
        generatedAt = (Get-Date).ToUniversalTime().ToString('o')
        bridgeBuildInputs = @(
            [ordered]@{
                name = 'BepInEx.dll'
                sha256 = Get-Sha256 $bepInExReference
            },
            [ordered]@{
                name = '0Harmony.dll'
                sha256 = Get-Sha256 $harmonyReference
            },
            [ordered]@{
                name = 'UnityEngine.dll'
                sha256 = Get-Sha256 $unityReference
            }
        )
        files = @($payloadFiles | ForEach-Object {
            [ordered]@{
                path = $_.FullName.Substring($stagingDirectory.Length + 1)
                sizeBytes = $_.Length
                sha256 = Get-Sha256 $_.FullName
            }
        })
    }
    $manifest | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath $releaseManifestPath -Encoding UTF8

    & $auditScript `
        -ReleaseDirectory $stagingDirectory `
        -ForbiddenMarker $forbiddenBuildMarkers
    if ($LASTEXITCODE -ne 0) { throw 'Pre-archive public release audit failed.' }

    $publishParent = Split-Path -Parent $resolvedPublishDirectory
    if (-not (Test-Path -LiteralPath $publishParent -PathType Container)) {
        New-Item -ItemType Directory -Path $publishParent -Force | Out-Null
    }
    New-Item -ItemType Directory -Path $resolvedPublishDirectory -Force | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $stagingDirectory -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $resolvedPublishDirectory -Recurse -Force
    }

    $archiveParent = Split-Path -Parent $resolvedArchivePath
    if (-not (Test-Path -LiteralPath $archiveParent -PathType Container)) {
        New-Item -ItemType Directory -Path $archiveParent -Force | Out-Null
    }
    Compress-Archive `
        -Path (Join-Path $stagingDirectory '*') `
        -DestinationPath $resolvedArchivePath `
        -CompressionLevel Optimal
    $archiveHash = Get-Sha256 $resolvedArchivePath
    Set-Content `
        -LiteralPath ($resolvedArchivePath + '.sha256') `
        -Value ($archiveHash + ' *' + (Split-Path -Leaf $resolvedArchivePath)) `
        -Encoding ASCII

    if (-not $SkipSourceArchive) {
        New-Item -ItemType Directory -Path $sourceStagingDirectory -Force | Out-Null
        foreach ($name in @(
            '.gitattributes',
            'Build-KoikatuManager.ps1',
            'Test-PublicRelease.ps1',
            'global.json',
            'README.zh-CN.md',
            'CHANGELOG.zh-CN.md',
            'Invoke-KoikatuAutoRepair.ps1',
            'Restore-KoikatuAutoRepair.ps1',
            'Start-KoikatuProfile.ps1',
            'Sync-KoikatuSharedUserData.ps1',
            'maintenance-sources.json'
        )) {
            Copy-PublicSourceFile $PSScriptRoot (Join-Path $PSScriptRoot $name) $sourceStagingDirectory
        }
        Copy-Item `
            -LiteralPath (Join-Path $solutionRoot 'packaging\PUBLIC.gitignore') `
            -Destination (Join-Path $sourceStagingDirectory '.gitignore') `
            -Force

        $publicSolutionRoot = Join-Path $sourceStagingDirectory 'KoikatuManager'
        foreach ($name in @(
            'Directory.Build.props',
            'KoikatuManager.sln',
            'README.zh-CN.md',
            'MODULE-DEVELOPMENT.zh-CN.md'
        )) {
            Copy-PublicSourceFile $solutionRoot (Join-Path $solutionRoot $name) $publicSolutionRoot
        }
        $sourceSubtrees = @(
            'src\KoikatuManager.App',
            'src\KoikatuManager.Core',
            'src\KoikatuManager.Infrastructure',
            'src\KoikatuManager.Modules',
            'tests\KoikatuManager.Tests',
            'bridge\KoikatuManager.Bridge',
            'packaging\BepInExKit'
        )
        $sourceFiles = @(
            'tests\AutoRepair.Backend.Tests.ps1',
            'tools\Build-BepInExKit.ps1'
        )
        foreach ($subtree in $sourceSubtrees) {
            $subtreeRoot = Join-Path $solutionRoot $subtree
            foreach ($file in Get-ChildItem -LiteralPath $subtreeRoot -Recurse -File -Force |
                         Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }) {
                Copy-PublicSourceFile $solutionRoot $file.FullName $publicSolutionRoot
            }
        }
        foreach ($sourceFile in $sourceFiles) {
            Copy-PublicSourceFile `
                $solutionRoot `
                (Join-Path $solutionRoot $sourceFile) `
                $publicSolutionRoot
        }
        Copy-PublicSourceFile `
            $solutionRoot `
            (Join-Path $solutionRoot 'packaging\PUBLIC-README.zh-CN.txt') `
            $publicSolutionRoot

        & $auditScript `
            -ReleaseDirectory $stagingDirectory `
            -SourceDirectory $sourceStagingDirectory `
            -ForbiddenMarker $forbiddenBuildMarkers
        if ($LASTEXITCODE -ne 0) { throw 'Public source audit failed.' }

        $sourceArchiveParent = Split-Path -Parent $resolvedSourceArchivePath
        if (-not (Test-Path -LiteralPath $sourceArchiveParent -PathType Container)) {
            New-Item -ItemType Directory -Path $sourceArchiveParent -Force | Out-Null
        }
        Compress-Archive `
            -Path $sourceStagingDirectory `
            -DestinationPath $resolvedSourceArchivePath `
            -CompressionLevel Optimal
        $sourceHash = Get-Sha256 $resolvedSourceArchivePath
        Set-Content `
            -LiteralPath ($resolvedSourceArchivePath + '.sha256') `
            -Value ($sourceHash + ' *' + (Split-Path -Leaf $resolvedSourceArchivePath)) `
            -Encoding ASCII
    }

    & $auditScript `
        -ReleaseDirectory $resolvedPublishDirectory `
        -ArchivePath $resolvedArchivePath `
        -ForbiddenMarker $forbiddenBuildMarkers
    if ($LASTEXITCODE -ne 0) { throw 'Final public release audit failed.' }

    Write-Output "Public application: $(Join-Path $resolvedPublishDirectory 'KoikatuManager.exe')"
    Write-Output "Public archive: $resolvedArchivePath"
    Write-Output "Release manifest: $(Join-Path $resolvedPublishDirectory 'release-manifest.json')"
    Write-Output "Archive SHA-256: $($resolvedArchivePath + '.sha256')"
    if (-not $SkipSourceArchive) {
        Write-Output "Public source archive: $resolvedSourceArchivePath"
        Write-Output "Source SHA-256: $($resolvedSourceArchivePath + '.sha256')"
    }
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot -PathType Container) {
        $resolvedTemporary = [IO.Path]::GetFullPath($temporaryRoot).TrimEnd('\')
        $resolvedTempRoot = [IO.Path]::GetFullPath(
            [IO.Path]::GetTempPath()).TrimEnd('\')
        if (-not $resolvedTemporary.StartsWith(
                $resolvedTempRoot + '\',
                [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to remove unsafe temporary build root: $resolvedTemporary"
        }
        Remove-Item -LiteralPath $resolvedTemporary -Recurse -Force
    }
}
