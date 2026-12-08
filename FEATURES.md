# Features

What the Desktop application, the Agent service and the CLI each do. For the command-line flags see the **[CLI Reference](./CLI_REFERENCE.md)**; for the database cleanup, **[Database Cleanup](./DATABASE_CLEANUP.md)**; for a walkthrough of the Desktop, the **[User Guide](./USER_GUIDE.md)**.

## Desktop Application

- **Package Installation**: Install packages into Creatio with optional cleanup
  - Delete packages before and/or after installation
  - Prevalidate packages before installation
  - Automatic reset of stale `IsLocked`/`IsChanged` flags for locked packages (SysPackage.InstallType = 1) before install — clears leftover SVN-style locks that would otherwise prevent schema updates. Optional checkbox extends the reset to unlocked (developer) packages.
- **File Design Mode**: Synchronize packages between Creatio database and filesystem
  - Download packages from Creatio DB to filesystem (Creatio → FS)
  - Upload packages from filesystem to Creatio DB (FS → Creatio)
  - Clean & Validate package sources — also reports unresolved merge conflicts left in the sources by Git or SVN (conflict markers, half-finished merges and leftover `.mine`/`.r123`/`.orig`/`.rej` files), which otherwise surface much later as a compilation failure
  - Clean & Validate also parses the C# and client schema sources and reports syntax errors with file and line, so a stray brace is caught in seconds instead of surfacing minutes later as a compilation failure. Syntax only: type and reference errors still belong to the compiler
- **Compilation**: Compile the configuration via WorkspaceConsole integration. Every mode builds both halves — the server assembly (`conf/bin`) and the client static content (`conf/content`) — so neither is left stale.

  | Mode | Chain | Notes |
  |---|---|---|
  | **Compile** (default click) | `Build` + `BuildConfiguration -force=False` on Creatio 8.0.10+, else `RegenerateSchemaSources` + `BuildConfiguration -force=False` | Incremental compile of changed schemas. On 8.0.10+ it uses the same `Build` operation as the web *Compile* button; on older versions it regenerates every schema source from metadata first (self-healing). |
  | **Fast Compile** (dropdown) | `Build` + `BuildConfiguration -force=False` | Compiles only the changed schemas — the same operation behind the Creatio web *Compile* button. Roughly 3x faster than *Compile* on a large configuration. Requires **Creatio 8.0.10+**; disabled on older versions. |
  | **Compile All** (dropdown) | `Rebuild` + `BuildConfiguration -force=True` | Full rebuild of all schemas — the same operation behind the Creatio web *Compile all* button. Requires **Creatio 8.0.10+**; falls back to *Extra Compile* on older versions. |
  | **Extra Compile** (dropdown) | `RegenerateSchemaSources` + `RebuildWorkspace` + `BuildConfiguration -force=True` | Extra self-healing rebuild — regenerates every schema source from metadata, then a full server and client rebuild. Works on all versions. |

- **Configuration Rollback**: Roll back to the state before the last package installation. Creatio writes a configuration backup automatically on every install (`conf/backup`); this exposes it as a one-click rollback that stops the site, restores, compiles, clears Redis and starts back up. Shows which packages will be reverted or removed before you confirm. Requires **Creatio 8.0.2+**.
- **Connection Strings Editor**: Edit `ConnectionStrings.config` of the selected site through a form instead of raw XML
  - Smart per-field editing for `db`, `redis`, `messageBroker`, `elasticsearchCredentials`, `influx`, `s3Connection` and path entries
  - Database type detected automatically from `Web.config` / `Terrasoft.WebHost.dll.config` — MS SQL Server, PostgreSQL and Oracle (including TNS descriptors) are all supported
  - Redis mode selector: Single node / Cluster (Creatio 7.18.0+) / Sentinel (deprecated, hidden on 7.18.3+); cluster nodes are edited as a host:port list
  - Unknown parameters (`Pooling`, `Max Pool Size`, `maxReadPoolSize`, `useTls`, …) are preserved and editable via an **Other parameters** field per section
  - Entries missing from the file are created on save only when their fields are filled
- **WorkspaceConsole Problem Reporting**: errors and warnings written by WorkspaceConsole into its own log file are parsed after every operation and surfaced in the application output, so a failed import or compilation no longer has to be chased down in the log on disk
- **Live Status Bar**: Creatio version, IIS pool/site state (or service state in Folder mode) and application health for the selected site, refreshed every 10 seconds and after each deployment. Health is an HTTP check against the application itself, so it catches the case where the pool is running but the app is down.
- **License Management**: Generate license requests and load licenses into Creatio
- **IIS / Folder Mode**: Manage Creatio via IIS (automatic start/stop of sites and app pools) or directly via folder path without IIS
  - The site list is searchable from inside the field itself — type any part of a site name, its physical path or its application pool to narrow it; the chevron always opens the full list
  - **Open folder** opens the selected site's directory in the file manager
  - The address the site is reached at is shown beside the site field, derived from the IIS bindings or, in Folder mode, from the Kestrel endpoints in `appsettings.json`. Left click opens it in the browser, right click copies it to the clipboard
- **Redis Integration**: Check Redis status and clear cache after deployments
- **Multi-Server Synchronization**: Apply changes across multiple Creatio instances simultaneously
  - **SFTP File Copy**: Incremental rsync-style synchronization over SSH/SFTP (SSH.NET). Works from any OS to any Linux/macOS target — only changed files are transferred (size + mtime comparison). Per-server SSH credentials (password or private key). Configurable folder list per server; leave empty to sync the entire site directory.
  - **External Syncthing Integration**: Connect to external Syncthing instance via REST API
    - Real-time synchronization monitoring via Events API
    - Multi-folder support (e.g., separate folders for Terrasoft.WebApp and bin)
    - Pause/Resume folders during operations
    - Direct link to Syncthing Web UI
  - Bulk IIS management across all target servers
- **Database Cleanup** (MS SQL Server only): Strip a copy of a production database down to the rows you still need — for a demo stand, a developer machine or a support reproduction. You name the sections whose data must go, the tool follows the schema to find what has to go with them, and the records you mark as kept survive with the references to them repointed instead of emptied. The plan lives in the database it was built from; a run takes a lock, journals every step and can be resumed after an interrupted process. It deletes rows for good — see **[Database Cleanup](./DATABASE_CLEANUP.md)** for the full guide.
- **Automatic Updates**: Background check against GitHub Releases (Stable/Beta channels). On Windows downloads, replaces files and restarts in one click; on Linux/macOS opens the release page in the browser. The update takes the archive of the edition you are running.

## Agent Service

- **HTTP API**: Remote control and monitoring of Creatio instances
- **Automation**: Scriptable deployments and operations
- **Built-in Sync** _(in development)_: Native Syncthing-inspired sync protocol implementation ([planned features](./SYNC_README.md))

## CLI (`creatio-helper-cli`)

Headless deployment automation following the same "execute what is filled in" philosophy as the Desktop app. Available for `win-x64` and `linux-x64` in every release ZIP.

```bash
creatio-helper-cli [options]                          # Run deployment
creatio-helper-cli restore --list|--yes [options]     # Inspect or roll back the last package installation
creatio-helper-cli redis-clear [options]              # Clear Redis cache
creatio-helper-cli iis start|stop|restart [options]   # Manage IIS pools/sites (Windows)
creatio-helper-cli lic load|request [options]         # Load a license, or save a license request
creatio-helper-cli cleanup-introspect [options]       # Read the schema of a database
creatio-helper-cli cleanup-plan [options]             # Build a cleanup plan, change nothing
creatio-helper-cli cleanup-run [options]              # Run the plan (dry run unless --execute is given)
```

Every flag, every `--server` key and worked examples are in the **[CLI Reference](./CLI_REFERENCE.md)**. The cleanup commands have their own guide: **[Database Cleanup](./DATABASE_CLEANUP.md)**.
