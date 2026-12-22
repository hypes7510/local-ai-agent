@echo off
setlocal DisableDelayedExpansion
if "%~1"=="" (
    powershell.exe -STA -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-LocalCoder.ps1"
) else (
    powershell.exe -STA -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-LocalCoder.ps1" -Folder "%~1"
)
if errorlevel 1 pause
