@echo off
REM Double-click launcher for Install-SqlSchedulerStack.ps1 — bypasses PowerShell's default
REM execution-policy block for THIS PROCESS ONLY (no persistent system change). Still
REM needs to run elevated: right-click this file > "Run as administrator".
REM Pass parameters after the .cmd, e.g.:  Install-SqlSchedulerStack.cmd -ServiceAccount .\svc_sqlsched
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-SqlSchedulerStack.ps1" %*
pause
