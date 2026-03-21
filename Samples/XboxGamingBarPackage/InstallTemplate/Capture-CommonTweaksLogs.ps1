$pkgFamily = "CommonTweaksCustom.10365195AA1EC_2v0kdwr2hm0ge"
$pkgRoot = Join-Path $env:LOCALAPPDATA "Packages\$pkgFamily"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$outFile = Join-Path $scriptDir ("CommonTweaks-log-capture-" + (Get-Date -Format "yyyyMMdd-HHmmss") + ".txt")

$helperLog = Get-ChildItem (Join-Path $pkgRoot "LocalCache\\Local") -Filter "helper_*.log" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

$widgetLog = Get-ChildItem (Join-Path $pkgRoot "LocalState") -Filter "widget_*.log" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1

function Add-Section {
    param(
        [string]$Title,
        [scriptblock]$Script
    )

    Add-Content $outFile ""
    Add-Content $outFile ("=== " + $Title + " ===")
    Add-Content $outFile ""

    try {
        $result = & $Script | Out-String -Width 500
        if ([string]::IsNullOrWhiteSpace($result)) {
            Add-Content $outFile "(no output)"
        }
        else {
            Add-Content $outFile $result.TrimEnd()
        }
    }
    catch {
        Add-Content $outFile ("ERROR: " + $_.Exception.Message)
    }
}

"" | Set-Content $outFile
Add-Content $outFile ("CommonTweaks log capture: " + (Get-Date))
Add-Content $outFile ("Machine: " + $env:COMPUTERNAME)
Add-Content $outFile ("Package root: " + $pkgRoot)

Add-Section "PACKAGE" {
    Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq $pkgFamily } |
        Select-Object Name, PackageFamilyName, Version, InstallLocation | Format-List
}

Add-Section "PROCESSES" {
    Get-Process | Where-Object {
        $_.ProcessName -match 'CommonTweaks|GamingBar|Xbox'
    } | Select-Object ProcessName, Id, Path | Format-Table -AutoSize
}

Add-Section "HELPER_LOG_PATH" {
    if ($helperLog) { $helperLog.FullName } else { "No helper log found." }
}

Add-Section "HELPER_LOG_TAIL" {
    if ($helperLog) {
        Get-Content $helperLog.FullName -Tail 250
    }
    else {
        "No helper log found."
    }
}

Add-Section "WIDGET_LOG_PATH" {
    if ($widgetLog) { $widgetLog.FullName } else { "No widget log found." }
}

Add-Section "WIDGET_LOG_TAIL" {
    if ($widgetLog) {
        Get-Content $widgetLog.FullName -Tail 250
    }
    else {
        "No widget log found."
    }
}

Write-Host "Wrote report to: $outFile"
