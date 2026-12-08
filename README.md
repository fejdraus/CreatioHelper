<p align="center">
  <a href="https://send.monobank.ua/jar/4vLgR4UT1p" target="_blank">
    <img src="./support-ukraine.svg" alt="Stand with Ukraine - Donate via Monobank to the 505th Separate Marine Battalion (ZSU)" width="1280"/>
  </a>
</p>

<p align="center">
  <a href="https://github.com/fejdraus/CreatioHelper/releases/latest">
    <img src="./hero.svg" alt="CreatioHelper - Cross-platform automation for Terrasoft Creatio" width="1280"/>
  </a>
</p>

<p align="center">
  <a href="https://github.com/fejdraus/CreatioHelper/releases/latest"><img src="https://img.shields.io/github/v/release/fejdraus/CreatioHelper?filter=desktop-v*&label=desktop&color=blue" alt="Latest Desktop release"/></a>
  <a href="https://github.com/fejdraus/CreatioHelper/releases"><img src="https://img.shields.io/github/v/release/fejdraus/CreatioHelper?filter=cli-v*&label=cli&color=blue" alt="Latest CLI release"/></a>
  <a href="https://github.com/fejdraus/CreatioHelper/releases"><img src="https://img.shields.io/github/downloads/fejdraus/CreatioHelper/total?color=blue" alt="Downloads"/></a>
  <a href="https://github.com/fejdraus/CreatioHelper/actions/workflows/release.yml"><img src="https://img.shields.io/github/actions/workflow/status/fejdraus/CreatioHelper/release.yml?label=build" alt="Build status"/></a>
  <a href="./LICENSE"><img src="https://img.shields.io/github/license/fejdraus/CreatioHelper?color=blue" alt="License"/></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4" alt=".NET 10"/>
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-lightgrey" alt="Supported platforms"/>
</p>

**CreatioHelper** is a comprehensive cross-platform tool for managing Terrasoft Creatio installations. It streamlines development workflows through automation of routine operations and provides both GUI and API interfaces.
**CreatioHelper** is a cross-platform tool for the people who keep Terrasoft Creatio running. Installing a package, compiling the configuration, clearing Redis, restarting the pool, pushing the same change to four servers, cutting a production copy down to a demo stand — the routine around Creatio is a dozen small operations in a dozen places. CreatioHelper puts them behind one window, one command and one HTTP API.

## Why

- **One tool for the whole loop.** Install, compile, roll back, clear the cache, restart the site, sync the servers, trim the database. No scripts to keep, no order to remember.
- **Nothing happens that you did not fill in.** Every operation is driven by the fields you filled: leave one empty and that step is skipped. The same philosophy in the GUI, the CLI and the API.
- **It reads the real state instead of guessing.** The site list, the pool and service state, the database type, the Creatio version and the application health all come from the system itself — the health check is an HTTP call against the application, so it catches a pool that runs while the app is down.
- **The same engine, three faces.** A desktop application to work in, a CLI for the build server, an agent service for remote control. One codebase, so they behave the same.
- **With IIS or without it.** IIS mode manages sites and application pools for you; Folder mode works straight against a directory and a service, on Windows or Linux.
- **Problems surface where you are looking.** WorkspaceConsole errors and warnings are parsed out of its log file after every operation and shown in the application, and package sources are checked for syntax errors and leftover merge conflicts before a compile has a chance to fail on them.
- **It updates itself.** A background check against GitHub Releases, one click to update on Windows, and the update stays on the edition you installed.
- **Free and open.** GPLv3, no account, a portable download. The Desktop and the CLI send nothing anywhere except the update check; the Agent reports telemetry only if you give it an Application Insights connection string yourself.

## What it does

| Capability | What you get |
|---|---|
| **Package installation** | Install packages with optional cleanup before and after, prevalidation, and an automatic reset of stale `IsLocked`/`IsChanged` flags |
| **Compilation** | Four modes through WorkspaceConsole, including the same `Build`/`Rebuild` operations behind the Creatio web *Compile* and *Compile all* buttons |
| **Configuration rollback** | One click back to the state before the last installation, from the backup Creatio writes itself |
| **File design mode** | Packages down from the database to the filesystem and back up, with validation of the sources |
| **Connection strings editor** | `ConnectionStrings.config` through a form instead of raw XML, with the database type detected for you |
| **Multi-server sync** | Incremental rsync-style copy over SSH/SFTP to many Creatio instances at once, or through an external Syncthing |
| **Database cleanup** | Cut a copy of a production database down to the rows you still need, for a demo stand or a reproduction |
| **Licenses, Redis, IIS** | License requests and loading, cache clearing, site and pool management |

The full list, feature by feature, is in **[Features](./FEATURES.md)**.

## Get it

```powershell
winget install fejdraus.CreatioHelper
```

Or download the ZIP from the [latest release](https://github.com/fejdraus/CreatioHelper/releases/latest) and run it from the folder you unpack it into — there is no installer. See **[Installation](./INSTALLATION.md)** for the editions, the Linux download and the CLI.

## Documentation

| Page | What is in it |
|---|---|
| **[Features](./FEATURES.md)** | Every feature of the Desktop application, the Agent and the CLI |
| **[Installation](./INSTALLATION.md)** | Downloads, editions, first start and where the settings live |
| **[User Guide](./USER_GUIDE.md)** | Working in the Desktop application, tab by tab |
| **[CLI Reference](./CLI_REFERENCE.md)** | Every command, flag and `--server` key, with worked examples |
| **[Database Cleanup](./DATABASE_CLEANUP.md)** | Cutting a database down to size, from the Desktop and from the CLI |
| **[Built-in Sync](./SYNC_README.md)** | The native Syncthing-inspired sync protocol planned for the Agent |
| **[Changelog](./CHANGELOG.md)** | What changed in each release |

## Contributing

Bug reports, feature requests and pull requests are welcome — see **[CONTRIBUTING.md](./CONTRIBUTING.md)** for how to build the project and what the conventions are.

Questions and usage discussions belong in **[Discussions](https://github.com/fejdraus/CreatioHelper/discussions)**. Security issues should be reported privately — see **[SECURITY.md](./SECURITY.md)**.

## License

Licensed under the [GNU General Public License v3.0](./LICENSE).

## Acknowledgements

<p align="center">
  <a href="https://banzait.com/" target="_blank">
    <img src="./banza-logo.svg" alt="Banza" height="32"/>
  </a>
</p>

Special thanks to the members of the **PeaceTeam** from **[Banza](https://banzait.com/)** for their invaluable contributions in development and testing:

- **Oleksandr**
- **Anna**
- **Roman**
- **Oleksandr**
- **Viacheslav**
- **Dasha**
- **Anton**
- **Vadym**
- **Roma**
- **Vitia**
- **Olena**
- **Vitalii**
- **Dmytro**
- **KotikSmerit**
- **Olena**
