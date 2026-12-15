<#
  Installs a DynaZip test build.

  Test builds are signed with a throwaway certificate ("CN=DynaZip Test") that is made fresh for
  every build. Windows only installs signed packages it trusts, so this script:
    1. removes any older DynaZip Test certificates from Trusted People,
    2. adds the one that came with this build (DynaZip-Test.cer),
    3. installs the package that matches this PC (x64 or ARM64).
  It asks for administrator rights because the certificate goes in the machine store.

  Run it by right-clicking Install.ps1 and choosing "Run with PowerShell".
#>
param([switch]$Elevated)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
  Start-Process powershell.exe -Verb RunAs -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$($MyInvocation.MyCommand.Path)`"", '-Elevated')
  return
}

try {
  $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
  $package = Get-ChildItem -Path $here -Filter "DynaZip_*_$arch.msix" | Select-Object -First 1
  if (-not $package) { throw "No DynaZip package for $arch was found next to this script." }

  Write-Host "Trusting the DynaZip test certificate..."
  Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Subject -eq 'CN=DynaZip Test' | Remove-Item
  Import-Certificate -FilePath (Join-Path $here 'DynaZip-Test.cer') -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null

  Write-Host "Installing $($package.Name)..."
  # A newer build of the same version can't update in place when its signature changed, so remove first.
  Get-AppxPackage -Name DynaZip | Remove-AppxPackage
  Add-AppxPackage -Path $package.FullName -ForceApplicationShutdown

  Write-Host ""
  Write-Host "DynaZip is installed. Find it in the Start menu, or right-click a file in Explorer."
}
catch {
  Write-Host ""
  Write-Host "Install failed: $($_.Exception.Message)" -ForegroundColor Red
}
if ($Elevated) { Read-Host "Press Enter to close" }
