# CreatioHelper CLI Reference

Full command and option reference for `creatio-helper-cli`. For the database cleanup commands see **[Database Cleanup](./DATABASE_CLEANUP.md)**; for the Desktop application see the **[User Guide](./USER_GUIDE.md)**.

Headless deployment automation following the same "execute what is filled in" philosophy as the Desktop app. Available for `win-x64` and `linux-x64` in every release ZIP.

```bash
creatio-helper-cli [options]                          # Run deployment
creatio-helper-cli restore --list [options]           # Show what the last package installation backed up
creatio-helper-cli restore --yes [options]            # Roll back to the state before the last installation
creatio-helper-cli redis-clear [options]              # Clear Redis cache
creatio-helper-cli iis start|stop|restart [options]   # Manage IIS pools/sites (Windows)
creatio-helper-cli lic load [options]                 # Load license response file into Creatio
creatio-helper-cli lic request [options]              # Save license request file from Creatio
creatio-helper-cli cleanup-introspect [options]       # Read the schema: tables, references, triggers, identifier anomalies
creatio-helper-cli cleanup-plan [options]             # Build the cleanup plan and the two decision files, change nothing
creatio-helper-cli cleanup-run [options]              # Run the plan (dry run unless --execute is given)
```

**`restore` options:**

| Flag | Description |
|------|-------------|
| `--list` | Only show the backup contents, restore nothing |
| `--yes` | Confirm the restore (required; the operation cannot be undone) |
| `--no-package-data` | Do not reinstall package data |
| `--ignore-sql-compatibility` | Skip the SQL script backward compatibility check |

**Options:**

| Flag | Description |
|------|-------------|
| `--settings <path>` | Load `AppSettings` from JSON (same format as Desktop `settings.json`) |
| `--site <path>` | Filesystem site path (overrides settings) |
| `--iis-site <name>` | IIS site name (Windows only) — auto-resolves app pool |
| `--service-name <name>` | Windows/Linux service name (Folder mode) |
| `--packages-path <path>` | Install packages from path |
| `--delete-before "A,B"` | Delete packages before installation |
| `--delete-after "A,B"` | Delete packages after installation |
| `--prevalidate true\|false` | Prevalidate before install |
| `--reset-unlocked-flags` | Also reset `IsLocked`/`IsChanged` on unlocked packages (locked are reset by default during install) |
| `--compile incremental\|fast\|full\|extra\|none` | Compile strategy. `fast` (changed schemas) and `full` (all schemas) use the web-facade `Build`/`Rebuild` operations and require Creatio 8.0.10+ (`fast` falls back to `incremental`, `full` to `extra`, with a warning, on older versions); `extra` is a documented full self-healing rebuild available on all versions; `none` skips compilation entirely — useful for file-sync-only runs |
| `--sync none\|files\|syncthing` | Sync mode for multi-server |
| `--server "name=X,..."` | Add a target server (repeatable; if any `--server` is present, replaces the `ServerList` from `--settings`). See keys below. |
| `--sync-folders "A,B"` | Relative folder paths to sync for all servers (e.g. `"Terrasoft.Configuration"`). Overrides per-server folder list from settings. Leave empty (or omit) to sync the entire site directory. |
| `--sync-exclude "A,B"` | Comma-separated names or glob patterns to exclude from sync (e.g. `"logs,*.log,App_Data"`). Name-only patterns (no `/`) match at any depth; path patterns (with `/`) match relative to the site root. Applies to both files and directories. |
| `--no-redis-clear` | Skip Redis cache clear (useful when attaching IDE to Creatio) |
| `--no-iis-restart` | Skip IIS stop/start during compile (keeps process alive for IDE attach) |
| `--quick-install` | Skip compilation after package install (faster, like clio) |
| `--no-color` | Disable ANSI colors |
| `--quiet` | Only print `[ERROR]` lines |

**`--server` keys:**

| Key | Required | Description |
|-----|----------|-------------|
| `name` | yes | Display name for the server (used in logs) |
| `host` | yes | SSH hostname or IP address |
| `port` | no | SSH port (default: `22`) |
| `user` | yes | SSH username |
| `pass` | one of | SSH password (use `pass` or `key`, not both) |
| `key` | one of | Path to SSH private key file (e.g. `/home/user/.ssh/id_rsa`) |
| `path` | yes | Absolute path to the Creatio site directory on the remote server |
| `service` | no | Linux service name to stop before sync and start after (leave empty to skip) |
| `sudo` | no | Set `sudo=true` to upload via `/tmp` then `sudo mv` — required when the SFTP user cannot write directly to `path` (e.g. `PermitRootLogin no` and site owned by root) |
| `sudo-pass` | no | Sudo password for the SSH user. If omitted, passwordless sudo (`NOPASSWD`) is assumed. Only used when `sudo=true`. |
| `owner` | no | File/directory owner to set after `sudo mv`, in `user:group` format (default: `root:root`). Only used when `sudo=true`. |

**Cleanup options** (`cleanup-introspect`, `cleanup-plan`, `cleanup-run`): see **[Database Cleanup](./DATABASE_CLEANUP.md)**.

**`lic load` options:**

| Flag | Description |
|------|-------------|
| `--lic-file <path>` | Path to the license response file (`.lic`) |

**`lic request` options:**

| Flag | Description |
|------|-------------|
| `--destination <path>` | Directory to save the license request file |
| `--customer-id <id>` | Customer ID for the license request |
| `--file-name <name>` | Output file name (optional) |

**Examples:**

```bash
# Run a full deploy using a saved settings file
creatio-helper-cli --settings .\deploy.json

# Compile-only with no Redis clear and no IIS restart (IDE attach scenario)
creatio-helper-cli --iis-site AstanaMotors --compile incremental --no-redis-clear --no-iis-restart

# Fast compile of changed schemas only (Creatio 8.0.10+)
creatio-helper-cli --iis-site AstanaMotors --compile fast

# Full rebuild of all schemas — the web "Compile all" button (Creatio 8.0.10+)
creatio-helper-cli --iis-site AstanaMotors --compile full

# Extra self-healing rebuild — regenerate, recompile and rebuild everything (any version)
creatio-helper-cli --iis-site AstanaMotors --compile extra

# Show what the last package installation backed up, then roll it back
creatio-helper-cli restore --list --iis-site AstanaMotors
creatio-helper-cli restore --yes --iis-site AstanaMotors

# Install packages and extend the IsLocked/IsChanged reset to developer packages
creatio-helper-cli --iis-site AstanaMotors --packages-path C:\drop\pkgs --reset-unlocked-flags

# Restart IIS pool + site (no app touch)
creatio-helper-cli iis restart --iis-site AstanaMotors

# Install packages without full rebuild (faster, incremental only)
creatio-helper-cli --iis-site AstanaMotors --packages-path C:\drop\pkgs --quick-install

# Sync files to a Linux server via SFTP (skip compilation, skip Redis)
creatio-helper-cli --site /var/www/creatio --sync files --compile none --no-redis-clear \
  --server "name=PROD,host=10.0.0.5,port=22,user=deploy,pass=secret,path=/var/www/creatio,service=creatio" \
  --sync-folders "Terrasoft.Configuration"

# Same via settings file, with CLI override for a different target
creatio-helper-cli --settings deploy.json --sync files --compile none \
  --server "name=STAGING,host=10.0.0.6,port=22,user=deploy,pass=secret,path=/var/www/creatio-staging,service=creatio"

# Sync to multiple servers simultaneously
creatio-helper-cli --site /var/www/creatio --sync files --compile none --no-redis-clear \
  --server "name=SERVER1,host=10.0.0.5,port=22,user=deploy,pass=secret,path=/var/www/creatio,service=" \
  --server "name=SERVER2,host=10.0.0.6,port=22,user=deploy,pass=secret,path=/var/www/creatio,service="

# Sync files excluding logs directory and all .log files
creatio-helper-cli --site /var/www/creatio --sync files --compile none --no-redis-clear \
  --server "name=PROD,host=10.0.0.5,port=22,user=deploy,pass=secret,path=/var/www/creatio,service=creatio" \
  --sync-exclude "logs,*.log"

# Exclude a specific file inside a specific directory (path pattern with /)
creatio-helper-cli --site /var/www/creatio --sync files --compile none --no-redis-clear \
  --server "name=PROD,host=10.0.0.5,port=22,user=deploy,pass=secret,path=/var/www/creatio,service=creatio" \
  --sync-exclude "Terrasoft.WebApp/Web.config"

# Exclude multiple directories, file patterns, and a specific nested file
creatio-helper-cli --site /var/www/creatio --sync files --compile none --no-redis-clear \
  --server "name=PROD,host=10.0.0.5,port=22,user=deploy,pass=secret,path=/var/www/creatio,service=creatio" \
  --sync-exclude "logs,App_Data,*.log,*.bak,Terrasoft.WebApp/Web.config"

# Sync to Linux server where PermitRootLogin is disabled (passwordless sudo required)
# sudo=true: upload to /tmp, then sudo mv + sudo chown + sudo touch
# sudo=true with private key + NOPASSWD sudoers:
creatio-helper-cli --site C:\Site --sync files --compile none \
  --server "name=prod,host=10.0.0.1,user=croot,key=C:\Users\me\.ssh\id_rsa,path=/var/www/creatio,sudo=true,owner=root:root"
# sudoers entry (restrictive): croot ALL=(ALL) NOPASSWD: /usr/bin/mv,/usr/bin/chown,/usr/bin/touch,/usr/bin/mkdir,/usr/bin/rm

# sudo=true with password (no NOPASSWD required):
creatio-helper-cli --site C:\Site --sync files --compile none \
  --server "name=prod,host=10.0.0.1,user=croot,pass=secret,path=/var/www/creatio,sudo=true,sudo-pass=mypassword,owner=root:root"

# Load a license response file
creatio-helper-cli lic load --iis-site AstanaMotors --lic-file C:\licenses\response.lic

# Save a license request file
creatio-helper-cli lic request --iis-site AstanaMotors --destination C:\licenses --customer-id 12345
```
