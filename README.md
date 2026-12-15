# DynaZip

A file archiver for Windows 10 and 11: create and extract ZIP archives (ZIP64, AES-256, split archives),
extract 7z, RAR, TAR and more, with drag and drop and an Explorer right-click menu.

Status: **Phase 4, Explorer menu and installer.** See the build plan for the roadmap.

## Desktop app

Open an archive and browse it like a folder. Drop files on the window to make a new archive, or
to add them to the one that is open (into the folder you are looking at). Drag files out to
Explorer to extract them. Extract, Test, Rename and Delete work on the selection, with progress,
speed, time left and Cancel for every job. Encrypted archives ask for the password once.

Keys: Enter opens, Backspace goes up, F2 renames, Del deletes, Ctrl+N new, Ctrl+O open,
Ctrl+E extract, Ctrl+T test.

Changing an archive (add, rename, delete) writes a new copy next to it and swaps it in only when
everything worked, so a failure or Cancel never damages the original. Split archives open read only.

## Installer and Explorer menu

CI builds an MSIX installer for x64 and ARM64 (the `DynaZip-installer` artifact). It adds DynaZip
to the Start menu, makes it an app for .zip and .zipx files, and adds a **DynaZip** submenu to the
Explorer right-click menu (in the Windows 11 main menu, not only "Show more options"):

- Open with DynaZip, Extract here, Extract to "Name\" (archives)
- Add to "Name.zip", Add to archive... (any files or folders)

Test builds are signed with a throwaway `CN=DynaZip Test` certificate made fresh in each CI run;
its private key is never saved. `installer/Install.cmd` (which runs `Install.ps1`) trusts that certificate and installs the
package for the PC's architecture. See `installer/README.txt`.

The app also takes these verbs on its command line, which the menu uses:
`DynaZip.exe [open|add|add-to-zip|extract-here|extract-to] [--list file] [paths...]`.

## Command line

```powershell
dynazip add archive.zip file.txt folder\ [--level store|fast|normal|max]
dynazip add secret.zip folder\ --encrypt aes256          # asks for the password
dynazip add big.zip folder\ --split 700m                  # big.z01, big.z02, ... big.zip
dynazip extract archive.zip [destination] [--overwrite] [--password pw]
dynazip list archive.zip
dynazip test archive.zip [--password pw]
```

## Layout

| Path | What it is |
| --- | --- |
| `src/DynaZip.Core` | Format-independent model, archive service, safe-extract rules |
| `src/DynaZip.Formats.Zip` | Our ZIP engine, written from PKWARE APPNOTE and the AE-2 AES spec |
| `src/DynaZip.Formats.Other` | Adapter over SharpCompress and ZstdSharp (Phase 5) |
| `src/DynaZip.Cli` | `dynazip` command line |
| `src/DynaZip.App` | WinUI 3 desktop app (window, dialogs, drag and drop) |
| `src/DynaZip.App.Logic` | The app's view models and folder tree, unit tested without a window |
| `src/DynaZip.ShellExt` | C++ Explorer menu DLL (Phase 4) |
| `tests/DynaZip.Tests` | Unit, round-trip and interop tests |

## Build

Requires Windows 10/11 and the .NET 10 SDK.

```powershell
dotnet build DynaZip.slnx
dotnet test DynaZip.slnx
dotnet run --project src/DynaZip.App
```

The core libraries, CLI and tests also build on Linux and macOS for quick iteration
(`dotnet test tests/DynaZip.Tests`); the desktop app needs Windows.

## Rules

Read [docs/clean-room.md](docs/clean-room.md) before contributing.
