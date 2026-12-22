@echo off
setlocal DisableDelayedExpansion
if "%~1"=="" (
    if exist "%~dp0Local AI Agent v9.exe" (
        start "" "%~dp0Local AI Agent v9.exe" --importer
    ) else if exist "%~dp0Local AI Agent v8.exe" (
        start "" "%~dp0Local AI Agent v8.exe" --importer
    ) else if exist "%~dp0Local AI Agent v7.exe" (
        start "" "%~dp0Local AI Agent v7.exe" --importer
    ) else if exist "%~dp0Local AI Agent v5.exe" (
        start "" "%~dp0Local AI Agent v5.exe" --importer
    ) else if exist "%~dp0Local AI Agent v4.exe" (
        start "" "%~dp0Local AI Agent v4.exe" --importer
    ) else (
        start "" powershell.exe -STA -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0Import-Model.ps1"
    )
) else (
    start "" powershell.exe -STA -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0Import-Model.ps1" -Path "%~1"
)
