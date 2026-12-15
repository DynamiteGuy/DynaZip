DynaZip test build
==================

To install:
  1. Unzip this download into a folder.
  2. Right-click Install.ps1 and choose "Run with PowerShell".
  3. Say Yes when Windows asks for administrator rights.

Then find DynaZip in the Start menu, double-click a .zip file, or right-click any file or
folder in Explorer and look for "DynaZip".

Why the extra step: this test build is signed with a test certificate (DynaZip-Test.cer) instead
of a paid code-signing certificate. Install.ps1 tells Windows to trust that one certificate
before it installs the package. Each build comes with its own certificate.

To remove DynaZip, right-click Uninstall.ps1 and choose "Run with PowerShell".
