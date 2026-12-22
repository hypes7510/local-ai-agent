@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-ComputeHost.ps1" -CpuOnly %*
if errorlevel 1 pause
