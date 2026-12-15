DynaZip test build
==================

To install:
  1. Unzip this download into a folder.
  2. Double-click Install.cmd.
  3. Say Yes when Windows asks for administrator rights. A second window shows the install
     and stays open so you can read the result.
  If anything goes wrong, the details are in %TEMP%\DynaZip-install.log.

Then find DynaZip in the Start menu, double-click a .zip file, or right-click any file or
folder in Explorer and look for "DynaZip".

Why the extra step: this test build is signed with a test certificate (DynaZip-Test.cer) instead
of a paid code-signing certificate. Install.ps1 tells Windows to trust that one certificate
before it installs the package. Each build comes with its own certificate.

To remove DynaZip, double-click Uninstall.cmd.
