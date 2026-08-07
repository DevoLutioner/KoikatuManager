param(
    [Parameter(Mandatory = $true)]
    [string]$OfficialZip,

    [Parameter(Mandatory = $true)]
    [string]$IpaZip,

    [Parameter(Mandatory = $true)]
    [string]$BepisPluginsZip,

    [Parameter(Mandatory = $true)]
    [string]$VrZip,

    [string]$OutputPath = (Join-Path $PSScriptRoot '..\packaging\BepInExKit')
)

$ErrorActionPreference = 'Stop'

function Test-ZipFile([string]$Path, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path)) {
        throw "$Label 不存在：$Path"
    }
}

Test-ZipFile $OfficialZip '官方 BepInEx ZIP'
Test-ZipFile $IpaZip 'IPALoaderX ZIP'
Test-ZipFile $BepisPluginsZip 'BepisPlugins ZIP'
Test-ZipFile $VrZip 'KK_VR ZIP'

$stage = Join-Path $env:TEMP ("bepinex_kit_" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null

try {
    $officialDir = Join-Path $stage 'official'
    $ipaDir = Join-Path $stage 'ipa'
    $bpDir = Join-Path $stage 'bp'
    $vrDir = Join-Path $stage 'vr'
    Expand-Archive -LiteralPath $OfficialZip -DestinationPath $officialDir -Force
    Expand-Archive -LiteralPath $IpaZip -DestinationPath $ipaDir -Force
    Expand-Archive -LiteralPath $BepisPluginsZip -DestinationPath $bpDir -Force
    Expand-Archive -LiteralPath $VrZip -DestinationPath $vrDir -Force

    $fullOutput = [System.IO.Path]::GetFullPath($OutputPath)
    if (Test-Path -LiteralPath $fullOutput) {
        Remove-Item -LiteralPath $fullOutput -Recurse -Force
    }
    New-Item -ItemType Directory -Path $fullOutput | Out-Null

    Copy-Item -LiteralPath (Join-Path $officialDir 'winhttp.dll') -Destination (Join-Path $fullOutput 'winhttp.dll')
    Copy-Item -LiteralPath (Join-Path $officialDir 'doorstop_config.ini') -Destination (Join-Path $fullOutput 'doorstop_config.ini')
    Copy-Item -LiteralPath (Join-Path $officialDir '.doorstop_version') -Destination (Join-Path $fullOutput '.doorstop_version')

    $core = Join-Path $fullOutput 'BepInEx\core'
    New-Item -ItemType Directory -Path $core -Force | Out-Null
    Copy-Item -Path (Join-Path $officialDir 'BepInEx\core\*') -Destination $core -Recurse -Force

    $patchers = Join-Path $fullOutput 'BepInEx\patchers'
    $vrPatcher = Join-Path $patchers 'KK_MainGameVR_Patcher'
    New-Item -ItemType Directory -Path $vrPatcher -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $ipaDir 'BepInEx\patchers\BepInEx.IPAHarmonyShimmer.dll') -Destination (Join-Path $patchers 'BepInEx.IPAHarmonyShimmer.dll')
    Copy-Item -LiteralPath (Join-Path $ipaDir 'BepInEx\patchers\BepInEx.IPAVirtualizer.dll') -Destination (Join-Path $patchers 'BepInEx.IPAVirtualizer.dll')
    Copy-Item -LiteralPath (Join-Path $bpDir 'BepInEx\patchers\KK_ExtensibleSaveFormat_Patcher.dll') -Destination (Join-Path $patchers 'KK_ExtensibleSaveFormat_Patcher.dll')
    Copy-Item -LiteralPath (Join-Path $vrDir 'BepInEx\patchers\KK_MainGameVR_Patcher\native_patcher.dll') -Destination (Join-Path $vrPatcher 'native_patcher.dll')
    Copy-Item -LiteralPath (Join-Path $vrDir 'BepInEx\patchers\KK_MainGameVR_Patcher\PatcherLoader.dll') -Destination (Join-Path $vrPatcher 'PatcherLoader.dll')

    $plugins = Join-Path $fullOutput 'BepInEx\plugins'
    New-Item -ItemType Directory -Path $plugins -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $ipaDir 'BepInEx\plugins\BepInEx.IPALoader.dll') -Destination (Join-Path $plugins 'BepInEx.IPALoader.dll')

    Get-ChildItem -LiteralPath $fullOutput -Recurse -File |
        Select-Object FullName, Length |
        Format-Table -AutoSize
}
finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
