#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs SQL Server 2022 Express and configures it the way the SqlScheduler stack
    needs it, then hands off to Install-SqlSchedulerStack.ps1.

.DESCRIPTION
    Run this FIRST, before Install-SqlSchedulerStack.ps1, on a box with no SQL Server yet.
    Steps:
      1. Skip cleanly if the target instance already exists.
      2. Download the SQL Server 2022 Express bootstrapper (SSEI) — ~2MB; it downloads the
         full engine package itself during install (several hundred MB).
      3. Silent install: default instance name SQLEXPRESS, Windows Authentication only
         (matches every connection string this stack uses — Integrated Security=true),
         Database Engine only (no SSAS/SSRS — this product doesn't need them).
      4. Only with -EnableNetworkAccess: enable the TCP/IP protocol and restart the service — Basic-install SQL Express
         only listens on Shared Memory/Named Pipes by default, which is enough for
         same-box connections but breaks the moment anything needs a real TCP endpoint
         (e.g. your own tooling, or SSMS from another machine).
      5. Only with -EnableNetworkAccess: start + auto-start the SQL Server Browser service — harmless for a purely local
         default-named instance, required the moment you rename the instance or connect
         to it from elsewhere.
      6. -GrantSysadminTo can still grant an account sysadmin, but SqlScheduler does not need it and it lets anyone who can edit
         a job control this whole SQL Server.

    This installs SQL Server Express itself — the box that will hold SqlScheduler's own
    control-plane databases. It does NOT touch whatever SQL Server instances your actual
    scheduled jobs/connections will target; those are registered separately via the
    Connections page, and can be any SQL Server the service account can reach.

.PARAMETER InstanceName
    Default: SQLEXPRESS. Matches every appsettings.json connection string in this repo
    (Server=.\SQLEXPRESS) — change this and update those too, or just accept the default.

.PARAMETER GrantSysadminTo
    Not needed for SqlScheduler (the stack installer grants what the services need). Grants a Windows account sysadmin.

.PARAMETER InstallerPath
    Path to an already-downloaded SQL2022-SSEI-Expr.exe, to skip the download step
    (e.g. on a machine with no internet access — copy the exe over yourself first).

.EXAMPLE
    .\Install-SqlExpress.ps1
#>
[CmdletBinding()]
param(
    [string] $InstanceName = "SQLEXPRESS",
    [string] $GrantSysadminTo,
    [string] $InstallerPath,
    # Listen on TCP/IP and start SQL Server Browser. Not needed when SqlScheduler and SQL Server share one machine.
    [switch] $EnableNetworkAccess
)

$ErrorActionPreference = "Stop"

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  OK: $msg" -ForegroundColor Green }

# Run or ship a SQL Server installer only when Windows says its signature is valid and Microsoft made it.
function Assert-MicrosoftSigned([string] $Path) {
    $s = Get-AuthenticodeSignature -LiteralPath $Path
    if ($s.Status -ne "Valid" -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation(,|$)') {
        throw "$Path does not carry a valid Microsoft signature (status: $($s.Status)). It was not run."
    }
}


# ---------------------------------------------------------------------------
# 1. Preflight / already-installed check
# ---------------------------------------------------------------------------
Write-Step "Preflight checks"

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "This script must be run as Administrator."
}
Write-Ok "Running elevated"

$existingService = Get-Service -Name "MSSQL`$$InstanceName" -ErrorAction SilentlyContinue
if ($existingService) {
    Write-Host "Instance '$InstanceName' already exists (service $($existingService.Name), status $($existingService.Status)) — skipping install." -ForegroundColor Yellow
    Write-Host "If you want a clean reinstall, remove it first (this script won't do that for you)." -ForegroundColor Yellow
    exit 0
}
Write-Ok "No existing '$InstanceName' instance found — proceeding"

# ---------------------------------------------------------------------------
# 2. Download (or use a supplied copy of) the bootstrapper
# ---------------------------------------------------------------------------
if (-not $InstallerPath) {
    # a new folder only SYSTEM and Administrators can write, so nothing can swap the file before it runs
    $downloadDir = Join-Path $env:TEMP ("sqlexpress-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $downloadDir | Out-Null
    & "$([Environment]::SystemDirectory)\icacls.exe" $downloadDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /Q | Out-Null
    $InstallerPath = Join-Path $downloadDir "SQL2022-SSEI-Expr.exe"
    Write-Step "Downloading SQL Server 2022 Express bootstrapper (~2MB) to $InstallerPath"
    Invoke-WebRequest -Uri "https://go.microsoft.com/fwlink/?linkid=2216019" -OutFile $InstallerPath
    Write-Ok "Downloaded"
} else {
    if (-not (Test-Path $InstallerPath)) { throw "InstallerPath '$InstallerPath' does not exist." }
    Write-Step "Using existing installer at $InstallerPath"
}

# ---------------------------------------------------------------------------
# 3. Silent install
# ---------------------------------------------------------------------------
Write-Step "Installing SQL Server 2022 Express (this downloads the full engine package during install — several hundred MB, can take a few minutes)"

Assert-MicrosoftSigned $InstallerPath
$installArgs = @(
    "/ACTION=Install"
    "/QUIET"
    "/IACCEPTSQLSERVERLICENSETERMS"
    "/INSTANCENAME=$InstanceName"
)
$proc = Start-Process -FilePath $InstallerPath -ArgumentList $installArgs -Wait -PassThru
if ($proc.ExitCode -ne 0) { throw "SQL Server Express install failed with exit code $($proc.ExitCode)." }
Write-Ok "SQL Server Express installed (instance: $InstanceName)"

if ($EnableNetworkAccess) {

# ---------------------------------------------------------------------------
# 4. Enable TCP/IP + restart
# ---------------------------------------------------------------------------
Write-Step "Enabling TCP/IP protocol"

# WMI-managed config lives under a version-specific SQL Server registry path; the SMO/WMI
# "ManagedComputer" object is the supported way to flip this without hand-editing the registry,
# but it needs the SQL Server WMI provider assembly. Fall back to the registry if that's not
# present (e.g. a stripped-down box) — same end state, less pretty.
try {
    $wmi = New-Object Microsoft.SqlServer.Management.Smo.Wmi.ManagedComputer
    $tcp = $wmi.ServerInstances[$InstanceName].ServerProtocols["Tcp"]
    $tcp.IsEnabled = $true
    $tcp.Alter()
    Write-Ok "TCP/IP enabled via SMO"
}
catch {
    Write-Host "  SMO WMI provider unavailable ($($_.Exception.Message)); falling back to registry." -ForegroundColor Yellow
    $verKey = Get-ChildItem "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server" -ErrorAction SilentlyContinue |
        Where-Object { $_.PSChildName -match '^\d+$' } | Select-Object -First 1
    if (-not $verKey) { throw "Could not locate the SQL Server registry hive to enable TCP/IP. Enable it manually via SQL Server Configuration Manager." }
    $tcpPath = "$($verKey.PSPath)\MSSQLServer\SuperSocketNetLib\Tcp"
    Set-ItemProperty -Path $tcpPath -Name "Enabled" -Value 1
    Write-Ok "TCP/IP enabled via registry ($tcpPath)"
}

Write-Step "Restarting SQL Server service to apply the protocol change"
Restart-Service -Name "MSSQL`$$InstanceName" -Force
Write-Ok "Service restarted"

# ---------------------------------------------------------------------------
# 5. SQL Server Browser
# ---------------------------------------------------------------------------
Write-Step "Enabling SQL Server Browser"
Set-Service -Name "SQLBrowser" -StartupType Automatic
Start-Service -Name "SQLBrowser"
Write-Ok "SQL Server Browser running and set to auto-start"

}

# ---------------------------------------------------------------------------
# 6. Optional: grant the service account sysadmin
# ---------------------------------------------------------------------------
if ($GrantSysadminTo) {
    Write-Step "Granting sysadmin to '$GrantSysadminTo' on $InstanceName"
    # Plain ADO.NET, not sqlcmd - a fresh Windows box won't have sqlcmd installed, and
    # System.Data.SqlClient is already part of every Windows/.NET install, no bundling needed.
    Write-Host "  WARNING: SqlScheduler does not need this. sysadmin lets anyone who can edit a job control this whole SQL Server." -ForegroundColor Yellow
    if ($GrantSysadminTo.StartsWith(".\")) { $GrantSysadminTo = "$env:COMPUTERNAME\" + $GrantSysadminTo.Substring(2) }
    try {
        Add-Type -AssemblyName "System.Data" -ErrorAction SilentlyContinue
        $escaped = $GrantSysadminTo.Replace("]", "]]")
        $sql = "IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$GrantSysadminTo') CREATE LOGIN [$escaped] FROM WINDOWS; ALTER SERVER ROLE sysadmin ADD MEMBER [$escaped];"
        $connection = New-Object System.Data.SqlClient.SqlConnection("Server=.\$InstanceName;Database=master;Integrated Security=true;TrustServerCertificate=true")
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $sql
        $command.ExecuteNonQuery() | Out-Null
        $connection.Close()
        Write-Ok "'$GrantSysadminTo' is now sysadmin on $InstanceName"
    }
    catch {
        Write-Host "  Failed to grant sysadmin automatically: $($_.Exception.Message)" -ForegroundColor Yellow
        Write-Host "  Grant this manually instead:" -ForegroundColor Yellow
        Write-Host "  CREATE LOGIN [$GrantSysadminTo] FROM WINDOWS; ALTER SERVER ROLE sysadmin ADD MEMBER [$GrantSysadminTo];" -ForegroundColor Yellow
    }
} else {
    Write-Host "`n(No -GrantSysadminTo passed - remember the service account needs rights to create/own the SqlScheduler databases before running Install-SqlSchedulerStack.ps1.)" -ForegroundColor Yellow
}

Write-Step "Done"
Write-Host "SQL Server Express ('$InstanceName') is installed and ready." -ForegroundColor Green
Write-Host "Next: .\Install-SqlSchedulerStack.ps1 -ServiceAccount `".\$($GrantSysadminTo -replace '^\.\\','')`" -SqlInstance `".\$InstanceName`"" -ForegroundColor Green
