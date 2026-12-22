@echo off
set "LAN_ADDRESS="
set /p "LAN_ADDRESS=This PC's private IPv4 address: "
if not defined LAN_ADDRESS exit /b 1
py -3.12 "%~dp0SendComputeInstaller.py" "%LAN_ADDRESS%"
pause
