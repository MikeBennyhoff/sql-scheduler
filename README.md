# SqlScheduler

A SQL Agent replacement for SQL Server Express, which has no SQL Agent at all.
A Windows Service with its own internal polling loop — deliberately **not** built on
Windows Task Scheduler, whose triggers/permissions are prone to breaking across Windows
Updates.

## Job types

| Type | Executor | Notes |
|---|---|---|
| `tsql` | `TsqlJobExecutor` | Runs against a registered `SqlConnectionProfile` (`ConnectionId`) |
| `powershell` | `ProcessJobExecutor` | `pwsh.exe` if installed, else `powershell.exe` (5.1): `-NoProfile -NonInteractive -ExecutionPolicy Bypass -File <script>` |
| `python` | `ProcessJobExecutor` | **Requires `InterpreterPath`** — every Python job declares its own venv; no shared/system Python fallback |
| `cmd` | `ProcessJobExecutor` | `cmd.exe /c <command>` |

## How a T-SQL job runs

- **GO works.** The job text is split on `GO` lines (alone on the line, optional repeat count: `GO 5`; not inside a string, `[bracket]` or comment) and the batches run in order on ONE connection, so a temp table made in batch 1 is there in batch 2.
- **Errors say where.** A failed run records `Msg 208, Level 16, State 1, Line 3 (script line 40, batch 2 of 5): ...`, not just the message.
- **The session is named** `SqlScheduler: <job name>` (shows in `sp_who2`, Activity Monitor and server logs).
- **Options per job** (job page, "When it runs"): retries after a temporary error (deadlock, dropped connection; a timeout or a syntax/permission error is never retried), isolation level, lock timeout, `SET XACT_ABORT ON`. Defaults are the target server's own.
- **A SELECT that is not saved** is reported as "returned N row(s)... not saved" in the run history instead of looking like nothing happened.
- **Test run** (button on the job page): runs the T-SQL once and shows the messages and the first 20 rows of each result set; saves nothing; by default inside a transaction that is rolled back (some statements cannot be).
- **Syntax check on save:** the text is sent to the chosen server with `SET PARSEONLY ON` (nothing runs). It finds syntax errors, not missing tables or columns. Tick "Skip the syntax check" to save anyway; a server that cannot be reached never blocks a save.
- **Email when a job starts failing:** tick it on the job. One email when a job fails or times out after a good run (not one per failed run), sent through your own SMTP server. Fill the `Smtp` section of the **service's** `appsettings.Production.json` (`Enabled`, `Host`, `Port`, `DefaultRecipients`...).
- **Saved results** can also be set to "replace the table each run" (keep only the latest answer).

## Saving what a T-SQL job returns

A T-SQL job normally discards the rows its batch returns. Tick **Save the rows this batch returns** on the job and every result set is saved
to its own table, named after the job (`results.<job name>`; a second SELECT goes to `results.<job name>_2`). The table has the columns the
SELECT returned plus `RunId` (the run's history id) and `RunTimeUtc`; every run is kept, so compare runs or take the latest with
`WHERE RunId = (SELECT MAX(RunId) FROM results.<table>)`.

- **Where:** the `Results` database on the scheduler's SQL Server (created by the installer, simple recovery, refuses a database of that name that holds tables it did not create), or any registered connection chosen on the job. `dbo.ResultTables` lists every saved table. Browse them on the **Results** page.
- **Tables grow with the query:** a new column is added, a string column is widened; a column whose type changed (or a decimal that no longer fits)
  fails the run with a clear message and saves nothing from it.
- **All or nothing:** a run's rows are saved in one transaction.
- **Limits:** rows older than the job's retention days (default 30, 0 = forever) are deleted after each run; a run stops at the job's row limit
  (default 100,000 per result set) and says so in its history; a run is refused when the target database is at 8 GB (SQL Express stops at 10 GB).
- **CSV:** give a full folder path and each run also writes `<job>_<yyyyMMdd_HHmmss>_<set>.csv` (UTF-8 with BOM), only after the rows are saved.
- **Off by default**, and a job with it off runs exactly as before. Configuration: `ConnectionStrings:ResultsDb` (defaults to the scheduler's SQL Server, database `Results`).

## Architecture

- `src/SqlScheduler.Core` — models, scheduling math (`NextRunCalculator`, interval/daily-time/cron),
  executors, Dapper-backed repositories, DPAPI credential protection. No host dependency —
  fully unit-testable.
- `src/SqlScheduler.Service` — the Windows Service host. `SchedulerWorker` is a
  `BackgroundService` with its own `PeriodicTimer` (15s poll interval); on each tick it writes
  a heartbeat and calls `JobDispatcher.RunDueJobsAsync`. Installed under a **dedicated service
  account**, not LocalSystem.
- `db/001-schema.sql` — the control database schema (`ScheduledJobs`, `JobHistory`,
  `SqlConnections`, `SchedulerHeartbeat`); the service adds `JobOptions` and `JobResultSettings` when it starts.

## Who can use the web app

Whoever can use the web app can run code as the service account, so it is closed by default.

- **Windows sign-in** (Negotiate) on every page and static file. No anonymous access.
- **Allowed:** members of the local group `SqlScheduler Admins` (created by the installer), local administrators, the accounts in
  `Access:AllowedUsers`, and the account the web app runs as. Do not rely on administrator rights to get in: whether they
  count depends on the account and on elevation. Add people to the group; a new membership applies at their next Windows sign-in.
- **Changing the list:** `Access:AllowedGroups` and `Access:AllowedUsers` in the web app's `appsettings.Production.json` (setup
  writes them). A list given there replaces the default; an empty or missing list means the default.
- **Host names:** `AllowedHosts` lists `localhost;127.0.0.1;[::1]`.
- **Local only:** the app stops at start-up if it listens in plain http on a non-loopback address. Remote use needs an https address.

## The install folder

The services run what is in the install folder and the config files there hold passwords, so setup gives the folder its own
permissions: SYSTEM and Administrators full control, the service account read and run, nobody else anything.

- **Use a local folder of its own.** Setup refuses a drive root, a folder holding other files, a folder kept in sync by OneDrive
  or a similar service, and a folder whose parent any signed-in user can rename (so use Program Files or a folder directly under
  a drive, such as `C:\SqlScheduler`). With `-PublishedOnly` the release folder itself becomes the install folder: copy it to
  its permanent local place first. Keep job scripts, Python environments and CSV output elsewhere.
- **Open `install.log` and the config files from an elevated editor.** Do not use Explorer's "Continue" button on the folder: it
  adds a permanent permission for your account.
- **Upgrades replace the `Service` and `Web` folders** (their two config files are kept), so nothing left there by anyone else
  survives. The rest of the folder is not checked: on a machine where it was open to others, delete it (the databases are
  separate) and install again.

## Security rules and limits

**Whoever can create or edit a job can run code as the service account.** Treat that right like the account itself.
The same people can use every Windows account saved under **Settings > Accounts**, without knowing its password. The service
account must be an ordinary account (setup refuses built-in and administrator accounts), and it does not need `sysadmin`: do not
use `Install-SqlExpress.ps1 -GrantSysadminTo` unless a job truly needs it.

- **Files a job runs:** a PowerShell or Python script, the interpreter and a working directory set on the job must be changeable
  only by administrators and the service account. Otherwise saving is refused and a run fails with the reason. (A `cmd` command
  line is not parsed; set its working directory.) Folders made directly under `C:\` usually let every user change them.
- **SQL connections** check the server's certificate unless the connection says "Trust this server's certificate". Connections that
  existed before this version keep trusting. A server on the same computer is always accepted. Changing a SQL-login connection's
  server, database, user, sign-in type or certificate setting needs the password again.
- **Job files:** the script, interpreter, working folder and a Python virtual environment are checked. Files a script loads in turn
  (a dot-sourced PowerShell file, a batch file named in a CMD command, a Python module from another folder) are not, so keep them in
  folders only administrators and the service account can change.
- **CSV files** go to local fixed drives only, never Windows, Program Files or the install folder; set `Csv:AllowedFolders`
  (in both apps' config) to narrow it further. Text that starts like a spreadsheet formula gets a leading apostrophe.
- **Running at once:** at most `Scheduler:MaxConcurrentJobs` (8) jobs. A "Run anyway" job starts once per scheduled time.
- **Housekeeping** (hourly, service config `Maintenance`): run history older than `HistoryDays` (90) or beyond
  `HistoryRunsPerJob` (1000) is deleted; saved results of jobs deleted from this version on are removed after `OrphanResultDays` (30); a warning is
  logged at `WarnDatabaseGb` (7).
- **Existing databases** (including `Results`): setup uses one only if the account running setup or a `sysadmin` owns it, nobody
  besides the service is in `db_owner`, `db_ddladmin`, `db_datawriter`, `db_securityadmin` or `db_accessadmin` or has write grants,
  and it has no triggers; otherwise only with `-AdoptExistingDatabase` (setup program: `/AdoptExistingDatabase=1`). On Azure SQL
  Database the `SqlScheduler` database always needs that switch. When setup is run by a `sysadmin`, the databases it creates
  or accepts are given `sa` as their owner (not on Azure SQL Database). An upgrade with the setup program checks only
  `Results`.
- **Signing:** the setup on the Releases page is signed by Bennyhoff Products And Services LLC. For your own build, pass `-SigningThumbprint` (or set `SQLSCHED_SIGN_THUMBPRINT`) to `Build-Installer.ps1`; without it the build is
  unsigned and says so. `build-info.json` records the source commit when the
  folder is a git checkout.

### What leaves the computer

Email is off by default.

- **Email (`Smtp:Enabled`)** sends to your mail server the job name, status, time and, unless `Smtp:IncludeJobOutput` is false,
  the error text and job output. Mail is turned off if a user name is set without `EnableSsl`.

### What uninstall leaves behind

The databases (job definitions, history, encrypted passwords), the SQL logins and database role memberships, the local service
account and its "Log on as a service" right, and the local group `SqlScheduler Admins`. Remove them by hand if wanted.

## Why a heartbeat table

Windows' own "service is Running" status can lie — a hung thread still reports Running.
`dbo.SchedulerHeartbeat.LastTickUtc` is updated every poll tick independent of that, so a
health check (or a human) can tell the service is actually alive by how fresh that timestamp is.

## Requirements

- Windows 10/11 or Windows Server, x64.
- SQL Server for the scheduler's own databases. SQL Server Express is enough.
- To build: the .NET 10 SDK. To build the setup EXE as well: Inno Setup 6.

## Setup

The two services run as a Windows account of their own. Run from an **elevated** PowerShell in `install\`.

No SQL Server yet? This downloads and installs SQL Server 2022 Express (you accept Microsoft's license terms by running it).
The download is checked for a Microsoft signature. TCP/IP and SQL Server Browser are turned on only with
`-EnableNetworkAccess`, which one machine does not need:

```powershell
.\Install-SqlExpress.cmd
```

Then publish, create the databases, write the settings and register both services:

```powershell
.\Install-SqlSchedulerStack.cmd -ServiceAccount ".\svc_sqlsched" -CreateServiceAccount
```

Open http://localhost:5299 afterwards. `Get-Help .\Install-SqlSchedulerStack.ps1 -Full` lists every parameter.

### A setup package for a machine with no internet or SDK

```powershell
.\Build-ReleasePackage.ps1 -SkipOfflineInstallerCheck
```

```powershell
.\Build-Installer.ps1 -SkipPackage -Version 1.0.0
```

The first writes a self-contained folder to `release\`, the second a setup EXE to `install\dist\`. Run
`Get-OfflineSqlExpressInstaller.ps1` first if the package should include SQL Server Express. Nothing is code signed.

## Tests

`dotnet test`. Some tests need a local SQL Server, and the Python tests need a virtual environment; the scheduling and
access-rule tests need neither.

The database tests read `SQLSCHED_TEST_ADMIN_CONN` or `SQLSCHED_TEST_CONN`, and the Python tests `SQLSCHED_TEST_PYTHON`. Without
them those tests can pass without testing anything.

## License

MIT. See [LICENSE](LICENSE). Provided as is, without warranty.

## Third-party notices

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
