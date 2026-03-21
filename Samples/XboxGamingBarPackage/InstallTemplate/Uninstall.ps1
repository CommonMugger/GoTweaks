#Requires -Version 5.1
<#
.SYNOPSIS
    Custom uninstaller for CommonTweaks test packages.

.DESCRIPTION
    Removes the installed CommonTweaks package and restores the Lenovo OEM Game Bar
    widget registry value that Install.ps1 suppresses for Legion testing.

.NOTES
    Must be run as Administrator.
#>

param(
    [switch]$Force = $false
)

$ErrorActionPreference = "Stop"

$PackageName = "CommonTweaksCustom.10365195AA1EC"
$GamingConfigRegPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\GamingConfiguration"
$CommonTweaksRegPath = "HKLM:\SOFTWARE\CommonTweaks"
$OEMWidgetValueName = "OEMGameBarwidget"
$OEMWidgetBackupName = "OEMGameBarwidgetBackup"
$OEMWidgetBackupExistsName = "OEMGameBarwidgetBackupExists"
$DefaultLegionWidgetId = "LegionGoGameBarWidget_ra2g5j82mn5h8"

function Write-Info {
    param([string]$Message)
    Write-Host "      $Message" -ForegroundColor Gray
}

function Write-Success {
    param([string]$Message)
    Write-Host "      $Message" -ForegroundColor Green
}

function Write-Warn {
    param([string]$Message)
    Write-Host "      WARNING: $Message" -ForegroundColor Yellow
}

function Write-Err {
    param([string]$Message)
    Write-Host "      ERROR: $Message" -ForegroundColor Red
}

function Exit-WithPause {
    param([int]$ExitCode = 0)
    Write-Host ""
    Write-Host "Press any key to exit..." -ForegroundColor Gray
    try {
        $null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
    }
    catch {
        Read-Host "Press Enter to exit"
    }
    exit $ExitCode
}

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Request-Elevation {
    $scriptPath = $MyInvocation.MyCommand.Path
    if (-not $scriptPath) {
        $scriptPath = $PSCommandPath
    }

    $argString = "-ExecutionPolicy Bypass -File `"$scriptPath`""
    if ($Force) { $argString += " -Force" }

    $proc = Start-Process -FilePath "powershell.exe" -Verb RunAs -ArgumentList $argString -PassThru -Wait
    exit $proc.ExitCode
}

function Restore-OEMWidgetRegistration {
    $backupExists = $null
    $backupValue = $null

    if (Test-Path $CommonTweaksRegPath) {
        try {
            $commonTweaksProps = Get-ItemProperty -Path $CommonTweaksRegPath -ErrorAction Stop
            $backupExists = $commonTweaksProps.$OEMWidgetBackupExistsName
            $backupValue = $commonTweaksProps.$OEMWidgetBackupName
        }
        catch {
            Write-Warn "Could not read CommonTweaks backup registry state: $($_.Exception.Message)"
        }
    }

    if (-not (Test-Path $GamingConfigRegPath)) {
        New-Item -Path $GamingConfigRegPath -Force | Out-Null
    }

    if ($backupExists -eq 1 -and -not [string]::IsNullOrWhiteSpace($backupValue)) {
        Set-ItemProperty -Path $GamingConfigRegPath -Name $OEMWidgetValueName -Value $backupValue -Type String
        Write-Success "Restored OEM Game Bar widget registration from backup"
        return
    }

    Set-ItemProperty -Path $GamingConfigRegPath -Name $OEMWidgetValueName -Value $DefaultLegionWidgetId -Type String
    Write-Success "Restored default Lenovo OEM Game Bar widget registration"
}

Write-Host ""
Write-Host "=============================================" -ForegroundColor Cyan
Write-Host "  CommonTweaks Uninstaller" -ForegroundColor White
Write-Host "=============================================" -ForegroundColor Cyan

if (-not (Test-Administrator)) {
    Write-Info "Requesting elevation to Administrator..."
    Request-Elevation
    exit 0
}

if (-not $Force) {
    Write-Host ""
    $response = Read-Host "      Remove CommonTweaks and restore the Lenovo OEM widget? (Y/N)"
    if ($response -ne 'Y' -and $response -ne 'y') {
        Write-Warn "Uninstall cancelled."
        Exit-WithPause -ExitCode 1
    }
}

$existingPkg = Get-AppxPackage -Name $PackageName -ErrorAction SilentlyContinue
if ($existingPkg) {
    try {
        Remove-AppxPackage -Package $existingPkg.PackageFullName -ErrorAction Stop
        Write-Success "Removed package: $($existingPkg.PackageFullName)"
    }
    catch {
        Write-Err "Failed to remove package: $($_.Exception.Message)"
        Exit-WithPause -ExitCode 1
    }
}
else {
    Write-Info "CommonTweaks package is not currently installed"
}

try {
    Restore-OEMWidgetRegistration
}
catch {
    Write-Err "Failed to restore OEM widget registration: $($_.Exception.Message)"
    Exit-WithPause -ExitCode 1
}

Exit-WithPause -ExitCode 0
