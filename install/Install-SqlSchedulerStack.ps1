#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Builds and installs SqlScheduler (the scheduler service and its web page) as two Windows Services.

.DESCRIPTION
    Two ways to run this:

    A) FROM SOURCE (default) - from a checkout of this repository, with the .NET SDK.

    B) FROM A RELEASE PACKAGE (-PublishedOnly) — no source, no .NET SDK, no git needed.
       Expects $InstallPath to already contain:
           Service\SqlScheduler.Service.exe   (self-contained publish output)
           Web\SqlScheduler.Web.exe           (self-contained publish output)
           db\SqlScheduler-schema.sql
       This is exactly what Build-ReleasePackage.ps1 produces — see that script for
       assembling a package on a build machine and copying it to an offline target.

    What it does, in order:
      1. Verifies admin (+ .NET SDK and the source, unless -PublishedOnly).
      2. dotnet publish (self-contained, win-x64) SqlScheduler.Service and SqlScheduler.Web
         — skipped entirely under -PublishedOnly.
      3. Creates the SqlScheduler database on the given SQL Server
         instance and runs its schema script via plain ADO.NET (no sqlcmd
         dependency — a fresh Windows box won't have it, and this avoids needing to
         bundle/install it). A re-run over a complete schema leaves it as it is; a
         half-built one is refused.
      4. Writes appsettings.Production.json into both published outputs with the real
         connection strings, keeping other settings already in those files.
      5. Registers both as Windows Services under the given service account, with
         auto-restart-on-failure, and starts them.

.PARAMETER SqlInstance
    SQL Server instance to create the databases on. Default: .\SQLEXPRESS

.PARAMETER ServiceAccount
    Windows account the two services run as (e.g. ".\svc_sqlsched" or "CONTOSO\svc_sqlsched").
    You will be prompted for its password. Must already exist — this script does not create it.

.PARAMETER InstallPath
    Where the published apps land (from-source mode) or already live (-PublishedOnly).
    Default: C:\SqlScheduler in from-source mode; this script's own folder under
    -PublishedOnly (a release package always has Service\/Web\/db\ sitting right next
    to this script, so there's normally nothing to pass here at all).

.PARAMETER SourceRoot
    From-source mode only: the root of the checkout. Default: the folder above install\.

.PARAMETER WebPort
    Port SqlScheduler.Web listens on. Default: 5299

.PARAMETER SkipSchema
    Skip database creation/schema deployment — use when the databases already exist
    (e.g. re-running after a code update).

.PARAMETER SqlUser
    Use SQL authentication for setup: connect as this login (needs rights to create databases and logins, e.g. sa)
    instead of Windows authentication. Password from the SQLSCHED_SQL_PASSWORD environment variable. The services then
    run as a generated least-privilege login, sqlscheduler_app, whose password is stored in clear text in
    appsettings.Production.json. For SQL Server on Linux/containers, Azure SQL, or any host without Windows auth.

.PARAMETER CreateServiceAccount
    Create the local service account (".\name") with the entered password if it does not exist.

.PARAMETER PublishedOnly
    Skip the dotnet publish step and the source-repo checks; use whatever is already in
    $InstallPath (see layout above). For installing a release package with no source
    present at all.

.EXAMPLE
    .\Install-SqlSchedulerStack.ps1 -ServiceAccount ".\svc_sqlsched"

.EXAMPLE
    # Run from inside a release package folder - InstallPath defaults to that folder.
    .\Install-SqlSchedulerStack.ps1 -ServiceAccount ".\svc_sqlsched" -PublishedOnly
#>
[CmdletBinding()]
param(
    [string] $SqlInstance = ".\SQLEXPRESS",
    [Parameter(Mandatory)] [string] $ServiceAccount,
    [string] $InstallPath,
    [string] $SourceRoot,
    [int] $WebPort = 5299,
    [switch] $SkipSchema,
    [switch] $PublishedOnly,
    [string] $SqlUser,
    [switch] $CreateServiceAccount,
    [switch] $AdoptExistingDatabase
)

$ErrorActionPreference = "Stop"

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  OK: $msg" -ForegroundColor Green }

# Cryptographic random letters and digits (Get-Random is not a secure generator in Windows PowerShell 5.1).
function New-RandomText([int] $Length) {
    $chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $byte = New-Object byte[] 1
    $text = New-Object Text.StringBuilder
    while ($text.Length -lt $Length) {
        $rng.GetBytes($byte)
        if ($byte[0] -lt 248) { [void]$text.Append($chars[$byte[0] % 62]) }   # 248 = 4 x 62, so no character is favored
    }
    $rng.Dispose()
    $text.ToString()
}

# A re-run rewrites the settings it owns and keeps everything else a person added (Smtp, AllowedHosts, an extra connection string...).
function Write-Settings([string] $Path, [hashtable] $Values) {
    $existing = $null
    if (Test-Path $Path) {
        try { $existing = Get-Content -Path $Path -Raw | ConvertFrom-Json }
        catch { Copy-Item $Path "$Path.bak" -Force; Write-Host "  $Path could not be read; a copy is in $Path.bak" -ForegroundColor Yellow }
    }
    Merge-AppSettings $existing $Values | ConvertTo-Json -Depth 10 | Set-Content -Path $Path -Encoding UTF8
}

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $SourceRoot) { $SourceRoot = Split-Path -Parent $scriptDir }

# -PublishedOnly means this script is sitting inside a release package, right next to
# Service\/Web\/db\ - default InstallPath to wherever THIS script actually lives rather
# than making the caller pass a path (which a .cmd launcher can't compute for them - it
# can only forward literal text, not evaluate an expression like (Get-Location)).
if (-not $InstallPath) {
    $InstallPath = if ($PublishedOnly) { $scriptDir } else { "C:\SqlScheduler" }
}

# ---------------------------------------------------------------------------
# Runs a .sql file's batches (split on standalone "GO" lines, like sqlcmd does) via
# plain ADO.NET. No sqlcmd dependency — a fresh Windows box won't have it installed,
# and bundling/installing it just for this is unnecessary when System.Data.SqlClient
# is already part of every .NET/Windows install.
# ---------------------------------------------------------------------------
function Invoke-SqlScriptFile {
    param([string] $ConnectionString, [string] $ScriptPath)

    Add-Type -AssemblyName "System.Data" -ErrorAction SilentlyContinue
    $text = Get-Content -Path $ScriptPath -Raw
    $batches = [System.Text.RegularExpressions.Regex]::Split($text, '(?im)^\s*GO\s*$') |
        Where-Object { $_.Trim().Length -gt 0 }

    $connection = New-Object System.Data.SqlClient.SqlConnection($ConnectionString)
    try {
        $connection.Open()
        # all or nothing: a SQL restart part way must not leave a half-built database that the next run refuses
        $transaction = $connection.BeginTransaction()
        foreach ($batch in $batches) {
            $command = $connection.CreateCommand()
            $command.Transaction = $transaction
            $command.CommandText = $batch
            $command.CommandTimeout = 120
            $command.ExecuteNonQuery() | Out-Null
        }
        $transaction.Commit()
    }
    finally {
        $connection.Close()
    }
}

function Invoke-SqlScalarOnce {
    param([string] $ConnectionString, [string] $Sql)

    Add-Type -AssemblyName "System.Data" -ErrorAction SilentlyContinue
    $connection = New-Object System.Data.SqlClient.SqlConnection($ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $Sql
        $command.ExecuteScalar()
    }
    finally {
        $connection.Close()
    }
}

function Invoke-SqlNonQueryOnce {
    param([string] $ConnectionString, [string] $Sql)

    Add-Type -AssemblyName "System.Data" -ErrorAction SilentlyContinue
    $connection = New-Object System.Data.SqlClient.SqlConnection($ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $Sql
        $command.ExecuteNonQuery() | Out-Null
    }
    finally {
        $connection.Close()
    }
}

# A SQL Server setup or update running at the same time stops and restarts the instance under this script
# (seen 2026-12-04: Windows Update installing a SQL Server security update part way through an install).
function Get-SqlSetupProcess { @(Get-Process -Name "ScenarioEngine", "SQLServer20*-KB*" -ErrorAction SilentlyContinue) }

function Wait-SqlSetupFinished([int] $TimeoutMinutes = 30, [int] $PollSeconds = 15) {
    if (-not (Get-SqlSetupProcess)) { return }
    Write-Host "  A SQL Server setup or update is running on this computer. Waiting for it to finish (up to $TimeoutMinutes minutes)..." -ForegroundColor Yellow
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while (Get-SqlSetupProcess) {
        if ((Get-Date) -ge $deadline) { throw "A SQL Server setup or update is still running on this computer after $TimeoutMinutes minutes. Let it finish, then run setup again." }
        Start-Sleep -Seconds $PollSeconds
    }
}

# Waits until no SQL Server setup is running AND the instance answers. A local instance that an update left stopped is started.
function Wait-SqlServerReady([string] $ConnectionString, [string] $Instance, [int] $TimeoutMinutes = 5, [int] $PollSeconds = 10) {
    Wait-SqlSetupFinished
    $parts = $Instance.Split("\")
    $service = $null
    if ($parts[0] -in ".", "(local)", "localhost", $env:COMPUTERNAME) { $service = if ($parts.Count -gt 1) { "MSSQL`$$($parts[1])" } else { "MSSQLSERVER" } }
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ($true) {
        try { Invoke-SqlScalarOnce -ConnectionString $ConnectionString -Sql "SELECT 1" | Out-Null; return }
        catch {
            # a refused login is never retried: repeating it can lock the account
            if (-not (Test-SqlRestartError $_.Exception.Message)) { throw }
            if ($service -and $parts[0] -ne "(local)" -and -not (Get-Service -Name $service -ErrorAction SilentlyContinue)) {
                throw "There is no SQL Server instance '$Instance' on this computer. Check the instance name."
            }
            if ((Get-Date) -ge $deadline) { throw "SQL Server '$Instance' did not answer after $TimeoutMinutes minutes: $($_.Exception.Message)" }
        }
        if ($service) {
            $s = Get-Service -Name $service -ErrorAction SilentlyContinue
            if ($s -and "$($s.Status)" -eq "Stopped" -and "$($s.StartType)" -eq "Automatic") { Start-Service -Name $service -ErrorAction SilentlyContinue }
        }
        Start-Sleep -Seconds $PollSeconds
        Wait-SqlSetupFinished
    }
}

# Only what a restarting or updating SQL Server says. Anything else (a wrong login, bad SQL) fails at once.
function Test-SqlRestartError([string] $Message) {
    $Message -match "server shutdown or startup|SHUTDOWN is in progress|script upgrade mode|transport-level error|network-related or instance-specific|Connection Timeout Expired"
}

# The statements run through this are safe to repeat (each one checks before it creates).
function Invoke-SqlWithRetry([string] $ConnectionString, [scriptblock] $Action) {
    for ($try = 1; ; $try++) {
        try { return (& $Action) }
        catch {
            if ($try -ge 3 -or -not (Test-SqlRestartError $_.Exception.Message)) { throw }
            Write-Host "  SQL Server restarted during setup. Waiting for it, then trying again..." -ForegroundColor Yellow
            $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($ConnectionString)
            $b["Initial Catalog"] = "master"
            Wait-SqlServerReady -ConnectionString $b.ConnectionString -Instance $b["Data Source"]
        }
    }
}

function Invoke-SqlScalar {
    param([string] $ConnectionString, [string] $Sql)
    Invoke-SqlWithRetry -ConnectionString $ConnectionString -Action { Invoke-SqlScalarOnce -ConnectionString $ConnectionString -Sql $Sql }
}

function Invoke-SqlNonQuery {
    param([string] $ConnectionString, [string] $Sql)
    Invoke-SqlWithRetry -ConnectionString $ConnectionString -Action { Invoke-SqlNonQueryOnce -ConnectionString $ConnectionString -Sql $Sql }
}

# ".\name" and "THISPC\name" are the same account; compare and look accounts up in one spelling.
function Get-QualifiedAccountName([string] $Name) {
    $n = $Name.Trim()
    if ($n.StartsWith(".\")) { return "$env:COMPUTERNAME\" + $n.Substring(2) }
    return $n
}

# Windows hands back nothing when the password box is cancelled, and New-Service with no credential
# silently installs as LocalSystem. A changed user name would register the services under one account
# while the SQL and logon rights go to the other.
function Assert-ServiceCredential([pscredential] $Credential, [string] $Account) {
    if (-not $Credential) { throw "No password entered (the password box was cancelled). Nothing was changed. Run it again." }
    if ($Credential.Password.Length -eq 0) { throw "The password for $Account is empty. Nothing was changed. Run it again." }
    if ((Get-QualifiedAccountName $Credential.UserName) -ne (Get-QualifiedAccountName $Account)) {
        throw "The password box came back with user '$($Credential.UserName)' but the service account is '$Account'. Nothing was changed. Run it again with -ServiceAccount set to the account you want."
    }
}

# ".\name" and a bare name are local accounts; name@domain has no separate domain.
function Split-SignInName([string] $Account) {
    $n = $Account.Trim()
    $slash = $n.IndexOf("\")
    if ($slash -ge 0) { return @{ Domain = $n.Substring(0, $slash); User = $n.Substring($slash + 1) } }
    if ($n.Contains("@")) { return @{ Domain = $null; User = $n } }
    @{ Domain = "."; User = $n }
}

# The Win32 error of a Windows sign-in with this password: 0 = accepted. A network sign-in, so it needs no "Log on as a
# service" right and starts nothing.
function Get-SignInError([pscredential] $Credential) {
    if (-not ("ServiceSignIn" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class ServiceSignIn {
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    public static int Check(string user, string domain, string password) {
        IntPtr token;
        if (!LogonUser(user, domain, password, 3, 0, out token)) return Marshal.GetLastWin32Error();
        CloseHandle(token);
        return 0;
    }
}
"@
    }
    $parts = Split-SignInName $Credential.UserName
    # [NullString]: PowerShell would otherwise pass an empty string, and name@domain needs a true null domain
    $domain = if ($parts.Domain) { $parts.Domain } else { [NullString]::Value }
    [ServiceSignIn]::Check($parts.User, $domain, $Credential.GetNetworkCredential().Password)
}

# 1385 (this sign-in type is not allowed for the account) is only said once the password was found right.
function Assert-ServicePassword([pscredential] $Credential, [string] $Account) {
    $code = Get-SignInError $Credential
    if ($code -in 0, 1385) { return }
    $why = (New-Object ComponentModel.Win32Exception($code)).Message
    throw "Windows did not accept the password for $Account ($why). Nothing was changed. Check the password and run setup again."
}

# What a service waits for at startup (for example SQL Server), so that registering it again can keep it.
function Get-ServiceDependencies([string] $Name) {
    $item = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -ErrorAction SilentlyContinue
    @($item.DependOnService | Where-Object { $_ })
}

# The stored FailureActions value holds the number of actions in its fourth 32-bit field.
function Test-HasRestartActions([byte[]] $FailureActions) {
    [bool] ($FailureActions -and $FailureActions.Length -ge 16 -and [BitConverter]::ToUInt32($FailureActions, 12) -gt 0)
}

# The installer stops the services before it runs this script: a refusal must not leave them stopped.
function Start-StoppedServices {
    foreach ($n in "SqlScheduler", "SqlScheduler.Web") {
        if (Get-Service -Name $n -ErrorAction SilentlyContinue) { Start-Service -Name $n -ErrorAction SilentlyContinue }
    }
}

function Assert-AccountExists([string] $Account) {
    try { (New-Object System.Security.Principal.NTAccount(Get-QualifiedAccountName $Account)).Translate([System.Security.Principal.SecurityIdentifier]) | Out-Null }
    catch { throw "The account '$Account' does not exist. Nothing was changed. Create it first, or tick 'Create this local account' in setup (-CreateServiceAccount)." }
}

# Why this account must not run the services, or $null. Whoever edits a job runs code as this account, so it must not be
# a built-in account or a local administrator. (Only direct members of Administrators are seen.)
function Get-ServiceAccountProblem([string] $Sid, [string[]] $AdminSids) {
    if ($Sid -in "S-1-5-18", "S-1-5-19", "S-1-5-20") { return "is a built-in Windows account" }
    if ($Sid -like "S-1-5-21-*-500") { return "is the built-in Administrator account" }
    if ($AdminSids -contains $Sid) { return "is a member of the local Administrators group" }
    $null
}

# An existing database can already let someone add jobs that run as the service account: through its owner, through members
# and grants inside it, or through a trigger. Use one only when none of that is there, or with -AdoptExistingDatabase.
function Assert-DatabaseIsSafeToUse([string] $ConnectionString, [string] $Database, [string[]] $AllowedLogins = @()) {
    $dbLit = $Database.Replace("'", "''")
    $state = [string](Invoke-SqlScalar -ConnectionString $ConnectionString -Sql "SELECT CASE WHEN DB_ID(N'$dbLit') IS NULL THEN 'missing' WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) = 5 THEN 'azure' WHEN EXISTS (SELECT 1 FROM sys.databases WHERE name = N'$dbLit' AND (owner_sid = 0x01 OR owner_sid = SUSER_SID() OR IS_SRVROLEMEMBER('sysadmin', SUSER_SNAME(owner_sid)) = 1)) THEN 'owner ok' ELSE 'owner' END")
    if ($state -eq "missing") { return }
    $problems = @()
    if ($state -eq "azure") {
        # Azure SQL Database has no cross-database path, so a trigger in Results cannot reach the jobs. The other two hold the jobs
        # themselves, and setup cannot see who can change them there.
        if ($Database -ne "Results") { $problems += "it is on Azure SQL Database, where setup cannot check who can change it" }
    } else {
        if ($state -eq "owner") { $problems += "its owner is not a sysadmin" }
        # one line per finding: "login|what"; a trigger has no login
        $found = [string](Invoke-SqlScalar -ConnectionString (New-ConnStr $Database $SqlUser $sqlAdminPassword) -Sql @'
SELECT STUFF((SELECT N';' + x FROM (
    SELECT ISNULL(SUSER_SNAME(m.sid), m.name) COLLATE DATABASE_DEFAULT + N'|is in ' + r.name COLLATE DATABASE_DEFAULT AS x
    FROM sys.database_role_members rm
    JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
    JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
    WHERE r.name IN (N'db_owner', N'db_ddladmin', N'db_datawriter', N'db_securityadmin', N'db_accessadmin') AND m.principal_id <> 1
    UNION ALL
    SELECT ISNULL(SUSER_SNAME(g.sid), g.name) COLLATE DATABASE_DEFAULT + N'|has ' + p.permission_name COLLATE DATABASE_DEFAULT
    FROM sys.database_permissions p
    JOIN sys.database_principals g ON g.principal_id = p.grantee_principal_id
    WHERE p.state IN ('G', 'W') AND g.principal_id <> 1
      AND p.permission_name IN (N'INSERT', N'UPDATE', N'DELETE', N'ALTER', N'CONTROL', N'TAKE OWNERSHIP', N'IMPERSONATE', N'EXECUTE',
                                N'ALTER ANY SCHEMA', N'ALTER ANY USER', N'ALTER ANY ROLE', N'CREATE TABLE', N'CREATE PROCEDURE')
    UNION ALL
    SELECT N'|has the trigger ' + t.name COLLATE DATABASE_DEFAULT FROM sys.triggers t WHERE t.is_ms_shipped = 0
) z FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N'')
'@)
        $allowed = @($AllowedLogins | Where-Object { $_ })
        foreach ($row in ($found -split ";" | Where-Object { $_ })) {
            $who, $what = $row -split "\|", 2
            if (-not $who -or $who -notin $allowed) { $problems += ("$who $what").Trim() }
        }
    }
    if ($problems -and -not $AdoptExistingDatabase) {
        throw "The database '$Database' already exists, and someone other than administrators and the service could add jobs that run as the service account: $($problems -join '; '). Nothing was changed. Drop it, fix this, or run again with -AdoptExistingDatabase if you trust them."
    }
    if ($problems) { Write-Host "  Using '$Database' although $($problems -join '; ') (-AdoptExistingDatabase)" -ForegroundColor Yellow }
    elseif ($state -ne "azure") { Set-DatabaseOwnerToSa -ConnectionString $ConnectionString -Database $Database }
}

# sa as the owner, so the check above still passes after the account that ran setup is removed. Only a sysadmin can do it.
function Set-DatabaseOwnerToSa([string] $ConnectionString, [string] $Database) {
    $dbLit = $Database.Replace("'", "''")
    Invoke-SqlNonQuery -ConnectionString $ConnectionString -Sql "IF CAST(SERVERPROPERTY('EngineEdition') AS int) <> 5 AND IS_SRVROLEMEMBER('sysadmin') = 1 AND EXISTS (SELECT 1 FROM sys.databases WHERE name = N'$dbLit' AND owner_sid <> 0x01) BEGIN DECLARE @sql nvarchar(max) = N'ALTER AUTHORIZATION ON DATABASE::' + QUOTENAME(N'$dbLit') + N' TO ' + QUOTENAME(SUSER_SNAME(0x01)); EXEC (@sql); END"
}

# Setup owns only a few settings in each appsettings.Production.json. Everything else you added is kept.
function Merge-AppSettings($Existing, [hashtable] $Owned) {
    if ($null -eq $Existing) { $Existing = New-Object psobject }
    foreach ($key in $Owned.Keys) {
        $value = $Owned[$key]
        if ($value -is [hashtable] -and $Existing.PSObject.Properties[$key] -and $Existing.$key -is [psobject]) {
            $Existing.$key = Merge-AppSettings $Existing.$key $value
        } else {
            $Existing | Add-Member -NotePropertyName $key -NotePropertyValue $value -Force
        }
    }
    $Existing
}

# Deploy = none of the script's tables exist, Skip = all of them do (a re-run). Anything between is a
# half-built database, which must not be reported as fine.
function Get-SchemaAction([string[]] $Expected, [string[]] $Present) {
    $missing = @($Expected | Where-Object { $Present -notcontains $_ })
    if ($missing.Count -eq $Expected.Count) { return "Deploy" }
    if ($missing.Count -eq 0) { return "Skip" }
    throw "the database holds only some of the tables (missing: $($missing -join ', ')). Drop or repair it, then run setup again."
}

function Install-Schema([string] $Name, [string] $ConnectionString, [string] $ScriptPath) {
    $expected = @([regex]::Matches((Get-Content -Path $ScriptPath -Raw), '(?im)^\s*CREATE\s+TABLE\s+(?:\[?dbo\]?\.)?\[?(\w+)') | ForEach-Object { $_.Groups[1].Value })
    $list = [string](Invoke-SqlScalar -ConnectionString $ConnectionString -Sql "SELECT ISNULL(STUFF((SELECT ',' + name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') FOR XML PATH('')), 1, 1, ''), '')")
    try {
        if ((Get-SchemaAction -Expected $expected -Present ($list -split ',')) -eq "Skip") {
            Write-Ok "$Name schema already there - left as it is"
            return
        }
        Invoke-SqlScriptFile -ConnectionString $ConnectionString -ScriptPath $ScriptPath
    }
    catch { throw "$Name schema deployment failed: $($_.Exception.Message)" }
    Write-Ok "$Name schema deployed"
}

# ---------------------------------------------------------------------------
# 1. Preflight
# ---------------------------------------------------------------------------
Write-Step "Preflight checks"

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "This script must be run as Administrator (service creation requires it)."
}
Write-Ok "Running elevated"

# before anything is changed
Wait-SqlSetupFinished

$servicePublishDir = Join-Path $InstallPath "Service"
$webPublishDir     = Join-Path $InstallPath "Web"
$schemaDir         = Join-Path $InstallPath "db"

if (-not $PublishedOnly) {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { throw ".NET SDK not found on PATH. Install it first, or pass -PublishedOnly if $InstallPath already has a release package." }
    Write-Ok "dotnet SDK found: $($dotnet.Source)"

    $schedulerRepo = $SourceRoot
    if (-not (Test-Path (Join-Path $schedulerRepo "src\SqlScheduler.Service"))) { throw "No source found under $SourceRoot (pass -SourceRoot, or -PublishedOnly if installing a release package)." }
    $schedulerSchemaPath = Join-Path $schedulerRepo "db\001-schema.sql"
} else {
    Write-Step "Skipping source/SDK checks (-PublishedOnly)"
    $schedulerSchemaPath = Join-Path $schemaDir "SqlScheduler-schema.sql"
}

# The EXE installer (SqlScheduler.iss) passes the password it collected in its wizard through this
# environment variable -- never on the command line, where any process could read it. Run by hand
# with it unset, the script prompts as before.
# INVARIANT: when both services are already registered with this account and start the programs this setup installs, they stay
# registered (never deleted), password typed or not. A typed password is checked, then only the password is changed.
$registered = @("SqlScheduler", "SqlScheduler.Web" | ForEach-Object { (Get-CimInstance Win32_Service -Filter "Name='$_'" -ErrorAction SilentlyContinue).StartName } | Where-Object { $_ })
$keepRegistration = $registered.Count -eq 2 -and -not ($registered | Where-Object { (Get-QualifiedAccountName $_) -ne (Get-QualifiedAccountName $ServiceAccount) })
# ... and they point at the programs this setup installs: otherwise the old ones would be restarted and called updated
foreach ($pair in @(@("SqlScheduler", (Join-Path $servicePublishDir "SqlScheduler.Service.exe")), @("SqlScheduler.Web", (Join-Path $webPublishDir "SqlScheduler.Web.exe")))) {
    $path = "$((Get-CimInstance Win32_Service -Filter "Name='$($pair[0])'" -ErrorAction SilentlyContinue).PathName)".Trim().Trim('"')
    if ($path -ne $pair[1]) { $keepRegistration = $false }
}
$cred = $null
if ($env:SQLSCHED_SVC_PASSWORD) {
    $cred = New-Object System.Management.Automation.PSCredential($ServiceAccount, (ConvertTo-SecureString $env:SQLSCHED_SVC_PASSWORD -AsPlainText -Force))
    $env:SQLSCHED_SVC_PASSWORD = $null
} elseif (-not $keepRegistration) {
    if ([Environment]::GetCommandLineArgs() | Where-Object { $_ -match '^-noni' }) {
        # Run by the EXE installer (-NonInteractive): Get-Credential cannot prompt there and fails with a confusing error.
        # Nothing has been changed by this script yet; start the services the installer stopped, then say plainly what is missing.
        Start-StoppedServices
        throw "The service account password is missing. Both services must be registered again (new install, other account, or other program folder), and that needs the password. Run setup again and type it, or set SQLSCHED_SVC_PASSWORD for a silent install."
    }
    $cred = Get-Credential -UserName $ServiceAccount -Message "Password for the service account both services will run as"
}
if ($cred -or -not $keepRegistration) {
    Assert-ServiceCredential -Credential $cred -Account $ServiceAccount
    # Checked BEFORE anything is stopped or deleted: a mistyped password used to leave both services re-registered and stopped.
    # A local account this run is about to create has no password to check yet.
    $name = Split-SignInName (Get-QualifiedAccountName $ServiceAccount)
    $willCreate = $CreateServiceAccount -and $name.Domain -eq $env:COMPUTERNAME -and -not (Get-LocalUser -Name $name.User -ErrorAction SilentlyContinue)
    if (-not $willCreate) {
        try { Assert-ServicePassword -Credential $cred -Account $ServiceAccount }
        catch { Start-StoppedServices; throw }
    }
}
# "THISPC\name" means the same as ".\name"; the local-account steps below look for ".\".
if ($ServiceAccount.StartsWith("$env:COMPUTERNAME\", [StringComparison]::OrdinalIgnoreCase)) {
    $ServiceAccount = ".\" + $ServiceAccount.Substring($env:COMPUTERNAME.Length + 1)
}

# Optional (EXE installer checkbox): create the local service account when it does not exist yet.
# Never done unless asked -- a missing account otherwise fails later with a clear "account not found".
if ($CreateServiceAccount -and -not $keepRegistration -and $ServiceAccount.StartsWith(".\")) {
    $localName = $ServiceAccount.Substring(2)
    if (-not (Get-LocalUser -Name $localName -ErrorAction SilentlyContinue)) {
        Write-Step "Creating local account $localName"
        New-LocalUser -Name $localName -Password $cred.Password -PasswordNeverExpires -UserMayNotChangePassword -Description "SqlScheduler services" | Out-Null
        Write-Ok "Created $localName"
    }
}
# Before any database work: a missing account used to fail only after the databases were built.
Assert-AccountExists $ServiceAccount
$accountSid = (New-Object System.Security.Principal.NTAccount(Get-QualifiedAccountName $ServiceAccount)).Translate([System.Security.Principal.SecurityIdentifier]).Value
$adminSids = @()
try { $adminSids = @(Get-LocalGroupMember -SID "S-1-5-32-544" -ErrorAction Stop | ForEach-Object { $_.SID.Value }) }
catch { Write-Host "  Could not list local administrators; check by hand that $ServiceAccount is not one." -ForegroundColor Yellow }
$accountProblem = Get-ServiceAccountProblem -Sid $accountSid -AdminSids $adminSids
if ($accountProblem) {
    # an upgrade of an install that already runs this way must not fail half way: say so loudly instead
    $running = (Get-CimInstance Win32_Service -Filter "Name='SqlScheduler'" -ErrorAction SilentlyContinue).StartName
    if (-not $running -or (Get-QualifiedAccountName $running) -ne (Get-QualifiedAccountName $ServiceAccount)) {
        throw "$ServiceAccount $accountProblem. Anyone who can edit a job would get its rights. Nothing was changed. Use an ordinary account made for SqlScheduler."
    }
    Write-Host "  WARNING: $ServiceAccount $accountProblem. Move SqlScheduler to an ordinary account." -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# The services run whatever sits in the install folder, and the config files there hold passwords. A folder made under a
# drive root inherits "any signed-in user may modify", so the folder gets its own permissions: SYSTEM and
# Administrators full control, the service account read and run, nobody else anything.
# ---------------------------------------------------------------------------
# A link would send the permission changes to some other place on the machine. Any other reparse point is a cloud
# placeholder (OneDrive and the like): files that change whenever the cloud copy does, so no place for a service.
function Get-InstallItemProblem($Item) {
    if ($Item.LinkType -in "Junction", "SymbolicLink", "HardLink") { return "link" }
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return "cloud" }
    $null
}

# A user who can rename or delete a folder ABOVE the install folder can swap the whole install, whatever its own permissions.
function Find-RenameableParent([string] $Path) {
    $everyone = "S-1-5-11", "S-1-5-32-545", "S-1-1-0"
    $risky = [Security.AccessControl.FileSystemRights]"Delete, DeleteSubdirectoriesAndFiles"
    $parent = Split-Path -Parent $Path
    while ($parent) {
        $rules = (Get-Acl -LiteralPath $parent).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        if ($rules | Where-Object { $_.AccessControlType -eq "Allow" -and $everyone -contains $_.IdentityReference.Value -and
                ($_.FileSystemRights -band $risky) -and -not ($_.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) }) {
            return $parent
        }
        $parent = Split-Path -Parent $parent
    }
    $null
}

function Protect-InstallFolder {
    param([string] $Path, [string] $Account, [string] $OwnerSid = "S-1-5-32-544")

    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($full.Length -le 2 -or $full -eq [IO.Path]::GetPathRoot($Path).TrimEnd('\')) {
        throw "The install folder cannot be a whole drive or share ($Path). Use a folder of its own."
    }
    if (-not (Test-Path -LiteralPath $full)) { New-Item -ItemType Directory -Path $full -Force | Out-Null }

    $open = Find-RenameableParent $full
    if ($open) {
        throw "Any signed-in user can rename or delete '$open', which holds $full, and so could swap the whole install. Nothing was changed. Install under Program Files, or in a folder directly under a drive such as C:\SqlScheduler."
    }

    # Changing permissions takes them away from everything else in the folder, so it must hold only SqlScheduler.
    $ours = '^(Service|Web|db|offline|install\.log|README-Install\.txt|Install-(SqlExpress|SqlSchedulerStack)\.(ps1|cmd)|unins\d+\.(exe|dat|msg))$'
    $foreign = @(Get-ChildItem -LiteralPath $full -Force | Where-Object { $_.Name -notmatch $ours } | ForEach-Object { $_.Name })
    if ($foreign.Count) {
        throw "The install folder $full also holds: $(($foreign | Select-Object -First 5) -join ', '). Nothing was changed. Move those elsewhere or install into a folder of its own."
    }

    $pending = New-Object System.Collections.Stack
    $pending.Push((Get-Item -LiteralPath $full -Force))
    while ($pending.Count) {
        $item = $pending.Pop()
        switch (Get-InstallItemProblem $item) {
            "link"  { throw "$($item.FullName) is a link or junction. Nothing was changed. Remove it and run setup again." }
            "cloud" { throw "$full is kept in sync by OneDrive or a similar service ($($item.Name)). Nothing was changed. Copy the folder to a local folder that is not synced, for example C:\SqlScheduler, and run setup from there." }
        }
        if ($item.PSIsContainer) { Get-ChildItem -LiteralPath $item.FullName -Force | ForEach-Object { $pending.Push($_) } }
    }

    $name = if ($Account.StartsWith(".\")) { "$env:COMPUTERNAME\" + $Account.Substring(2) } else { $Account }
    $serviceSid = (New-Object System.Security.Principal.NTAccount($name)).Translate([System.Security.Principal.SecurityIdentifier]).Value

    $icacls = Join-Path ([Environment]::SystemDirectory) "icacls.exe"
    function Invoke-Icacls([string[]] $Arguments) {
        $out = & $icacls @Arguments 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Could not set permissions on $full (icacls $($Arguments -join ' ')): $out" }
    }
    # Owner first: whoever owns a file can always give themselves access again.
    Invoke-Icacls @($full, "/setowner", "*$OwnerSid", "/T", "/L", "/Q")
    Invoke-Icacls @($full, "/reset", "/L", "/Q")
    Invoke-Icacls @($full, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*${serviceSid}:(OI)(CI)RX", "/Q")
    if (Get-ChildItem -LiteralPath $full -Force | Select-Object -First 1) { Invoke-Icacls @("$full\*", "/reset", "/T", "/L", "/Q") }
}

# Before publishing or running anything from the folder.
Write-Step "Locking down $InstallPath"
Protect-InstallFolder -Path $InstallPath -Account $ServiceAccount
Write-Ok "Only SYSTEM and Administrators can change it; $ServiceAccount can read and run it"

# ---------------------------------------------------------------------------
# 2. Publish
# ---------------------------------------------------------------------------
if (-not $PublishedOnly) {
    # Start from empty Service and Web folders, so no file from an earlier build (or put there by someone else) survives.
    # The two config files are kept: the web app's Access list is read from its config below.
    foreach ($n in "SqlScheduler.Web", "SqlScheduler") { Stop-Service -Name $n -Force -ErrorAction SilentlyContinue }
    $keptConfig = @{}
    foreach ($cfg in (Join-Path $servicePublishDir "appsettings.Production.json"), (Join-Path $webPublishDir "appsettings.Production.json")) {
        if (Test-Path -LiteralPath $cfg) { $keptConfig[$cfg] = [IO.File]::ReadAllBytes($cfg) }
    }
    foreach ($d in $servicePublishDir, $webPublishDir) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } }

    Write-Step "Publishing SqlScheduler.Service (self-contained win-x64)"
    dotnet publish (Join-Path $schedulerRepo "src\SqlScheduler.Service") `
        -c Release -r win-x64 --self-contained true -o $servicePublishDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for SqlScheduler.Service." }
    Write-Ok "Published to $servicePublishDir"

    Write-Step "Publishing SqlScheduler.Web (self-contained win-x64)"
    dotnet publish (Join-Path $schedulerRepo "src\SqlScheduler.Web") `
        -c Release -r win-x64 --self-contained true -o $webPublishDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for SqlScheduler.Web." }
    Write-Ok "Published to $webPublishDir"
    foreach ($cfg in $keptConfig.Keys) { [IO.File]::WriteAllBytes($cfg, $keptConfig[$cfg]) }
} else {
    Write-Step "Using existing published output under $InstallPath"
    foreach ($p in @($servicePublishDir, $webPublishDir)) {
        if (-not (Test-Path $p)) { throw "$p does not exist — cannot use -PublishedOnly." }
    }
}

# ---------------------------------------------------------------------------
# 3. Database + schema
# ---------------------------------------------------------------------------
# SQL-login mode (-SqlUser): the setup connection uses that login (needs rights to create databases and
# logins, e.g. sa). The password comes from SQLSCHED_SQL_PASSWORD, never the command line. Default is
# Windows authentication as the elevated user running this script.
function New-ConnStr([string] $Db, [string] $User, [string] $Password) {
    $b = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $b["Data Source"] = $SqlInstance; $b["Initial Catalog"] = $Db; $b["TrustServerCertificate"] = $true
    if ($User) { $b["User ID"] = $User; $b["Password"] = $Password } else { $b["Integrated Security"] = $true }
    $b.ConnectionString
}
$sqlAdminPassword = $env:SQLSCHED_SQL_PASSWORD
$env:SQLSCHED_SQL_PASSWORD = $null
if ($SqlUser -and -not $sqlAdminPassword) { throw "-SqlUser needs the password in the SQLSCHED_SQL_PASSWORD environment variable." }
$schedulerConnStr  = New-ConnStr "SqlScheduler"      $SqlUser $sqlAdminPassword
$masterConnStr     = New-ConnStr "master"            $SqlUser $sqlAdminPassword
# who may already be in the databases on a re-run: the service's own login, the SQL-login mode app login, and whoever runs setup
$knownLogins = @("sqlscheduler_app", $SqlUser, [Security.Principal.WindowsIdentity]::GetCurrent().Name,
    $(if ($ServiceAccount.StartsWith(".\")) { "$env:COMPUTERNAME\" + $ServiceAccount.Substring(2) } else { $ServiceAccount }))
# Changing the service account: the one the service is registered with now was put in the databases by an earlier setup.
# It is accepted here and removed from them once the new account is in.
$previousAccount = (Get-CimInstance Win32_Service -Filter "Name='SqlScheduler'" -ErrorAction SilentlyContinue).StartName
if ($previousAccount) { $previousAccount = Get-QualifiedAccountName $previousAccount; $knownLogins += $previousAccount }
$accountChanged = $previousAccount -and $previousAccount -ne (Get-QualifiedAccountName $ServiceAccount)
# Old accounts still to be removed are remembered here (only administrators can write it) until the removal has happened, so a
# setup that fails half way through a change can simply be run again.
$stateKey = "HKLM:\SOFTWARE\SqlScheduler"
$pending = @()
if (Test-Path $stateKey) { $pending = @((Get-ItemProperty -Path $stateKey -ErrorAction SilentlyContinue).AccountsToRemove | Where-Object { $_ }) }
if ($accountChanged) { $pending += $previousAccount }
$oldAccounts = @($pending | Sort-Object -Unique | Where-Object { $_ -ne (Get-QualifiedAccountName $ServiceAccount) })
$knownLogins += $oldAccounts

Wait-SqlServerReady -ConnectionString $masterConnStr -Instance $SqlInstance

if ($accountChanged) {
    Write-Host "  The service account changes from $previousAccount. Saved SQL login and Windows account passwords cannot be read by the new account: type them again in the web page." -ForegroundColor Yellow
}

if (-not $SkipSchema) {
    foreach ($p in @($schedulerSchemaPath)) {
        if (-not (Test-Path $p)) { throw "Schema script not found: $p" }
    }

    Assert-DatabaseIsSafeToUse -ConnectionString $masterConnStr -Database "SqlScheduler" -AllowedLogins $knownLogins
    Write-Step "Creating databases on $SqlInstance"
    Invoke-SqlNonQuery -ConnectionString $masterConnStr -Sql "IF DB_ID('SqlScheduler') IS NULL CREATE DATABASE [SqlScheduler]"
    Set-DatabaseOwnerToSa -ConnectionString $masterConnStr -Database "SqlScheduler"
    Write-Ok "Database present"

    Write-Step "Deploying SqlScheduler schema"
    Install-Schema -Name "SqlScheduler" -ConnectionString $schedulerConnStr -ScriptPath $schedulerSchemaPath
} else {
    Write-Step "Skipping database/schema deployment (-SkipSchema)"
}

# Both services connect with Integrated Security AS the service account, so that account
# needs its own SQL login + db_owner on it. Without this every start fails with
# "Login failed" (it only worked before when Install-SqlExpress -GrantSysadminTo was used).
$appSchedulerConnStr = $schedulerConnStr      # what the services are given (Windows mode: same, Integrated Security)
if (-not $SqlUser) {
    $sqlLoginName = if ($ServiceAccount.StartsWith(".\")) { "$env:COMPUTERNAME\" + $ServiceAccount.Substring(2) } else { $ServiceAccount }
    $sqlLoginEsc = $sqlLoginName.Replace("]", "]]")
    $sqlLoginLit = $sqlLoginName.Replace("'", "''")
    Write-Step "Granting SQL access to $sqlLoginName"
    # A Windows account that was deleted and made again with the same name has a NEW sid. A SQL login left from the old one
    # still carries the old sid, so the account could never sign in. Drop it so it is made again below; the database users
    # it leaves behind are re-attached to the new login in the loop.
    $accountSidHex = $null
    try {
        $sidBytes = New-Object byte[] 68
        ([System.Security.Principal.NTAccount]$sqlLoginName).Translate([System.Security.Principal.SecurityIdentifier]).GetBinaryForm($sidBytes, 0)
        $sidLen = 8 + 4 * $sidBytes[1]
        $accountSidHex = "0x" + (($sidBytes[0..($sidLen - 1)] | ForEach-Object { $_.ToString("X2") }) -join "")
    } catch { Write-Host "  (could not read the account's SID; skipping the stale-login check: $($_.Exception.Message))" }
    if ($accountSidHex) {
        Invoke-SqlNonQuery -ConnectionString $masterConnStr -Sql "IF SUSER_ID(N'$sqlLoginLit') IS NOT NULL AND SUSER_SID(N'$sqlLoginLit') <> $accountSidHex DROP LOGIN [$sqlLoginEsc]"
    }
    Invoke-SqlNonQuery -ConnectionString $masterConnStr -Sql "IF SUSER_ID(N'$sqlLoginLit') IS NULL CREATE LOGIN [$sqlLoginEsc] FROM WINDOWS"
    foreach ($cs in @($schedulerConnStr)) {
        Invoke-SqlNonQuery -ConnectionString $cs -Sql "IF USER_ID(N'$sqlLoginLit') IS NULL CREATE USER [$sqlLoginEsc] FOR LOGIN [$sqlLoginEsc] ELSE ALTER USER [$sqlLoginEsc] WITH LOGIN = [$sqlLoginEsc]; ALTER ROLE db_owner ADD MEMBER [$sqlLoginEsc];"
    }
    Write-Ok "$sqlLoginName is db_owner on SqlScheduler"
} else {
    # SQL-login mode: the services must not run as the admin login (sa), so give them their own login that is
    # db_owner on its own databases only. Its password is generated here and rotated on every run (so an upgrade
    # simply rewrites it into the config); it is stored in clear text in appsettings.Production.json, which is
    # the cost of not using Windows authentication.
    $appLogin = "sqlscheduler_app"
    $appPassword = "Aa1!" + (-join (New-RandomText 28))
    Write-Step "Creating SQL login $appLogin for the services (SQL-login mode)"
    Invoke-SqlNonQuery -ConnectionString $masterConnStr -Sql "IF SUSER_ID(N'$appLogin') IS NULL CREATE LOGIN [$appLogin] WITH PASSWORD = N'$appPassword' ELSE ALTER LOGIN [$appLogin] WITH PASSWORD = N'$appPassword'"
    foreach ($cs in @($schedulerConnStr)) {
        Invoke-SqlNonQuery -ConnectionString $cs -Sql "IF USER_ID(N'$appLogin') IS NULL CREATE USER [$appLogin] FOR LOGIN [$appLogin]; ALTER ROLE db_owner ADD MEMBER [$appLogin];"
    }
    $appSchedulerConnStr  = New-ConnStr "SqlScheduler"     $appLogin $appPassword
    Write-Ok "$appLogin is db_owner on SqlScheduler"
}

# ---------------------------------------------------------------------------
# 3b. Results database: where T-SQL jobs that "save the rows they return" put them. Separate from the control database so saved results
#     can never crowd out job definitions and history (SQL Express caps each database at 10 GB). Runs on every install AND upgrade
#     (it is not part of -SkipSchema), is idempotent, and never takes over a database it did not create.
# ---------------------------------------------------------------------------
Write-Step "Results database"
$resultsConnStr = New-ConnStr "Results" $SqlUser $sqlAdminPassword
# a pre-made Results database could carry triggers that run as the service login: same rule as the other two
Assert-DatabaseIsSafeToUse -ConnectionString $masterConnStr -Database "Results" -AllowedLogins $knownLogins
$resultsExists = [int](Invoke-SqlScalar -ConnectionString $masterConnStr -Sql "SELECT COUNT(*) FROM sys.databases WHERE name = N'Results'")
if ($resultsExists -eq 0) {
    Invoke-SqlNonQuery -ConnectionString $masterConnStr -Sql "IF DB_ID(N'Results') IS NULL CREATE DATABASE [Results]; ALTER DATABASE [Results] SET RECOVERY SIMPLE;"
    Set-DatabaseOwnerToSa -ConnectionString $masterConnStr -Database "Results"
    Invoke-SqlNonQuery -ConnectionString $resultsConnStr -Sql "EXEC sp_addextendedproperty @name = N'SqlSchedulerResults', @value = N'1';"
    Write-Ok "Created database Results (simple recovery)"
} else {
    $ours = [int](Invoke-SqlScalar -ConnectionString $resultsConnStr -Sql "SELECT COUNT(*) FROM sys.extended_properties WHERE class = 0 AND name = N'SqlSchedulerResults'")
    if ($ours -eq 0) {
        $userTables = [int](Invoke-SqlScalar -ConnectionString $resultsConnStr -Sql "SELECT COUNT(*) FROM sys.tables")
        if ($userTables -gt 0) {
            throw "A database named 'Results' already exists on $SqlInstance, was not created by SqlScheduler and holds $userTables table(s). Refusing to use it. Rename or move that database and run setup again."
        }
        Invoke-SqlNonQuery -ConnectionString $resultsConnStr -Sql "EXEC sp_addextendedproperty @name = N'SqlSchedulerResults', @value = N'1';"
        Write-Ok "Adopted the existing empty database Results"
    } else {
        Write-Ok "Database Results already present"
    }
}
if (-not $SqlUser) {
    Invoke-SqlNonQuery -ConnectionString $resultsConnStr -Sql "IF USER_ID(N'$sqlLoginLit') IS NULL CREATE USER [$sqlLoginEsc] FOR LOGIN [$sqlLoginEsc] ELSE ALTER USER [$sqlLoginEsc] WITH LOGIN = [$sqlLoginEsc]; ALTER ROLE db_owner ADD MEMBER [$sqlLoginEsc];"
    $appResultsConnStr = $resultsConnStr
    Write-Ok "$sqlLoginName is db_owner on Results"
} else {
    Invoke-SqlNonQuery -ConnectionString $resultsConnStr -Sql "IF USER_ID(N'$appLogin') IS NULL CREATE USER [$appLogin] FOR LOGIN [$appLogin]; ALTER ROLE db_owner ADD MEMBER [$appLogin];"
    $appResultsConnStr = New-ConnStr "Results" $appLogin $appPassword
    Write-Ok "$appLogin is db_owner on Results"
}

# ---------------------------------------------------------------------------
# 4. Configuration
# ---------------------------------------------------------------------------
Write-Step "Writing appsettings.Production.json"

Write-Settings -Path (Join-Path $servicePublishDir "appsettings.Production.json") -Values @{
    ConnectionStrings = @{ SchedulerDb = $appSchedulerConnStr; ResultsDb = $appResultsConnStr }
}
Write-Ok "SqlScheduler.Service config written"

# The web app answers only members of this group, local administrators and the people named in Access:AllowedUsers.
# The person running setup is named directly, so they can sign in without first signing out of Windows (a new group
# membership only applies at the next logon). An Access section already in the config is kept as it is.
$adminGroup = "SqlScheduler Admins"
$setupUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
try {
    if (-not (Get-LocalGroup -Name $adminGroup -ErrorAction SilentlyContinue)) {
        New-LocalGroup -Name $adminGroup -Description "May use the SqlScheduler web app" | Out-Null
    }
    try { Add-LocalGroupMember -Group $adminGroup -Member $setupUser -ErrorAction Stop }
    catch { if ($_.FullyQualifiedErrorId -notlike "MemberExists*") { throw } }
    Write-Ok "$setupUser is in the local group '$adminGroup'"
}
catch { Write-Host "  Could not set up the local group '$adminGroup': $($_.Exception.Message)" -ForegroundColor Yellow }

$webConfigPath = Join-Path $webPublishDir "appsettings.Production.json"
$existingWeb = $null
if (Test-Path $webConfigPath) {
    try { $existingWeb = Get-Content -Path $webConfigPath -Raw | ConvertFrom-Json }
    catch { }   # Write-Settings below keeps a copy and says so
}
$owned = @{
    ConnectionStrings = @{
        SchedulerDb        = $appSchedulerConnStr
        ResultsDb          = $appResultsConnStr
    }
}
if (-not $existingWeb.Access) {
    $owned.Access = @{ AllowedGroups = @("$env:COMPUTERNAME\$adminGroup", "BUILTIN\Administrators"); AllowedUsers = @($setupUser) }
}
# the address is only changed when none is set yet or -WebPort was given
if (-not $existingWeb.Urls -or $PSBoundParameters.ContainsKey("WebPort")) { $owned.Urls = "http://localhost:$WebPort" }
Write-Settings -Path $webConfigPath -Values $owned
Write-Ok "SqlScheduler.Web config written"

# ---------------------------------------------------------------------------
# 5. Windows Services
# ---------------------------------------------------------------------------
# New-Service does NOT grant "Log on as a service" (only services.msc does that as a side
# effect), so a fresh local account fails to start with error 1069. Grant it via LSA.
function Grant-ServiceLogonRight {
    param([string] $Account)
    if (-not ("LsaRights" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class LsaRights {
    [StructLayout(LayoutKind.Sequential)] struct LSA_UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] struct LSA_OBJECT_ATTRIBUTES { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }
    [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr system, ref LSA_OBJECT_ATTRIBUTES attrs, uint access, out IntPtr handle);
    [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr handle, byte[] sid, LSA_UNICODE_STRING[] rights, uint count);
    [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr handle);
    [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint status);
    public static void Grant(byte[] sid, string right) {
        var attrs = new LSA_OBJECT_ATTRIBUTES();
        IntPtr h;
        uint st = LsaOpenPolicy(IntPtr.Zero, ref attrs, 0x00000800 | 0x00000010, out h);
        if (st != 0) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(st));
        try {
            var u = new LSA_UNICODE_STRING { Buffer = Marshal.StringToHGlobalUni(right), Length = (ushort)(right.Length * 2), MaximumLength = (ushort)((right.Length + 1) * 2) };
            try {
                st = LsaAddAccountRights(h, sid, new[] { u }, 1);
                if (st != 0) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(st));
            } finally { Marshal.FreeHGlobal(u.Buffer); }
        } finally { LsaClose(h); }
    }
}
"@
    }
    $name = if ($Account.StartsWith(".\")) { "$env:COMPUTERNAME\" + $Account.Substring(2) } else { $Account }
    $sid = (New-Object System.Security.Principal.NTAccount($name)).Translate([System.Security.Principal.SecurityIdentifier])
    $bytes = New-Object byte[] $sid.BinaryLength
    $sid.GetBinaryForm($bytes, 0)
    [LsaRights]::Grant($bytes, "SeServiceLogonRight")
    Write-Ok "Granted 'Log on as a service' to $name"
}

function Install-OrUpdateService {
    param([string] $Name, [string] $BinaryPath, [pscredential] $Credential)

    $existing = Get-Service -Name $Name -ErrorAction SilentlyContinue
    $dependsOn = @(Get-ServiceDependencies $Name)   # read before the delete
    if ($existing) {
        Write-Host "  Service '$Name' already exists - stopping to update it."
        Stop-Service -Name $Name -Force -ErrorAction SilentlyContinue
        sc.exe delete $Name | Out-Null
        # Deletion is deferred until every handle closes; New-Service fails with
        # "marked for deletion" if we race it.
        for ($i = 0; $i -lt 30 -and (Get-Service -Name $Name -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 1 }
        if (Get-Service -Name $Name -ErrorAction SilentlyContinue) { throw "Service '$Name' is still marked for deletion - close services.msc / any open handles and re-run." }
    }

    $service = @{ Name = $Name; BinaryPathName = "`"$BinaryPath`""; StartupType = "Automatic"; Credential = $Credential; DisplayName = $Name }
    if ($dependsOn.Count) { $service.DependsOn = $dependsOn }
    New-Service @service | Out-Null

    # Restart on failure: 3 attempts, 60s apart, reset the failure count after a day of uptime.
    sc.exe failure $Name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
    sc.exe failureflag $Name 1 | Out-Null   # also when the service stops itself with an error, not only when it crashes

    Start-Service -Name $Name
    Write-Ok "$Name installed and started"
}

Write-Step "Registering Windows Services"
Grant-ServiceLogonRight -Account $ServiceAccount
if ($oldAccounts) {
    if (-not (Test-Path $stateKey)) { New-Item -Path $stateKey | Out-Null }
    New-ItemProperty -Path $stateKey -Name AccountsToRemove -PropertyType MultiString -Value ([string[]] $oldAccounts) -Force | Out-Null
}
$tickBefore = Invoke-SqlScalar -ConnectionString $schedulerConnStr -Sql "SELECT LastTickUtc FROM dbo.SchedulerHeartbeat WHERE Id = 1"
if ($keepRegistration) {
    if ($cred) {
        # only the password, through CIM so it is never on a command line
        foreach ($name in "SqlScheduler", "SqlScheduler.Web") {
            $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
            $changed = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{ StartName = $service.StartName; StartPassword = $cred.GetNetworkCredential().Password }
            if ($changed.ReturnValue -ne 0) {
                Start-StoppedServices
                throw "Windows could not save the new password for $name (code $($changed.ReturnValue)). The service is still registered. Run setup again."
            }
        }
        Write-Ok "Password of $ServiceAccount saved for both services"
    }
    foreach ($name in "SqlScheduler", "SqlScheduler.Web") {
        # restart timings already set (for example shorter ones) are left as they are
        $actions = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -ErrorAction SilentlyContinue).FailureActions
        if (-not (Test-HasRestartActions $actions)) { sc.exe failure $name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null }
        sc.exe failureflag $name 1 | Out-Null
        Stop-Service -Name $name -Force -ErrorAction SilentlyContinue
        try { Start-Service -Name $name -ErrorAction Stop }
        catch { throw "$name did not start with its existing sign-in. If the password of $ServiceAccount has changed, run setup again and type the password. ($($_.Exception.Message))" }
        Write-Ok "$name updated and started (its account is unchanged)"
    }
} else {
    Install-OrUpdateService -Name "SqlScheduler" -BinaryPath (Join-Path $servicePublishDir "SqlScheduler.Service.exe") -Credential $cred
    Install-OrUpdateService -Name "SqlScheduler.Web" -BinaryPath (Join-Path $webPublishDir "SqlScheduler.Web.exe") -Credential $cred
}

$webUrls = if ($owned.Urls) { $owned.Urls } else { $existingWeb.Urls }

# "Started" only means Windows was told. Setup is done when the scheduler has ticked and the web page listens.
Write-Step "Checking that the scheduler works"
$firstUrl = ("$webUrls" -split ";")[0] -replace '://(\*|\+|0\.0\.0\.0|\[::\])', '://localhost'
$address = $null
$port = if ([Uri]::TryCreate($firstUrl, [UriKind]::Absolute, [ref] $address)) { $address.Port } else { $WebPort }
$hostName = if ($address) { $address.DnsSafeHost } else { "localhost" }
$deadline = (Get-Date).AddMinutes(6)   # the web page itself waits up to 5 minutes for the database
while ($true) {
    # a CHANGED heartbeat, not a clock comparison: the SQL Server's clock may differ from this computer's
    $tick = Invoke-SqlScalar -ConnectionString $schedulerConnStr -Sql "SELECT LastTickUtc FROM dbo.SchedulerHeartbeat WHERE Id = 1"
    $ticking = $tick -is [datetime] -and $tick -ne $tickBefore
    $listening = $false
    if ("$((Get-Service -Name SqlScheduler.Web).Status)" -eq "Running") {
        $client = New-Object Net.Sockets.TcpClient
        try { $client.Connect($hostName, $port); $listening = $true } catch { } finally { $client.Close() }
    }
    if ($ticking -and $listening) { break }
    if ((Get-Date) -ge $deadline) {
        throw "The services are registered but not working after 6 minutes (scheduler running: $ticking, web page listening on port ${port}: $listening). See the Application event log."
    }
    Start-Sleep -Seconds 5
}
Write-Ok "The scheduler is running and the web page is listening"

# Only now, with the new account working, does the old one lose its rights: it must not keep the right to add jobs that run
# as the new one, and a failed change must leave the old install usable.
if ($oldAccounts -and -not $SqlUser) {
    foreach ($old in $oldAccounts) {
        $oldLit = $old.Replace("'", "''")
        $removed = @()
        foreach ($db in "SqlScheduler", "Results") {
            # matched by SID, so another spelling of a name is found, and the new account itself is never removed
            $done = Invoke-SqlScalar -ConnectionString (New-ConnStr $db $SqlUser $sqlAdminPassword) -Sql @"
DECLARE @name sysname = (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(N'$oldLit') AND sid <> ISNULL(SUSER_SID(N'$sqlLoginLit'), 0x00));
IF @name IS NOT NULL AND IS_ROLEMEMBER('db_owner', @name) = 1
BEGIN
    DECLARE @sql nvarchar(max) = N'ALTER ROLE db_owner DROP MEMBER ' + QUOTENAME(@name);
    EXEC (@sql);
    SELECT 1;
END
ELSE SELECT 0;
"@
            if ($done -eq 1) { $removed += $db }
        }
        if ($removed) { Write-Ok "$old (a previous service account) removed from db_owner on $($removed -join ', ')" }
        else { Write-Host "  $old was not found as db_owner. Check the database users yourself." -ForegroundColor Yellow }
    }
    Remove-ItemProperty -Path $stateKey -Name AccountsToRemove -ErrorAction SilentlyContinue
}

Write-Step "Done"
Write-Host "SqlScheduler.Web is listening on $webUrls" -ForegroundColor Green
Write-Host "It asks for Windows sign-in. Allowed: $setupUser (unless an earlier Access list was kept), local administrators and members of '$adminGroup'." -ForegroundColor Green
Write-Host "Grant '$ServiceAccount' whatever it needs on this box and on any target SQL Server instances: read/execute on script directories, access to Python venvs, and a login on every server a job/connection will target." -ForegroundColor Yellow
