@echo off
rem Double-click to install DynaZip. Runs Install.ps1 without changing PowerShell settings.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1"
pause
