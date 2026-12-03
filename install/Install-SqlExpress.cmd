@echo off
REM Double-click launcher for Install-SqlExpress.ps1 — bypasses PowerShell's default
REM execution-policy block for THIS PROCESS ONLY (no persistent system change). Still
REM needs to run elevated: right-click this file > "Run as administrator".
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-SqlExpress.ps1" %*
pause
