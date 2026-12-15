# DynaZip.ShellExt

Native C++ `IExplorerCommand` DLL for the Explorer right-click menu.

It stays deliberately small: it builds a "DynaZip" submenu and starts `DynaZip.exe` with a verb and
a temporary list file of the selected paths. All archive work happens in the .NET app, never inside
Explorer. The Windows 11 top-level menu requires package identity, so this DLL ships inside the
MSIX package and is registered in `src/DynaZip.App/Package.appxmanifest`
(CLSID `A6D73974-94B2-407D-8969-746711DC6BFC`).

Build with CMake and Visual Studio (static CRT, /guard:cf):

    cmake -S src/DynaZip.ShellExt -B build/shellext-x64 -A x64
    cmake --build build/shellext-x64 --config Release
    build/shellext-x64/Release/DynaZip.ShellExt.Test.exe build/shellext-x64/Release/DynaZip.ShellExt.dll

`DynaZip.ShellExt.Test` loads the DLL the way Explorer does and checks the menu for several selections.
