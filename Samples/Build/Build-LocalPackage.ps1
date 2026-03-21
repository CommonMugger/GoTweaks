param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [ValidateSet("x64", "x86")]
    [string]$Platform = "x64",
    [string]$CertificatePassword = "CommonTweaksTest123",
    [switch]$ForceNewCertificate
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$packageProject = Join-Path $repoRoot "Samples\\XboxGamingBarPackage\\CommonTweaks.Package.wapproj"
$certPath = Join-Path $repoRoot "Samples\\XboxGamingBarPackage\\TestCertificate\\CommonTweaks.Test.pfx"
$certScript = Join-Path $PSScriptRoot "New-LocalTestCertificate.ps1"
$appPackagesDir = Join-Path $repoRoot "Samples\\XboxGamingBarPackage\\AppPackages"

if ($ForceNewCertificate -or -not (Test-Path $certPath)) {
    & $certScript -Password $CertificatePassword -CertPath $certPath
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\\Installer\\vswhere.exe"
$msbuildPath = $null

if (Test-Path $vswhere) {
    $installationPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
    if (-not [string]::IsNullOrWhiteSpace($installationPath)) {
        $candidate = Join-Path $installationPath "MSBuild\\Current\\Bin\\MSBuild.exe"
        if (Test-Path $candidate) {
            $msbuildPath = $candidate
        }
    }
}

if ($null -eq $msbuildPath) {
    $fallback = "C:\\Program Files (x86)\\Microsoft Visual Studio\\2022\\BuildTools\\MSBuild\\Current\\Bin\\MSBuild.exe"
    if (Test-Path $fallback) {
        $msbuildPath = $fallback
    }
}

if ($null -eq $msbuildPath) {
    throw "Could not find MSBuild.exe."
}

& $msbuildPath $packageProject `
    /restore `
    /p:Configuration=$Configuration `
    /p:Platform=$Platform `
    /p:PackageCertificatePassword=$CertificatePassword `
    /p:UseSharedCompilation=false `
    /m:1

if (-not (Test-Path $appPackagesDir)) {
    throw "Build completed without creating $appPackagesDir."
}

Write-Host "Package artifacts:"
Get-ChildItem $appPackagesDir -Recurse -File |
    Where-Object { $_.Extension -in @(".msixbundle", ".appxbundle", ".cer", ".ps1") } |
    Select-Object FullName
