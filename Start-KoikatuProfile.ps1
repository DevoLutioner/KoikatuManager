param(
    [ValidatePattern('^$|^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')]
    [string]$Instance = '',

    [ValidateSet('','Studio','Game','VR')]
    [string]$App = '',

    [ValidateSet('','Profile','3840x2160','3200x1800','3440x1440','2560x1600','2560x1440','1920x1080')]
    [string]$Resolution = '',

    [ValidateSet('','Profile','Fullscreen','Windowed','Borderless')]
    [string]$Mode = '',

    [ValidateRange(0,8)]
    [int]$Quality = 2,

    [ValidateRange(0,8)]
    [int]$Monitor = 0,

    [switch]$ValidateOnly,

    [string]$GameRoot = '',

    [string]$ProfilesRoot = ''
)

$ErrorActionPreference = 'Stop'

function Select-MenuValue([string]$Title, [array]$Choices) {
    Write-Host ''
    Write-Host $Title -ForegroundColor Cyan
    for ($i=0; $i -lt $Choices.Count; $i++) { Write-Host ("  {0}. {1}" -f ($i+1),$Choices[$i]) }
    while ($true) {
        $answer = Read-Host 'Select'
        $index = 0
        if ([int]::TryParse($answer,[ref]$index) -and $index -ge 1 -and $index -le $Choices.Count) { return $Choices[$index-1] }
    }
}

if (-not $Instance) {
    $Instance = (Read-Host 'Koikatu instance id').Trim()
    if ($Instance -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
        throw 'Instance id must contain only letters, digits, dot, underscore or hyphen.'
    }
}
if (-not $App) { $App = Select-MenuValue 'Application' @('Studio','Game','VR') }
if (-not $Resolution) { $Resolution = Select-MenuValue 'Resolution' @('Profile','3840x2160','3200x1800','3440x1440','2560x1600','2560x1440','1920x1080') }
if (-not $Mode) { $Mode = Select-MenuValue 'Window mode' @('Profile','Fullscreen','Windowed','Borderless') }

$appInfo = @{
    Studio = @{ Exe='CharaStudio.exe'; Registry='CharaStudio' }
    Game = @{ Exe='Koikatu.exe'; Registry='Koikatu' }
    VR = @{ Exe='KoikatuVR.exe'; Registry='KoikatuVR' }
}
$root = if ([string]::IsNullOrWhiteSpace($GameRoot)) {
    throw "GameRoot is required for instance '$Instance'."
} else {
    [IO.Path]::GetFullPath($GameRoot)
}
if (-not (Test-Path -LiteralPath $root -PathType Container)) { throw "Instance root is missing: $root" }
$exe = Join-Path $root $appInfo[$App].Exe
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Executable is missing: $exe" }

$mutex = New-Object Threading.Mutex($false, 'KoikatuManager.RegistryProfileLauncher')
$hasMutex = $false
$gameExitCode = 0
try {
    $hasMutex = $mutex.WaitOne([TimeSpan]::FromSeconds(30))
    if (-not $hasMutex) { throw 'Timed out while waiting for another Koikatu profile launcher.' }
    $targetProcessName = [IO.Path]::GetFileName($exe)
    $running = @(Get-CimInstance Win32_Process | Where-Object {
        if (-not $_.Name.Equals($targetProcessName, [StringComparison]::OrdinalIgnoreCase)) {
            return $false
        }
        if ([string]::IsNullOrWhiteSpace($_.ExecutablePath)) {
            return $true
        }
        return [IO.Path]::GetFullPath($_.ExecutablePath).Equals(
            [IO.Path]::GetFullPath($exe),
            [StringComparison]::OrdinalIgnoreCase)
    })
    if ($running.Count -gt 0) {
        throw "The selected application is already running: $targetProcessName"
    }

    $registryProfilesRoot = if ([string]::IsNullOrWhiteSpace($ProfilesRoot)) {
        Join-Path `
            ([Environment]::GetFolderPath(
                [Environment+SpecialFolder]::LocalApplicationData)) `
            'KoikatuManager\Data\RegistryProfiles'
    } else {
        [IO.Path]::GetFullPath($ProfilesRoot)
    }
    $profileDirectory = Join-Path $registryProfilesRoot $Instance
    New-Item -ItemType Directory -Path $profileDirectory -Force | Out-Null
    $profilePath = Join-Path $profileDirectory ($App + '.json')
    $setupPath = Join-Path $root 'UserData\setup.xml'
    $registryPath = 'HKCU:\Software\illusion\Koikatu\' + $appInfo[$App].Registry
    $registryNames = [ordered]@{
        Width='Screenmanager Resolution Width_h182942802'
        Height='Screenmanager Resolution Height_h2627697771'
        Fullscreen='Screenmanager Is Fullscreen mode_h3981298716'
        Quality='UnityGraphicsQuality_h1669003810'
        Monitor='UnitySelectMonitor_h17969598'
    }

    function Get-RegistryState {
        $state = [ordered]@{}
        foreach ($entry in $registryNames.GetEnumerator()) {
            $value = $null
            $exists = $false
            if (Test-Path -LiteralPath $registryPath) {
                $property = Get-ItemProperty -LiteralPath $registryPath -Name $entry.Value -ErrorAction SilentlyContinue
                if ($null -ne $property) { $value = $property.($entry.Value); $exists = $true }
            }
            $state[$entry.Key] = [pscustomobject]@{ Exists=$exists; Value=$value }
        }
        return $state
    }

    function Set-RegistryProfile([int]$Width,[int]$Height,[bool]$Fullscreen,[int]$QualityValue,[int]$MonitorValue) {
        New-Item -Path $registryPath -Force | Out-Null
        $values = @{ Width=$Width;Height=$Height;Fullscreen=if($Fullscreen){1}else{0};Quality=$QualityValue;Monitor=$MonitorValue }
        foreach ($entry in $registryNames.GetEnumerator()) {
            New-ItemProperty -LiteralPath $registryPath -Name $entry.Value -Value ([int]$values[$entry.Key]) -PropertyType DWord -Force | Out-Null
        }
    }

    function Restore-RegistryState($State) {
        New-Item -Path $registryPath -Force | Out-Null
        foreach ($entry in $registryNames.GetEnumerator()) {
            $saved = $State[$entry.Key]
            if ($saved.Exists) {
                New-ItemProperty -LiteralPath $registryPath -Name $entry.Value -Value ([int]$saved.Value) -PropertyType DWord -Force | Out-Null
            } else {
                Remove-ItemProperty -LiteralPath $registryPath -Name $entry.Value -ErrorAction SilentlyContinue
            }
        }
    }

    function Read-SetupDefaults {
        if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) { return $null }
        [xml]$xml = Get-Content -LiteralPath $setupPath -Raw
        return [pscustomobject]@{
            Width=[int]$xml.Setting.Width
            Height=[int]$xml.Setting.Height
            Fullscreen=[bool]::Parse([string]$xml.Setting.FullScreen)
            Quality=[int]$xml.Setting.Quality
            Monitor=[int]$xml.Setting.Display
        }
    }

    function Get-Gcd([int]$A,[int]$B) { while($B -ne 0){$temp=$B;$B=$A%$B;$A=$temp};return $A }
    function Update-Setup([int]$Width,[int]$Height,[bool]$Fullscreen,[int]$QualityValue,[int]$MonitorValue) {
        if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) { return }
        [xml]$xml = Get-Content -LiteralPath $setupPath -Raw
        $gcd=Get-Gcd $Width $Height
        $xml.Setting.Size=("$Width x $Height ({0} : {1})" -f ($Width/$gcd),($Height/$gcd))
        $xml.Setting.Width=[string]$Width
        $xml.Setting.Height=[string]$Height
        $xml.Setting.FullScreen=if($Fullscreen){'true'}else{'false'}
        $xml.Setting.Quality=[string]$QualityValue
        $xml.Setting.Display=[string]$MonitorValue
        $xml.Save($setupPath)
    }

    $savedProfile = $null
    if (Test-Path -LiteralPath $profilePath -PathType Leaf) { $savedProfile = Get-Content -LiteralPath $profilePath -Raw -Encoding UTF8 | ConvertFrom-Json }
    if (-not $savedProfile) { $savedProfile = Read-SetupDefaults }
    if (-not $savedProfile) { $savedProfile = [pscustomobject]@{Width=1920;Height=1080;Fullscreen=$false;Quality=2;Monitor=0} }

    if ($Resolution -eq 'Profile') {
        $width=[int]$savedProfile.Width; $height=[int]$savedProfile.Height
    } else {
        $parts=$Resolution.Split('x');$width=[int]$parts[0];$height=[int]$parts[1]
    }
    if ($Mode -eq 'Profile') { $fullscreen=[bool]$savedProfile.Fullscreen; $effectiveMode=if($fullscreen){'Fullscreen'}else{'Windowed'} }
    else { $effectiveMode=$Mode; $fullscreen=($Mode -eq 'Fullscreen') }
    if ($PSBoundParameters.ContainsKey('Quality')) { $qualityValue=$Quality } else { $qualityValue=[int]$savedProfile.Quality }
    if ($PSBoundParameters.ContainsKey('Monitor')) { $monitorValue=$Monitor } else { $monitorValue=[int]$savedProfile.Monitor }

    $priorRegistry = Get-RegistryState
    try {
        Set-RegistryProfile $width $height $fullscreen $qualityValue $monitorValue
        Update-Setup $width $height $fullscreen $qualityValue $monitorValue
        [pscustomobject]@{Instance=$Instance;App=$App;Width=$width;Height=$height;Fullscreen=$fullscreen;Mode=$effectiveMode;Quality=$qualityValue;Monitor=$monitorValue;SavedAt=(Get-Date).ToString('o')} | ConvertTo-Json | Set-Content -LiteralPath $profilePath -Encoding UTF8
        $actionLabel = if ($ValidateOnly) { 'Validating' } else { 'Launching' }
        Write-Host ("{0} {1} {2}: {3}x{4}, {5}" -f $actionLabel,$Instance,$App,$width,$height,$effectiveMode) -ForegroundColor Green
        if (-not $ValidateOnly) {
            $arguments=@('-screen-width',$width,'-screen-height',$height,'-screen-fullscreen',$(if($fullscreen){1}else{0}))
            if ($effectiveMode -eq 'Borderless') { $arguments += '-popupwindow' }
            $process=Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList $arguments -PassThru
            # The shared profile/config write is complete once the child exists.  Release
            # the short critical-section lock so Game and Studio can launch together.
            if ($hasMutex) {
                [void]$mutex.ReleaseMutex()
                $hasMutex = $false
            }
            $process.WaitForExit()
            $gameExitCode = $process.ExitCode
            $after=Get-RegistryState
            [pscustomobject]@{
                Instance=$Instance;App=$App
                Width=[int]$after.Width.Value;Height=[int]$after.Height.Value
                Fullscreen=([int]$after.Fullscreen.Value -ne 0)
                Quality=[int]$after.Quality.Value;Monitor=[int]$after.Monitor.Value
                SavedAt=(Get-Date).ToString('o')
            } | ConvertTo-Json | Set-Content -LiteralPath $profilePath -Encoding UTF8
        }
    } finally {
        Restore-RegistryState $priorRegistry
    }
    Write-Host "Profile saved: $profilePath" -ForegroundColor Cyan
} finally {
    if ($hasMutex) { [void]$mutex.ReleaseMutex() }
    $mutex.Dispose()
}
if (-not $ValidateOnly) {
    Write-Host "Game exit code: $gameExitCode" -ForegroundColor Cyan
    exit $gameExitCode
}
