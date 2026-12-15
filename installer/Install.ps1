<#
  Installs a DynaZip test build.

  Test builds are signed with a throwaway certificate ("CN=DynaZip Test") that is made fresh for
  every build. Windows only installs signed packages it trusts, so this script:
    1. removes any older DynaZip Test certificates from Trusted People,
    2. adds the one that came with this build (DynaZip-Test.cer),
    3. installs the package that matches this PC (x64 or ARM64).
  It needs administrator rights because the certificate goes in the machine store.

  Easiest: double-click Install.cmd. Everything is also written to %TEMP%\DynaZip-install.log.
#>
param([switch]$Elevated)  # set on the elevated relaunch
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:TEMP 'DynaZip-install.log'
$script = $MyInvocation.MyCommand.Path
$here = Split-Path -Parent $script


$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
  [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
  # Elevated windows can't see mapped network drives, so the files must be on a local disk.
  if ($here -match '^\\\\' -or ((Get-PSDrive ($here.Substring(0, 1)) -ErrorAction SilentlyContinue).DisplayRoot)) {
    Write-Host "Please copy this folder to a local disk (for example Downloads) and run it from there." -ForegroundColor Red
    return
  }
  Write-Host "Asking Windows for administrator rights. A new window opens for the install."
  try {
    # -NoExit keeps the new window open, even if PowerShell itself can't run the script.
    Start-Process powershell.exe -Verb RunAs -ArgumentList @(
      '-NoProfile', '-NoExit', '-ExecutionPolicy', 'Bypass', '-File', "`"$script`"", '-Elevated')
  }
  catch {
    Write-Host "Administrator rights were not granted, so nothing was installed." -ForegroundColor Red
  }
  return
}

Start-Transcript -Path $log -Force | Out-Null
try {
  Write-Host "DynaZip installer, running from $here"
  # Files unzipped from a download are marked as coming from the internet; clear that.
  Get-ChildItem -Path $here | Unblock-File

  $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
  $package = Get-ChildItem -Path $here -Filter "DynaZip_*_$arch.msix" | Select-Object -First 1
  if (-not $package) { throw "No DynaZip package for $arch was found in $here. Unzip the whole download first." }
  $cer = Join-Path $here 'DynaZip-Test.cer'
  if (-not (Test-Path $cer)) { throw "DynaZip-Test.cer was not found in $here. Unzip the whole download first." }

  Write-Host "Trusting the DynaZip test certificate..."
  Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Subject -eq 'CN=DynaZip Test' | Remove-Item
  Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null

  Write-Host "Installing $($package.Name)..."
  # A newer build can be signed by a different test certificate, so remove the old one first.
  Get-AppxPackage -Name DynaZip | Remove-AppxPackage
  Add-AppxPackage -Path $package.FullName -ForceApplicationShutdown

  $installed = Get-AppxPackage -Name DynaZip
  Write-Host ""
  Write-Host "DynaZip $($installed.Version) is installed." -ForegroundColor Green
  Write-Host "Find it in the Start menu, or right-click a file in Explorer."
}
catch {
  Write-Host ""
  Write-Host "Install failed: $($_.Exception.Message)" -ForegroundColor Red
  Write-Host "The details are in $log"
}
finally {
  Stop-Transcript | Out-Null
}
