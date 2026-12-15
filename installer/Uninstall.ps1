<#
  Removes DynaZip and the DynaZip test certificate. Easiest: double-click Uninstall.cmd.
#>
param([switch]$Elevated)  # set on the elevated relaunch
$ErrorActionPreference = 'Stop'
$script = $MyInvocation.MyCommand.Path
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
  try {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @(
      '-NoProfile', '-NoExit', '-ExecutionPolicy', 'Bypass', '-File', "`"$script`"", '-Elevated')
  }
  catch { Write-Host "Administrator rights were not granted, so nothing was removed." -ForegroundColor Red }
  return
}
try {
  Get-AppxPackage -Name DynaZip | Remove-AppxPackage
  Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Subject -eq 'CN=DynaZip Test' | Remove-Item
  Write-Host "DynaZip has been removed." -ForegroundColor Green
}
catch { Write-Host "Uninstall failed: $($_.Exception.Message)" -ForegroundColor Red }
