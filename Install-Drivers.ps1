[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('All', 'vJoy', 'HidHide')]
    [string] $Driver = 'All',
    [switch] $ReportProgress
)

$ErrorActionPreference = 'Stop'
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::X64) {
    throw 'These device installers require 64-bit Intel or AMD Windows.'
}

$drivers = @(
    @{
        Name = 'vJoy'
        Service = 'vjoy'
        Asset = 'vJoySetup_v2.2.2.0_Win10_Win11.exe'
        Url = 'https://github.com/BrunnerInnovation/vJoy/releases/download/v2.2.2.0/vJoySetup_v2.2.2.0_Win10_Win11.exe'
        Hash = 'EF569A3105CD301B89580F18F60C66B339E95296ACF2C0DFCAF4B4BBF8AB68FE'
    },
    @{
        Name = 'HidHide'
        Service = 'HidHide'
        Asset = 'HidHide_1.5.230_x64.exe'
        Url = 'https://github.com/nefarius/HidHide/releases/download/v1.5.230.0/HidHide_1.5.230_x64.exe'
        Hash = 'F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6'
    }
)

$cache = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'VisualControlPlanner\DriverInstallers'
function Write-DriverProgress([string] $Stage, [string] $Name) {
    if ($ReportProgress) { [Console]::WriteLine("VCP_DRIVER_SETUP|$Stage|$Name") }
}

foreach ($entry in $drivers) {
    if ($Driver -ne 'All' -and $Driver -ne $entry.Name) { continue }
    $service = Join-Path 'HKLM:\SYSTEM\CurrentControlSet\Services' $entry.Service
    if (Test-Path -LiteralPath $service) {
        Write-Host "$($entry.Name) is already installed."
        Write-DriverProgress 'Installed' $entry.Name
        continue
    }
    if (!$PSCmdlet.ShouldProcess($entry.Name, 'Download and launch the signed Windows driver installer')) { continue }

    [IO.Directory]::CreateDirectory($cache) | Out-Null
    $installer = Join-Path $cache $entry.Asset
    if (!(Test-Path -LiteralPath $installer -PathType Leaf) -or (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ne $entry.Hash) {
        Write-DriverProgress 'Downloading' $entry.Name
        Write-Host "Downloading $($entry.Name) from its official release."
        Invoke-WebRequest -Uri $entry.Url -UseBasicParsing -OutFile $installer
    }
    if ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ne $entry.Hash) {
        throw "$($entry.Name) download does not match the expected release."
    }
    if ((Get-AuthenticodeSignature -LiteralPath $installer).Status -ne 'Valid') {
        throw "Windows could not verify the signature on the $($entry.Name) installer."
    }

    Write-DriverProgress 'Installing' $entry.Name
    Write-Host "Complete the $($entry.Name) setup in its installer window."
    $setup = Start-Process -FilePath $installer -Verb RunAs -Wait -PassThru
    if ($setup.ExitCode -in 1641, 3010) {
        Write-DriverProgress 'Restart' $entry.Name
        Write-Host 'Windows requires a restart. Run this setup again afterwards if you still need another driver.'
        return
    }
    if ($setup.ExitCode -ne 0) { throw "$($entry.Name) setup exited with code $($setup.ExitCode)." }
    if (!(Test-Path -LiteralPath $service)) { throw "$($entry.Name) setup finished, but Windows has not registered the driver." }
    Write-DriverProgress 'Installed' $entry.Name
}

Write-Host 'Driver setup is complete. Restart Windows if an installer requested it.'
