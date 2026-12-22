@echo off
setlocal DisableDelayedExpansion
if exist "%~dp0Local AI Agent v9.exe" (
    start "" "%~dp0Local AI Agent v9.exe" --models
) else if exist "%~dp0Local AI Agent v8.exe" (
    start "" "%~dp0Local AI Agent v8.exe" --models
) else if exist "%~dp0Local AI Agent v7.exe" (
    start "" "%~dp0Local AI Agent v7.exe" --models
) else if exist "%~dp0Local AI Agent v5.exe" (
    start "" "%~dp0Local AI Agent v5.exe" --models
) else if exist "%~dp0Local AI Agent v4.exe" (
    start "" "%~dp0Local AI Agent v4.exe" --models
) else (
    start "" powershell.exe -STA -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0Select-Model.ps1"
)
