<#
.SYNOPSIS
    Fetches the FULL offline SQL Server 2022 Express installer package — run this on a
    machine WITH internet access, not the offline machine.

.DESCRIPTION
    Uses Microsoft's small (~2MB) SSEI bootstrapper in /ACTION=Download mode, which
    downloads the complete standalone Database-Engine-only package (several hundred MB,
    self-contained — no further internet access needed to run it). This is the officially
    supported way to get the full package: the tiny bootstrapper always knows the current
    real download endpoint, so this never depends on a hardcoded direct-download URL that
    can go stale between SQL Server servicing updates.

    Run this ONCE, here. The resulting .exe is what gets bundled into the release package
    (see Build-ReleasePackage.ps1) and copied to the offline machine.

.PARAMETER OutputDir
    Where to save the downloaded offline installer. Default: install\offline (sibling of
    this script).

.EXAMPLE
    .\Get-OfflineSqlExpressInstaller.ps1
#>
[CmdletBinding()]
param(
    [string] $OutputDir
)

$ErrorActionPreference = "Stop"

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $OutputDir) { $OutputDir = Join-Path $scriptDir "offline" }

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  OK: $msg" -ForegroundColor Green }

# Run or ship a SQL Server installer only when Windows says its signature is valid and Microsoft made it.
function Assert-MicrosoftSigned([string] $Path) {
    $s = Get-AuthenticodeSignature -LiteralPath $Path
    if ($s.Status -ne "Valid" -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation(,|$)') {
        throw "$Path does not carry a valid Microsoft signature (status: $($s.Status)). It was not run."
    }
}


New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$downloadDir = Join-Path $env:TEMP ("sqlexpress-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $downloadDir | Out-Null
$bootstrapper = Join-Path $downloadDir "SQL2022-SSEI-Expr.exe"
Write-Step "Downloading the small SSEI bootstrapper (~2MB) to $bootstrapper"
Invoke-WebRequest -Uri "https://go.microsoft.com/fwlink/?linkid=2216019" -OutFile $bootstrapper
Write-Ok "Downloaded"

Write-Step "Downloading the FULL offline SQL Server 2022 Express package (Database Engine only, several hundred MB) to $OutputDir"
Write-Host "  This can take several minutes depending on your connection." -ForegroundColor Yellow
Assert-MicrosoftSigned $bootstrapper
$proc = Start-Process -FilePath $bootstrapper -ArgumentList @(
    "/ACTION=Download"
    "/MEDIATYPE=Core"
    "/MEDIAPATH=$OutputDir"
    "/QUIET"
    "/IACCEPTSQLSERVERLICENSETERMS"
) -Wait -PassThru
if ($proc.ExitCode -ne 0) { throw "Download failed with exit code $($proc.ExitCode)." }

$offlineExe = Get-ChildItem $OutputDir -Filter "SQLEXPR*.exe" | Select-Object -First 1
if (-not $offlineExe) { throw "Download reported success but no SQLEXPR*.exe was found in $OutputDir." }

Assert-MicrosoftSigned $offlineExe.FullName
Write-Ok "Full offline installer saved: $($offlineExe.FullName) ($([math]::Round($offlineExe.Length / 1MB, 0)) MB)"
Write-Host "`nThis file is self-contained - no internet needed to run it. Pass it to Install-SqlExpress.ps1 via -InstallerPath, or let Build-ReleasePackage.ps1 pick it up automatically from $OutputDir." -ForegroundColor Green
