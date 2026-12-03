; SqlScheduler stack -- Windows setup wizard (EXE).
;
; Wraps the same release package Build-ReleasePackage.ps1 produces (self-contained Service\ + Web\, db\ schema
; scripts, the two install scripts, optionally the offline SQL Server Express installer) and runs the existing
; Install-SqlSchedulerStack.ps1 -PublishedOnly for the real work: databases + schema, appsettings, the two Windows
; Services. The wizard only collects what that script needs (service account, its password, SQL instance, web port)
; so there is exactly ONE implementation of "how the stack gets installed".
;
; Build with Build-Installer.ps1 (publishes the package first). Compile by hand:
;   ISCC.exe /DAppVersion=1.0.0 /DReleaseDir=..\release SqlScheduler.iss
;
; /DTestNoServices builds a NON-ADMIN variant that copies files only and skips the service/database step. It exists
; so the file layout, wizard, silent switches and uninstaller can be tested without elevation. Never ship it.
;
; UPGRADES: the AppId is fixed. A second run over an existing install stops the two services, replaces the files,
; and re-runs the script with -SkipSchema (the databases already exist; the schema script is not re-runnable).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef ReleaseDir
  #define ReleaseDir "..\release"
#endif
#define AppName "SqlScheduler"

[Setup]
AppId={{DDFDCF64-545E-48C1-9EB2-A96EA7F4ADEB}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=SqlScheduler
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
#ifdef TestNoServices
PrivilegesRequired=lowest
OutputBaseFilename={#AppName}-Setup-{#AppVersion}-TESTONLY
#else
; Registering Windows Services, creating databases and granting "Log on as a service" all need admin.
PrivilegesRequired=admin
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
#endif
OutputDir=dist
#ifdef QuickBuild
; test-loop build: ~3x faster to compile, bigger file. Never ship it.
Compression=lzma2/fast
SolidCompression=no
#else
Compression=lzma2/max
SolidCompression=yes
#endif
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
UninstallDisplayName={#AppName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#ReleaseDir}\Service\*"; DestDir: "{app}\Service"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "{#ReleaseDir}\Web\*"; DestDir: "{app}\Web"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "{#ReleaseDir}\db\*"; DestDir: "{app}\db"; Flags: recursesubdirs ignoreversion
Source: "{#ReleaseDir}\Install-SqlSchedulerStack.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ReleaseDir}\Install-SqlExpress.ps1"; DestDir: "{app}"; Flags: ignoreversion
#if FileExists(ReleaseDir + "\README-Install.txt")
Source: "{#ReleaseDir}\README-Install.txt"; DestDir: "{app}"; Flags: ignoreversion
#endif
#ifdef OfflineSqlFile
Source: "{#OfflineSqlFile}"; DestDir: "{app}\offline"; Flags: ignoreversion
#endif

[Tasks]
#ifdef OfflineSqlFile
Name: "installsql"; Description: "Install SQL Server 2022 Express first (this machine has no SQL Server)"; Flags: unchecked
#endif

[Icons]
Name: "{autoprograms}\SqlScheduler (web UI)"; Filename: "http://localhost:5299"

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop SqlScheduler.Web"; Flags: runhidden; RunOnceId: "StopWeb"
Filename: "{sys}\sc.exe"; Parameters: "stop SqlScheduler"; Flags: runhidden; RunOnceId: "StopSvc"
Filename: "{sys}\timeout.exe"; Parameters: "/t 5 /nobreak"; Flags: runhidden; RunOnceId: "Wait"
Filename: "{sys}\sc.exe"; Parameters: "delete SqlScheduler.Web"; Flags: runhidden; RunOnceId: "DelWeb"
Filename: "{sys}\sc.exe"; Parameters: "delete SqlScheduler"; Flags: runhidden; RunOnceId: "DelSvc"

[UninstallDelete]
; appsettings.Production.json (written by the install script) holds connection strings, so it goes with the folder.
; The databases are left alone on purpose: they hold your jobs and history.
Type: filesandordirs; Name: "{app}"

[Code]
var
  AcctPage: TInputQueryWizardPage;
  SqlPage: TInputQueryWizardPage;
  CreateAcctBox: TNewCheckBox;
  IsUpgrade: Boolean;
  StackStepFailed: Boolean;
  StackStepLog: String;
  ServiceConfig, WebConfig: AnsiString;
  HadServiceConfig, HadWebConfig: Boolean;

procedure ExitProcess(uExitCode: Cardinal); external 'ExitProcess@kernel32.dll stdcall';

function SetEnvironmentVariableW(lpName, lpValue: String): Boolean;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

function PsExe(): String;
begin
  Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

// The name part of ".\name" or "THISPC\name"; empty for a domain account (this page cannot check those).
function LocalAccountName(Account: String): String;
var
  S, Prefix: String;
begin
  S := Trim(Account);
  Result := '';
  Prefix := GetComputerNameString() + '\';
  if Copy(S, 1, 2) = '.\' then Result := Copy(S, 3, Length(S))
  else if CompareText(Copy(S, 1, Length(Prefix)), Prefix) = 0 then Result := Copy(S, Length(Prefix) + 1, Length(S))
  else if (Pos('\', S) = 0) and (Pos('@', S) = 0) then Result := S;
end;

function LocalAccountMissing(Name: String): Boolean;
var
  RC: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\net.exe'), 'user "' + Name + '"', '', SW_HIDE, ewWaitUntilTerminated, RC) and (RC <> 0);
end;

procedure InitializeWizard();
begin

  AcctPage := CreateInputQueryPage(wpSelectTasks,
    'Service account and SQL Server',
    'Both Windows Services run as this account and connect to SQL Server as it.',
    'The account must exist already, unless you tick the box below. Its password is used to register the services and is not stored by this installer.');
  AcctPage.Add('Service account (for example .\svc_sqlsched or CONTOSO\svc_sqlsched):', False);
  AcctPage.Add('Password:', True);
  AcctPage.Add('SQL Server instance for the SqlScheduler databases:', False);
  AcctPage.Add('Web UI port:', False);
  // Silent installs (/VERYSILENT) skip this page, so every field can also come from the command line:
  //   /SvcAccount=".\svc_sqlsched" /SqlInstance=".\SQLEXPRESS" /WebPort=5299 /CreateAccount=1 /TASKS=installsql
  // and the password from the SQLSCHED_SVC_PASSWORD environment variable (never a command-line switch).
  AcctPage.Values[0] := ExpandConstant('{param:SvcAccount|.\svc_sqlsched}');
  AcctPage.Values[1] := GetEnv('SQLSCHED_SVC_PASSWORD');
  AcctPage.Values[2] := ExpandConstant('{param:SqlInstance|.\SQLEXPRESS}');
  AcctPage.Values[3] := ExpandConstant('{param:WebPort|5299}');

  CreateAcctBox := TNewCheckBox.Create(AcctPage);
  CreateAcctBox.Parent := AcctPage.Surface;
  CreateAcctBox.Caption := 'Create this local account if it does not exist';
  CreateAcctBox.Left := 0;
  CreateAcctBox.Top := AcctPage.Edits[3].Top + AcctPage.Edits[3].Height + ScaleY(14);
  CreateAcctBox.Width := AcctPage.SurfaceWidth;
  SqlPage := CreateInputQueryPage(AcctPage.ID,
    'SQL Server sign-in',
    'How the installer connects to SQL Server to create the databases.',
    'Leave the login blank to use Windows authentication (the account running this setup). Fill it in only for a SQL Server that does not accept Windows logins (Linux, a container, Azure SQL). The services then run as a generated login, sqlscheduler_app, and its password is stored in clear text in appsettings.Production.json.');
  SqlPage.Add('SQL login (blank = Windows authentication):', False);
  SqlPage.Add('SQL login password:', True);
  SqlPage.Values[0] := ExpandConstant('{param:SqlUser|}');
  SqlPage.Values[1] := GetEnv('SQLSCHED_SQL_PASSWORD');

  CreateAcctBox.Checked := ExpandConstant('{param:CreateAccount|0}') = '1';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  P: Integer;
  Local: String;
begin
  Result := True;
  // silent installs reach this too, but nobody can answer a message box (a refusal would park setup on a hidden page)
  if WizardSilent then Exit;
#ifndef TestNoServices
  if CurPageID = AcctPage.ID then
  begin
    if Trim(AcctPage.Values[0]) = '' then begin MsgBox('Enter the service account.', mbError, MB_OK); Result := False; Exit; end;
    if AcctPage.Values[1] = '' then begin MsgBox('Enter the account password.', mbError, MB_OK); Result := False; Exit; end;
    if Trim(AcctPage.Values[2]) = '' then begin MsgBox('Enter the SQL Server instance.', mbError, MB_OK); Result := False; Exit; end;
    P := StrToIntDef(Trim(AcctPage.Values[3]), 0);
    if (P < 1) or (P > 65535) then begin MsgBox('The web port must be a number from 1 to 65535.', mbError, MB_OK); Result := False; Exit; end;
    // a missing local account used to be accepted here and only fail after the databases were created
    Local := LocalAccountName(AcctPage.Values[0]);
    if Local <> '' then
    begin
      AcctPage.Values[0] := '.\' + Local;
      if (not CreateAcctBox.Checked) and LocalAccountMissing(Local) then
      begin
        if MsgBox('The account .\' + Local + ' does not exist on this computer.' + #13#10 + #13#10 +
                  'Create it now, with the password you entered?', mbConfirmation, MB_YESNO) <> IDYES then
        begin Result := False; Exit; end;
        CreateAcctBox.Checked := True;
      end;
    end;
  end;
  if CurPageID = SqlPage.ID then
    if (Trim(SqlPage.Values[0]) <> '') and (SqlPage.Values[1] = '') then
    begin
      MsgBox('Enter the SQL login password, or clear the login to use Windows authentication.', mbError, MB_OK);
      Result := False;
    end;
#endif
end;

function FolderIsEmpty(Path: String): Boolean;
var
  F: TFindRec;
begin
  Result := True;
  if FindFirst(Path + '\*', F) then
  try
    repeat
      if (F.Name <> '.') and (F.Name <> '..') then Result := False;
    until not FindNext(F);
  finally
    FindClose(F);
  end;
end;

// The same list the install script accepts: what SqlScheduler itself puts in its folder.
function IsOurName(Name: String): Boolean;
var
  L, Ext: String;
begin
  L := Lowercase(Name);
  Ext := ExtractFileExt(L);
  Result := (L = 'service') or (L = 'web') or (L = 'db') or (L = 'offline') or (L = 'install.log') or
            (L = 'readme-install.txt') or (L = 'install-sqlexpress.ps1') or (L = 'install-sqlexpress.cmd') or
            (L = 'install-sqlschedulerstack.ps1') or (L = 'install-sqlschedulerstack.cmd') or
            ((Copy(L, 1, 5) = 'unins') and ((Ext = '.exe') or (Ext = '.dat') or (Ext = '.msg')));
end;

// The first entry in the folder that is not SqlScheduler's, or ''.
function ForeignEntry(Path: String): String;
var
  F: TFindRec;
begin
  Result := '';
  if FindFirst(Path + '\*', F) then
  try
    repeat
      if (F.Name <> '.') and (F.Name <> '..') and not IsOurName(F.Name) then Result := F.Name;
    until (Result <> '') or not FindNext(F);
  finally
    FindClose(F);
  end;
end;

function Icacls(Args: String): Boolean;
var
  RC: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\icacls.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, RC) and (RC = 0);
end;

// Closes the folder to ordinary users BEFORE any file is copied into it, for a new install and an upgrade alike, so
// nothing can be swapped between the copy and the elevated install step. The install script then adds the service
// account. Returns a refusal, or ''.
function ProtectInstallFolder(App: String): String;
var
  Q, Foreign: String;
begin
  Result := '';
  if Length(App) <= 3 then
  begin
    Result := 'SqlScheduler cannot be installed into the root of a drive. Choose a folder of its own.';
    Exit;
  end;
  if DirExists(App) then
  begin
    // changing permissions would take them away from somebody else's files too
    Foreign := ForeignEntry(App);
    if Foreign <> '' then
    begin
      Result := 'The folder ' + App + ' holds files that are not part of SqlScheduler (' + Foreign + '). Choose an empty folder for SqlScheduler.';
      Exit;
    end;
  end;
  Q := '"' + App + '"';
  if not ForceDirectories(App) or
     not Icacls(Q + ' /setowner *S-1-5-32-544 /T /L /Q') or
     not Icacls(Q + ' /reset /L /Q') or
     not Icacls(Q + ' /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F /Q') or
     (not FolderIsEmpty(App) and not Icacls('"' + App + '\*" /reset /T /L /Q')) then
    Result := 'Could not restrict the permissions on ' + App + '. Nothing was installed.';
end;

// Stops the two services before their files are replaced; an upgrade over a running service would otherwise leave
// locked files behind. Harmless (non-zero exit) when they are not installed yet.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  RC: Integer;
begin
#ifndef TestNoServices
  Result := ProtectInstallFolder(ExpandConstant('{app}'));
  if Result <> '' then Exit;
#endif
  IsUpgrade := FileExists(ExpandConstant('{app}\Service\appsettings.Production.json'));
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop SqlScheduler.Web', '', SW_HIDE, ewWaitUntilTerminated, RC);
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop SqlScheduler', '', SW_HIDE, ewWaitUntilTerminated, RC);
  Sleep(3000);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Args, Log, Cmd: String;
  RC: Integer;
begin
#ifndef TestNoServices
  if CurStep = ssInstall then
  begin
    // Old files (from an earlier version, or put there while the folder was open to others) must not survive an upgrade.
    // The two config files are kept: the install script reads the web app's Access list and rewrites both.
    HadServiceConfig := LoadStringFromFile(ExpandConstant('{app}\Service\appsettings.Production.json'), ServiceConfig);
    HadWebConfig := LoadStringFromFile(ExpandConstant('{app}\Web\appsettings.Production.json'), WebConfig);
    DelTree(ExpandConstant('{app}\Service'), True, True, True);
    DelTree(ExpandConstant('{app}\Web'), True, True, True);
  end;
  if CurStep = ssPostInstall then
  begin
    if HadServiceConfig then SaveStringToFile(ExpandConstant('{app}\Service\appsettings.Production.json'), ServiceConfig, False);
    if HadWebConfig then SaveStringToFile(ExpandConstant('{app}\Web\appsettings.Production.json'), WebConfig, False);
    Log := ExpandConstant('{app}\install.log');
    WizardForm.StatusLabel.Caption := 'Installing databases and Windows Services (this can take a few minutes)...';

#ifdef OfflineSqlFile
    if WizardIsTaskSelected('installsql') then
    begin
      Cmd := '/c ""' + PsExe() + '" -NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\Install-SqlExpress.ps1') +
             '" -InstallerPath "' + ExpandConstant('{app}\offline') + '\' + '{#OfflineSqlName}' + '" > "' + Log + '" 2>&1"';
      Exec(ExpandConstant('{cmd}'), Cmd, '', SW_HIDE, ewWaitUntilTerminated, RC);
      if RC <> 0 then
      begin
        StackStepFailed := True; StackStepLog := Log;
        if not WizardSilent then
      MsgBox('SQL Server Express did not install (exit code ' + IntToStr(RC) + '). See ' + Log, mbError, MB_OK);
        Exit;
      end;
    end;
#endif

    // -NonInteractive: with no password (a silent install that forgot the env var) the script must fail, not wait
    // forever on a Get-Credential prompt inside a hidden window.
    Args := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\Install-SqlSchedulerStack.ps1') + '"' +
            ' -PublishedOnly -ServiceAccount "' + Trim(AcctPage.Values[0]) + '"' +
            ' -SqlInstance "' + Trim(AcctPage.Values[2]) + '"';
    // on an upgrade the existing web address is kept unless a port was given (/WebPort) or typed over the default
    if (not IsUpgrade) or (ExpandConstant('{param:WebPort|}') <> '') or (Trim(AcctPage.Values[3]) <> '5299') then
      Args := Args + ' -WebPort ' + Trim(AcctPage.Values[3]);
    if ExpandConstant('{param:AdoptExistingDatabase|0}') = '1' then Args := Args + ' -AdoptExistingDatabase';
    if Trim(SqlPage.Values[0]) <> '' then Args := Args + ' -SqlUser "' + Trim(SqlPage.Values[0]) + '"';
    if CreateAcctBox.Checked then Args := Args + ' -CreateServiceAccount';
    if IsUpgrade then Args := Args + ' -SkipSchema';

    Cmd := '/c ""' + PsExe() + '" ' + Args + ' >> "' + Log + '" 2>&1"';

    // Set only now, so the SQL Express setup above never sees them. The script reads them and clears them.
    SetEnvironmentVariableW('SQLSCHED_SVC_PASSWORD', AcctPage.Values[1]);
    SetEnvironmentVariableW('SQLSCHED_SQL_PASSWORD', SqlPage.Values[1]);
    if not Exec(ExpandConstant('{cmd}'), Cmd, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, RC) or (RC <> 0) then
    begin
      StackStepFailed := True; StackStepLog := Log;
      if not WizardSilent then
      MsgBox('The databases / Windows Services step failed (exit code ' + IntToStr(RC) + ').' + #13#10 + #13#10 +
             'The files are installed, but the services are not registered. Details: ' + Log + #13#10 +
             'After fixing the cause, run Install-SqlSchedulerStack.ps1 -PublishedOnly from the install folder.', mbError, MB_OK);
    end;

    SetEnvironmentVariableW('SQLSCHED_SVC_PASSWORD', '');
    SetEnvironmentVariableW('SQLSCHED_SQL_PASSWORD', '');
  end;
#endif
end;

// A silent install must not report success when its database / service step failed. Inno Setup has no way to set its exit code,
// so end the process with 4 AFTER everything is finished (files installed, uninstaller written, log flushed). The installed files stay so
// the step can be fixed and re-run; a normal (wizard) install already showed a message box.
procedure DeinitializeSetup();
begin
  if StackStepFailed and WizardSilent then
  begin
    Log('Exiting with code 4 because the databases / Windows Services step failed (details: ' + StackStepLog + ').');
    ExitProcess(4);
  end;
end;
