# Installation

CreatioHelper ships as a portable download: there is no installer to run and nothing is written outside the folder you unpack it into.

## Requirements

- Windows for the IIS features; the rest runs on Linux too
- Administrator rights: CreatioHelper manages IIS sites, application pools and Windows services, so Windows shows an elevation prompt on every start
- Redis — optional, for cache management
- [Syncthing](https://syncthing.net/) — optional, for real-time distributed file synchronization

## winget (Windows)

```powershell
winget install fejdraus.CreatioHelper
```

This installs the desktop application. The package is portable: winget unpacks it and registers a `creatio-helper` command, but creates no Start menu or desktop shortcut.

## Manual download

Download `CreatioHelper-Desktop-win-x64-<version>.zip` (or `-linux-x64-` on Linux) from the [latest release](https://github.com/fejdraus/CreatioHelper/releases/latest), unpack it anywhere and run `CreatioHelper.exe` from the unpacked folder.

The CLI ships as its own download (`creatio-helper-cli-win-x64-<version>.zip`) under its own `cli-v*` releases.

## Editions

Each release carries two editions of the Desktop app and of the CLI, for `win-x64` and `linux-x64`.

| Archive | What it is |
|---|---|
| `CreatioHelper-Desktop-<rid>-<version>.zip`<br>`creatio-helper-cli-<rid>-<version>.zip` | One self-contained file. Unpacks itself into a temporary folder on the first start. |
| `CreatioHelper-AOT-Edition-Desktop-<rid>-<version>.zip`<br>`creatio-helper-cli-AOT-Edition-<rid>-<version>.zip` | Compiled ahead of time to native code. Roughly half the size and starts without unpacking, but it is a program file next to the native libraries it cannot bundle — keep the folder together. |

Both editions hold the same functionality; pick either. The Desktop update keeps you on the edition you installed.

## Running after installation

Open a **new** terminal - the command is registered on `PATH` during installation and sessions started earlier will not see it yet - then run:

```powershell
creatio-helper
```

Settings are kept in memory unless you create an empty `settings.json` next to the executable - see [Configuration](#configuration).

## Configuration

Settings are stored in memory by default and reset on each restart. To persist settings across restarts, create an empty `settings.json` file in the same folder as the executable. CreatioHelper will automatically read from and write to it.
