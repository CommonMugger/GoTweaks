#Requires -Version 5.1
<#
.SYNOPSIS
    Diagnostic script to disable Lenovo Legion Space ownership before CommonTweaks testing.

.DESCRIPTION
    This is a deliberate diagnostic step, not part of the normal installer flow. It removes the
    Lenovo OEM Game Bar widget registration, disables Lenovo startup hooks/services/tasks when
    found, and attempts to uninstall known Legion Space / Legion widget AppX packages so the
    physical OEM buttons can be tested without Lenovo reclaiming them.

    A JSON backup file is written beside this script so you can review what was changed.
    Reinstall of removed Lenovo AppX packages is not automated here.

.NOTES
    Must be run as Administrator.
#>

param(
    [switch]$Force = $false
)

$ErrorActionPreference = "Stop"

$GamingConfigRegPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\GamingConfiguration"
$OEMWidgetValueName = "OEMGameBarwidget"
$BackupPath = Join-Path -Path (Split-Path -Parent $MyInvocation.MyCommand.Path) -ChildPath "Disable-LegionSpace.backup.json"
$RunKeys = @(
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run",
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce",
    "HKLM:\Software\Microsoft\Windows\CurrentVersion\Run",
    "HKLM:\Software\Microsoft\Windows\CurrentVersion\RunOnce"
)
$UninstallKeys = @(
    "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
    "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
)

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

function Save-BackupFile {
    param([hashtable]$Backup)

    $Backup | ConvertTo-Json -Depth 6 | Set-Content -Path $BackupPath -Encoding UTF8
    Write-Success "Wrote backup metadata: $BackupPath"
}

function Get-OEMWidgetBackup {
    $backup = @{
        Exists = $false
        Value = $null
    }

    if (-not (Test-Path $GamingConfigRegPath)) {
        return $backup
    }

    try {
        $props = Get-ItemProperty -Path $GamingConfigRegPath -ErrorAction Stop
        $value = $props.$OEMWidgetValueName
        if (-not [string]::IsNullOrWhiteSpace($value)) {
            $backup.Exists = $true
            $backup.Value = $value
        }
    }
    catch {
        Write-Warn "Could not read OEM widget registration: $($_.Exception.Message)"
    }

    return $backup
}

function Remove-OEMWidgetRegistration {
    param([hashtable]$Backup)

    if (-not $Backup.Exists) {
        Write-Info "No OEM widget registration found"
        return
    }

    Remove-ItemProperty -Path $GamingConfigRegPath -Name $OEMWidgetValueName -ErrorAction Stop
    Write-Success "Removed OEM Game Bar widget registration"
}

function Disable-StartupEntries {
    $disabledEntries = @()

    foreach ($path in $RunKeys) {
        if (-not (Test-Path $path)) {
            continue
        }

        try {
            $props = Get-ItemProperty -Path $path -ErrorAction Stop
            foreach ($property in $props.PSObject.Properties) {
                if ($property.Name -in @('PSPath', 'PSParentPath', 'PSChildName', 'PSDrive', 'PSProvider')) {
                    continue
                }

                $name = $property.Name
                $value = [string]$property.Value
                if ($name -match 'Legion|Lenovo|LSLauncher|LSDaemon|SpaceAgent' -or $value -match 'Legion|Lenovo|LSLauncher|LSDaemon|SpaceAgent') {
                    Remove-ItemProperty -Path $path -Name $name -ErrorAction Stop
                    $disabledEntries += [ordered]@{ Path = $path; Name = $name; Value = $value }
                    Write-Success "Disabled startup entry: $path -> $name"
                }
            }
        }
        catch {
            Write-Warn "Failed reading startup entries from ${path}: $($_.Exception.Message)"
        }
    }

    return $disabledEntries
}

function Disable-LegionTasks {
    $disabledTasks = @()

    try {
        $tasks = Get-ScheduledTask -ErrorAction Stop | Where-Object {
            $_.TaskName -match 'Legion|Lenovo|LSLauncher|LSDaemon|SpaceAgent' -or
            $_.TaskPath -match 'Legion|Lenovo|Space'
        }

        foreach ($task in $tasks) {
            try {
                Disable-ScheduledTask -TaskName $task.TaskName -TaskPath $task.TaskPath -ErrorAction Stop | Out-Null
                $disabledTasks += [ordered]@{ TaskName = $task.TaskName; TaskPath = $task.TaskPath }
                Write-Success "Disabled scheduled task: $($task.TaskPath)$($task.TaskName)"
            }
            catch {
                Write-Warn "Failed disabling scheduled task $($task.TaskPath)$($task.TaskName): $($_.Exception.Message)"
            }
        }
    }
    catch {
        Write-Warn "Failed enumerating scheduled tasks: $($_.Exception.Message)"
    }

    return $disabledTasks
}

function Disable-LegionServices {
    $disabledServices = @()

    try {
        $services = Get-Service -ErrorAction Stop | Where-Object {
            $_.Name -match 'Legion|Lenovo|LSDaemon|SpaceAgent' -or
            $_.DisplayName -match 'Legion|Lenovo'
        }

        foreach ($service in $services) {
            try {
                if ($service.Status -ne 'Stopped') {
                    Stop-Service -Name $service.Name -Force -ErrorAction Stop
                }
            }
            catch {
                Write-Warn "Failed stopping service $($service.Name): $($_.Exception.Message)"
            }

            try {
                Set-Service -Name $service.Name -StartupType Disabled -ErrorAction Stop
                $disabledServices += [ordered]@{ Name = $service.Name; DisplayName = $service.DisplayName }
                Write-Success "Disabled service: $($service.Name)"
            }
            catch {
                Write-Warn "Failed disabling service $($service.Name): $($_.Exception.Message)"
            }
        }
    }
    catch {
        Write-Warn "Failed enumerating services: $($_.Exception.Message)"
    }

    return $disabledServices
}

function Remove-LegionPackages {
    $removedPackages = @()

    try {
        $packages = Get-AppxPackage | Where-Object {
            $_.Name -match 'LegionGoWidget|LegionGoGameBarWidget|LegionSpace' -or
            $_.PackageFamilyName -match 'LegionGoWidget|LegionGoGameBarWidget|LegionSpace'
        }
    }
    catch {
        Write-Warn "Failed enumerating AppX packages: $($_.Exception.Message)"
        return $removedPackages
    }

    foreach ($pkg in $packages) {
        try {
            Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop
            $removedPackages += [ordered]@{
                Name = $pkg.Name
                PackageFullName = $pkg.PackageFullName
                PackageFamilyName = $pkg.PackageFamilyName
            }
            Write-Success "Removed AppX package: $($pkg.Name)"
        }
        catch {
            Write-Warn "Failed removing AppX package $($pkg.Name): $($_.Exception.Message)"
        }
    }

    return $removedPackages
}

function Remove-LegionDesktopInstalls {
    $removedInstalls = @()

    foreach ($root in $UninstallKeys) {
        if (-not (Test-Path $root)) {
            continue
        }

        try {
            $entries = Get-ChildItem $root -ErrorAction Stop | Get-ItemProperty -ErrorAction SilentlyContinue | Where-Object {
                $_.DisplayName -match 'Legion Space|Legion.*Widget|Lenovo.*Legion'
            }

            foreach ($entry in $entries) {
                $command = $entry.QuietUninstallString
                if ([string]::IsNullOrWhiteSpace($command)) {
                    $command = $entry.UninstallString
                }

                if ([string]::IsNullOrWhiteSpace($command)) {
                    Write-Warn "No uninstall command found for $($entry.DisplayName)"
                    continue
                }

                try {
                    Start-Process -FilePath "cmd.exe" -ArgumentList "/c $command" -Wait -WindowStyle Hidden
                    $removedInstalls += [ordered]@{
                        DisplayName = $entry.DisplayName
                        DisplayVersion = $entry.DisplayVersion
                        Command = $command
                    }
                    Write-Success "Ran uninstall command for $($entry.DisplayName)"
                }
                catch {
                    Write-Warn "Failed running uninstall for $($entry.DisplayName): $($_.Exception.Message)"
                }
            }
        }
        catch {
            Write-Warn "Failed reading uninstall entries from ${root}: $($_.Exception.Message)"
        }
    }

    return $removedInstalls
}

function Stop-LegionProcesses {
    $stopped = @()
    $patterns = @('Legion*', 'LegionSpace', 'LegionGoGameBarWidget', 'LenovoLegion*', 'LSLauncher', 'LSDaemon', 'SpaceAgent')

    foreach ($pattern in $patterns) {
        try {
            $matches = Get-Process -Name $pattern -ErrorAction SilentlyContinue
            foreach ($proc in $matches) {
                try {
                    Stop-Process -Id $proc.Id -Force -ErrorAction Stop
                    $stopped += [ordered]@{ Name = $proc.ProcessName; Id = $proc.Id }
                    Write-Success "Stopped process: $($proc.ProcessName) ($($proc.Id))"
                }
                catch {
                    Write-Warn "Failed stopping process $($proc.ProcessName) ($($proc.Id)): $($_.Exception.Message)"
                }
            }
        }
        catch {
            Write-Warn "Failed enumerating processes for pattern ${pattern}: $($_.Exception.Message)"
        }
    }

    return $stopped
}

Write-Host ""
Write-Host "=============================================" -ForegroundColor Cyan
Write-Host "  CommonTweaks Legion Space Diagnostic" -ForegroundColor White
Write-Host "=============================================" -ForegroundColor Cyan

if (-not (Test-Administrator)) {
    Write-Info "Requesting elevation to Administrator..."
    Request-Elevation
    exit 0
}

if (-not $Force) {
    Write-Host ""
    Write-Host "      This will try to fully get Lenovo Legion Space out of the way for testing." -ForegroundColor Yellow
    Write-Host "      Reinstall of removed Lenovo packages is not automated here." -ForegroundColor Yellow
    Write-Host ""
    $response = Read-Host "      Continue? (Y/N)"
    if ($response -ne 'Y' -and $response -ne 'y') {
        Write-Warn "Operation cancelled."
        Exit-WithPause -ExitCode 1
    }
}

$backup = [ordered]@{
    Timestamp = [DateTime]::UtcNow.ToString("o")
    OEMWidget = Get-OEMWidgetBackup
    DisabledStartupEntries = @()
    DisabledTasks = @()
    DisabledServices = @()
    RemovedPackages = @()
    RemovedDesktopInstalls = @()
    StoppedProcesses = @()
}

try {
    Remove-OEMWidgetRegistration -Backup $backup.OEMWidget
}
catch {
    Write-Warn "Failed removing OEM widget registration: $($_.Exception.Message)"
}

$backup.DisabledStartupEntries = Disable-StartupEntries
$backup.DisabledTasks = Disable-LegionTasks
$backup.DisabledServices = Disable-LegionServices
$backup.RemovedPackages = Remove-LegionPackages
$backup.RemovedDesktopInstalls = Remove-LegionDesktopInstalls
$backup.StoppedProcesses = Stop-LegionProcesses

Save-BackupFile -Backup $backup

Write-Host ""
Write-Host "=============================================" -ForegroundColor Green
Write-Host "  Diagnostic Step Complete" -ForegroundColor White
Write-Host "=============================================" -ForegroundColor Green
Write-Host ""
Write-Host "  Next:" -ForegroundColor Cyan
Write-Host "  1. Reboot the Legion Go 2." -ForegroundColor Gray
Write-Host "  2. Re-run CommonTweaks and test the OEM buttons/remaps." -ForegroundColor Gray
Write-Host "  3. Keep Disable-LegionSpace.backup.json so we know what changed." -ForegroundColor Gray
Write-Host ""

Exit-WithPause -ExitCode 0
