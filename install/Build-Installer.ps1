<#
.SYNOPSIS
    Builds SqlScheduler-Setup-<version>.exe (Inno Setup) from the release package.

.DESCRIPTION
    1. Runs Build-ReleasePackage.ps1 (publishes Service + Web self-contained, copies schema + install scripts).
    2. Compiles SqlScheduler.iss with ISCC into install\dist\.

    If install\offline\SQLEXPR*.exe exists it is bundled and the wizard offers "Install SQL Server Express first".
    Without it the installer still builds, and expects an existing SQL Server instance.

.PARAMETER Version        Installer/product version. Default 1.0.0.
.PARAMETER ReleaseDir     Where the release package is assembled. Default: Build-ReleasePackage's own default.
.PARAMETER TestNoServices Builds the NON-ADMIN test variant (copies files only, skips databases/services). Never ship it.
.PARAMETER SkipPackage    Reuse the existing release package instead of republishing.
#>
[CmdletBinding()]
param(
    [string] $Version = "1.0.0",
    [string] $ReleaseDir,
    [switch] $TestNoServices,
    [switch] $SkipPackage,
    [switch] $Quick,                # fast compression for the test loop; never ship it
    [string] $SigningThumbprint = $env:SQLSCHED_SIGN_THUMBPRINT
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
if (-not $ReleaseDir) { $ReleaseDir = Join-Path (Split-Path -Parent $here) "release" }

$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found." }

$offline = Get-ChildItem (Join-Path $here "offline") -Filter "SQLEXPR*.exe" -ErrorAction SilentlyContinue | Select-Object -First 1

if (-not $SkipPackage) {
    & (Join-Path $here "Build-ReleasePackage.ps1") -OutputDir $ReleaseDir -SkipOfflineInstallerCheck -SigningThumbprint $SigningThumbprint
    if ($LASTEXITCODE -ne 0) { throw "Build-ReleasePackage.ps1 failed." }
}

$isccArgs = @("/DAppVersion=$Version", "/DReleaseDir=$ReleaseDir")
if ($offline) { $isccArgs += @("/DOfflineSqlFile=$($offline.FullName)", "/DOfflineSqlName=$($offline.Name)") }
else { Write-Host "No offline SQL Express installer in install\offline - building WITHOUT the 'install SQL Express' option." -ForegroundColor Yellow }
if ($TestNoServices) { $isccArgs += "/DTestNoServices" }
if ($Quick) { $isccArgs += "/DQuickBuild" }

& $iscc @isccArgs (Join-Path $here "SqlScheduler.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed." }
$setup = Join-Path $here "dist\SqlScheduler-Setup-$Version.exe"
if ($SigningThumbprint -and (Test-Path $setup)) {
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint" -ErrorAction Stop
    $signed = Set-AuthenticodeSignature -LiteralPath $setup -Certificate $cert -HashAlgorithm SHA256
    if ($signed.Status -ne "Valid") { throw "Signing the setup program failed ($($signed.Status))." }
} else {
    Write-Host "The setup program is NOT code signed." -ForegroundColor Yellow
}
Get-ChildItem (Join-Path $here "dist") -Filter "SqlScheduler-Setup-*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1 | ForEach-Object { Write-Host "Built $($_.FullName) ($([math]::Round($_.Length/1MB,0)) MB)" -ForegroundColor Green }
