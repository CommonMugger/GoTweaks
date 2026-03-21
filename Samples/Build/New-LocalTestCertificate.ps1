param(
    [string]$Publisher = "CN=CommonTweaks Test",
    [string]$Password = "CommonTweaksTest123",
    [string]$CertPath = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ([string]::IsNullOrWhiteSpace($CertPath)) {
    $CertPath = Join-Path $repoRoot "Samples\\XboxGamingBarPackage\\TestCertificate\\CommonTweaks.Test.pfx"
}

$certDirectory = Split-Path -Parent $CertPath
$cerPath = [System.IO.Path]::ChangeExtension($CertPath, ".cer")

New-Item -ItemType Directory -Path $certDirectory -Force | Out-Null

$certificate = Get-ChildItem "Cert:\\CurrentUser\\My" |
    Where-Object { $_.Subject -eq $Publisher } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if ($null -eq $certificate) {
    $certificate = New-SelfSignedCertificate `
        -Type Custom `
        -Subject $Publisher `
        -FriendlyName "CommonTweaks Local Test Signing" `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -KeyExportPolicy Exportable `
        -KeyUsage DigitalSignature `
        -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3") `
        -CertStoreLocation "Cert:\\CurrentUser\\My" `
        -NotAfter (Get-Date).AddYears(5)
}

$securePassword = ConvertTo-SecureString -String $Password -AsPlainText -Force
Export-PfxCertificate -Cert $certificate -FilePath $CertPath -Password $securePassword | Out-Null
Export-Certificate -Cert $certificate -FilePath $cerPath -Force | Out-Null

Write-Host "Created local test signing certificate."
Write-Host "PFX: $CertPath"
Write-Host "CER: $cerPath"
Write-Host "Thumbprint: $($certificate.Thumbprint)"
