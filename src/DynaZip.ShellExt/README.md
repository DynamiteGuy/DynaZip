# DynaZip.ShellExt

Native C++ `IExplorerCommand` DLL for the Explorer right-click menu. Built in Phase 4.

It stays deliberately small: it builds the menu (Add to archive, Extract here, Extract to folder)
and launches `DynaZip.exe` with arguments. All archive work happens in the .NET app, never inside Explorer.
The Windows 11 top-level menu requires package identity, so this ships inside the MSIX package.
