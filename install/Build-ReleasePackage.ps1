<#
.SYNOPSIS
    Assembles a self-contained release package for the SqlScheduler stack - everything
    needed to install on an offline machine with no source and no .NET SDK.

.DESCRIPTION
    Run this on a build machine - needs the .NET SDK and, for the
    SQL Express piece, the full offline installer already fetched via
    Get-OfflineSqlExpressInstaller.ps1 (run that first if install\offline is empty).

    Produces a plain folder, ready to copy to the target machine, containing:

        Service\                       self-contained win-x64 publish of SqlScheduler.Service
        Web\                           self-contained win-x64 publish of SqlScheduler.Web
        db\SqlScheduler-schema.sql
        offline\SQLEXPR*.exe           the full offline SQL Server 2022 Express installer
        Install-SqlExpress.ps1/.cmd
        Install-SqlSchedulerStack.ps1/.cmd
        README-Install.txt    the whole run sequence in four commands

    On the target machine (no internet, no source, no SDK needed - everything above is
    self-contained):
        cd <copied folder>
        .\Install-SqlExpress.cmd -InstallerPath ".\offline\SQLEXPR_x64_ENU.exe"
        .\Install-SqlSchedulerStack.cmd -ServiceAccount ".\svc_sqlsched" -InstallPath (Get-Location) -PublishedOnly

.PARAMETER OutputDir
    Where to assemble the release package. Default: release\ in the checkout.

.PARAMETER SourceRoot
    Root of the checkout. Default: the folder above install\.

.PARAMETER SkipOfflineInstallerCheck
    Build the package even if install\offline has no SQLEXPR*.exe yet (you'll need to
    copy one in by hand before shipping the folder).

.EXAMPLE
    .\Build-ReleasePackage.ps1
#>
[CmdletBinding()]
param(
    [string] $OutputDir,
    [string] $SourceRoot,
    [switch] $SkipOfflineInstallerCheck,
    # Thumbprint of a code signing certificate in Cert:\CurrentUser\My. Without one the package is built unsigned and says so.
    [string] $SigningThumbprint = $env:SQLSCHED_SIGN_THUMBPRINT
)

$ErrorActionPreference = "Stop"

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  OK: $msg" -ForegroundColor Green }

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $SourceRoot) { $SourceRoot = Split-Path -Parent $scriptDir }
if (-not $OutputDir) { $OutputDir = Join-Path $SourceRoot "release" }

Write-Step "Preflight"
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { throw ".NET SDK not found on PATH." }
Write-Ok "dotnet SDK found"

$schedulerRepo = $SourceRoot

# Record which source went into this build, when the folder is a git checkout.
$commits = [ordered]@{ SqlScheduler = "unknown (not a git checkout)" }
if ((Get-Command git -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath (Join-Path $schedulerRepo ".git"))) {
    $head = (git -C $schedulerRepo rev-parse HEAD)
    $changes = @(git -C $schedulerRepo status --porcelain --untracked-files=no)
    $commits.SqlScheduler = if ($changes.Count) { "$head (with local changes)" } else { "$head" }
}

function Invoke-Signing([string[]] $Files) {
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint" -ErrorAction Stop
    foreach ($f in $Files) {
        $result = Set-AuthenticodeSignature -LiteralPath $f -Certificate $cert -HashAlgorithm SHA256
        if ($result.Status -ne "Valid") { throw "Signing failed for $f ($($result.Status): $($result.StatusMessage))." }
    }
}

$offlineDir = Join-Path $scriptDir "offline"
$offlineInstaller = Get-ChildItem $offlineDir -Filter "SQLEXPR*.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $offlineInstaller -and -not $SkipOfflineInstallerCheck) {
    throw "No offline SQL Express installer found in $offlineDir. Run Get-OfflineSqlExpressInstaller.ps1 first, or pass -SkipOfflineInstallerCheck to build without it (you'll need to add one by hand before shipping)."
}
if ($offlineInstaller) {
    $sig = Get-AuthenticodeSignature -LiteralPath $offlineInstaller.FullName
    if ($sig.Status -ne "Valid" -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation(,|$)') { throw "$($offlineInstaller.FullName) does not carry a valid Microsoft signature ($($sig.Status))." }
}
if ($offlineInstaller) { Write-Ok "Offline SQL Express installer found: $($offlineInstaller.Name) ($([math]::Round($offlineInstaller.Length / 1MB, 0)) MB)" }

if (Test-Path $OutputDir) {
    Write-Host "$OutputDir already exists - contents will be overwritten." -ForegroundColor Yellow
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# ---------------------------------------------------------------------------
# Publish both apps
# ---------------------------------------------------------------------------
$servicePublishDir = Join-Path $OutputDir "Service"
$webPublishDir     = Join-Path $OutputDir "Web"
# Clear previous publish output - a stale DLL left over from an older build would ship silently.
foreach ($d in @($servicePublishDir, $webPublishDir)) { if (Test-Path $d) { Remove-Item -Recurse -Force $d } }

Write-Step "Publishing SqlScheduler.Service (self-contained win-x64)"
dotnet publish (Join-Path $schedulerRepo "src\SqlScheduler.Service") -c Release -r win-x64 --self-contained true -o $servicePublishDir
if ($LASTEXITCODE -ne 0) { throw "Publish failed for SqlScheduler.Service." }
Write-Ok "Published to $servicePublishDir"

Write-Step "Publishing SqlScheduler.Web (self-contained win-x64)"
dotnet publish (Join-Path $schedulerRepo "src\SqlScheduler.Web") -c Release -r win-x64 --self-contained true -o $webPublishDir
if ($LASTEXITCODE -ne 0) { throw "Publish failed for SqlScheduler.Web." }
Write-Ok "Published to $webPublishDir"

# ---------------------------------------------------------------------------
# Schema scripts, renamed so Install-SqlSchedulerStack.ps1 -PublishedOnly can find them
# ---------------------------------------------------------------------------
Write-Step "Copying schema scripts"
$schemaDir = Join-Path $OutputDir "db"
New-Item -ItemType Directory -Force -Path $schemaDir | Out-Null
Copy-Item (Join-Path $schedulerRepo "db\001-schema.sql") (Join-Path $schemaDir "SqlScheduler-schema.sql") -Force
Write-Ok "Schema scripts copied"

# ---------------------------------------------------------------------------
# Install scripts + offline SQL Express installer
# ---------------------------------------------------------------------------
Write-Step "Copying install scripts"
Copy-Item (Join-Path $scriptDir "Install-SqlExpress.ps1") $OutputDir -Force
Copy-Item (Join-Path $scriptDir "Install-SqlExpress.cmd") $OutputDir -Force
Copy-Item (Join-Path $scriptDir "Install-SqlSchedulerStack.ps1") $OutputDir -Force
Copy-Item (Join-Path $scriptDir "Install-SqlSchedulerStack.cmd") $OutputDir -Force
Write-Ok "Install scripts copied"

if ($offlineInstaller) {
    Write-Step "Copying offline SQL Express installer"
    $targetOfflineDir = Join-Path $OutputDir "offline"
    New-Item -ItemType Directory -Force -Path $targetOfflineDir | Out-Null
    Copy-Item $offlineInstaller.FullName $targetOfflineDir -Force
    Write-Ok "Copied $($offlineInstaller.Name)"
}

[IO.File]::WriteAllText((Join-Path $OutputDir "build-info.json"), ($commits | ConvertTo-Json))
if ($SigningThumbprint) {
    Write-Step "Signing"
    $own = @(Get-ChildItem $servicePublishDir, $webPublishDir -Recurse -File | Where-Object { $_.Name -match '^SqlScheduler\..*\.(exe|dll)$' } | ForEach-Object FullName)
    $own += @(Get-ChildItem $OutputDir -Filter *.ps1 -File | ForEach-Object FullName)
    Invoke-Signing $own
    Write-Ok "Signed $($own.Count) files"
} else {
    Write-Host "UNSIGNED BUILD: no signing certificate was given (-SigningThumbprint or SQLSCHED_SIGN_THUMBPRINT)." -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# Install notes
# ---------------------------------------------------------------------------
Write-Step "Writing README-Install.txt"
$offlineExeName = if ($offlineInstaller) { $offlineInstaller.Name } else { "SQLEXPR_x64_ENU.exe" }
@"
SqlScheduler stack - offline install
=====================================
$(if (-not $SigningThumbprint) { "THIS BUILD IS NOT CODE SIGNED." })

Everything needed is in this folder. No internet access is required on this machine.
Run all of this from an elevated (Run as administrator) command prompt or PowerShell.

Before you start, decide on a Windows account both services will run as (it must
already exist - this doesn't create it for you), e.g. ".\svc_sqlsched".

Step 1 - Install SQL Server Express (instance name SQLEXPRESS), by hand or with:

    .\Install-SqlExpress.cmd -InstallerPath ".\offline\$offlineExeName"

If installed by hand, the account running step 2 must be a sysadmin on it. Step 2 creates
the service account's SQL login and makes it db_owner on its databases automatically.
If the instance is not .\SQLEXPRESS, add -SqlInstance "<server\instance>" to step 2.

Step 2 - Install the SqlScheduler stack (databases, config, both Windows Services).
Run this FROM INSIDE this folder (wherever you copied it to on this machine) - it
finds Service\/Web\/db\ automatically since they sit right next to this script:

    .\Install-SqlSchedulerStack.cmd -ServiceAccount ".\svc_sqlsched" -PublishedOnly

That's it. SqlScheduler.Web will be listening on http://localhost:5299 once step 2
finishes - open that in a browser on that machine to confirm. It uses Windows sign-in: the
account that ran setup, local administrators and members of the local group
"SqlScheduler Admins" are allowed.

Setup closes this folder to everyone except SYSTEM, Administrators and the service
account. Keep nothing else in it, and open install.log or config files elevated.
Copy this folder to a local folder that is not synced by OneDrive, such as
C:\SqlScheduler, before step 2: this folder becomes the install folder.

Re-running either script later (e.g. after a config change) is safe: pass -SkipSchema
to Install-SqlSchedulerStack.cmd to skip database/schema creation the second time.
"@ | Set-Content -Path (Join-Path $OutputDir "README-Install.txt") -Encoding UTF8
Write-Ok "README written"

Write-Step "Done"
Write-Host "Release package assembled at $OutputDir - copy this whole folder to the target machine." -ForegroundColor Green
if (-not $offlineInstaller) {
    Write-Host "Reminder: no offline SQL Express installer was bundled (-SkipOfflineInstallerCheck was used). Add one to $OutputDir\offline\ before shipping." -ForegroundColor Yellow
}
