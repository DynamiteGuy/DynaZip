<#
  Removes DynaZip and the DynaZip test certificate. Right-click and choose "Run with PowerShell".
#>
param([switch]$Elevated)
$ErrorActionPreference = 'Stop'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
  Start-Process powershell.exe -Verb RunAs -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$($MyInvocation.MyCommand.Path)`"", '-Elevated')
  return
}
try {
  Get-AppxPackage -Name DynaZip | Remove-AppxPackage
  Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Subject -eq 'CN=DynaZip Test' | Remove-Item
  Write-Host "DynaZip has been removed."
}
catch { Write-Host "Uninstall failed: $($_.Exception.Message)" -ForegroundColor Red }
if ($Elevated) { Read-Host "Press Enter to close" }
