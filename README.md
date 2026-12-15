# DynaZip

A file archiver for Windows 10 and 11: create and extract ZIP archives (ZIP64, AES-256, split archives),
extract 7z, RAR, TAR and more, with drag and drop and an Explorer right-click menu.

Status: **Phase 1, ZIP engine and command line.** See the build plan for the roadmap.

## Command line

```powershell
dynazip add archive.zip file.txt folder\ [--level store|fast|normal|max]
dynazip extract archive.zip [destination] [--overwrite]
dynazip list archive.zip
dynazip test archive.zip
```

## Layout

| Path | What it is |
| --- | --- |
| `src/DynaZip.Core` | Format-independent model, archive service, safe-extract rules |
| `src/DynaZip.Formats.Zip` | Our ZIP engine, written from PKWARE APPNOTE and the AE-2 AES spec |
| `src/DynaZip.Formats.Other` | Adapter over SharpCompress and ZstdSharp (Phase 5) |
| `src/DynaZip.Cli` | `dynazip` command line |
| `src/DynaZip.App` | WinUI 3 desktop app |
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
