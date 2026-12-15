@echo off
rem Double-click to remove DynaZip and its test certificate.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall.ps1"
pause
