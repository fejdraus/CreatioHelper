# Database Cleanup

Strip a copy of a production Creatio database down to the rows you still need — for a demo stand, a developer machine, or a support reproduction that has to carry real data without carrying all of it.

The cleanup is available in the Desktop application (**Cleanup** tab) and in the CLI (three `cleanup-*` commands). It is written for **MS SQL Server only**.

> **It deletes rows for good. There is no undo.** Work on a restored copy, or on a database you have a backup you can return to. Nothing in this tool restores what it deleted.

## Contents

- [What it does](#what-it-does)
- [Before you start](#before-you-start)
- [Desktop walkthrough](#desktop-walkthrough)
- [CLI walkthrough](#cli-walkthrough)
- [The two decision files](#the-two-decision-files)
- [What the tool keeps in the database](#what-the-tool-keeps-in-the-database)
- [Troubleshooting](#troubleshooting)

## What it does

You name the **sections whose data must go** — the roots. The tool reads the schema and follows every foreign key out of those roots to find what else has to go with them: the deletion closure. Everything the closure never reaches survives.

Four more things shape the result:

- **Classes.** Every table is classified from its schema and its name — `Platform`, `Config`, `Business`, `Log`, `State` or `Unknown`. Journals (`Log`) and process state (`State`) can be emptied wholesale instead of row by row, which is far cheaper than following links into them.
- **The keep list.** Records that must survive even though the closure would take them. A reference from a surviving row to a deleted record is not emptied: it is **repointed** to a record you mark as the target. The platform's own Supervisor user and contact are the built-in targets for `SysAdminUnit` and `Contact`; for `Account` you choose one.
- **Orphans.** Rows that already pointed at nothing before this cleanup started. Collecting them is optional and off by default in the CLI (`--keep-orphans` to keep them).
- **Row conditions.** A date condition on `CreatedOn` and a cap on how many rows a step may delete, set for every table at once or per table.

The result is a **plan**: an ordered list of steps, each with a table, an action, a strategy and the reason it is there. The plan is written into the database it was built from, so the decisions survive a restart and can be loaded again.

A **run** executes that plan. It takes an exclusive application lock on the database (`sp_getapplock`, resource `CreatioHelper.Cleanup`), writes every step into a journal as it goes, and checks a set of invariants at the end. If the process dies, the run stays open in the journal: another run cannot start until it is resumed or cancelled.

A plan is bound to the database it was built from and refuses to run anywhere else — two databases restored from the same backup carry the same schema, so a schema fingerprint could not tell them apart. The fingerprint is used for a different question: whether the schema changed under a plan that was built earlier.

## Before you start

- **MS SQL Server.** A site on PostgreSQL is refused with a message, and so is a site whose `db` connection string carries `Port`, `Host`, `Username`, `SSL Mode` or `Pooling Mode` — those read as a PostgreSQL string. In the Desktop the **Cleanup** tab is not shown at all for a site that is not MS SQL.
- **A copy, or a backup.** See the warning above.
- **Administrator rights**, when you work through an IIS site: reading the IIS configuration needs them, and without them the command refuses rather than working on a live database.
- **The site will be stopped.** Both *Build plan* and *Run cleanup* stop the site and its application pool (or the service, in Folder mode) and wait until it is fully stopped — a running site writes rows the plan cannot see. They leave it stopped when they finish, so start it by hand once the database is the way you want it. If nothing of this machine is selected to serve the database, nothing is stopped and you are told so: stop every node that serves it by hand.

## Desktop walkthrough

The **Cleanup** tab appears for MS SQL sites. Its toolbar:

| Button | What it does |
|---|---|
| **Build plan** | Stops the site, reads the schema, classifies the tables, resolves the keep list and builds the plan. Changes no business data. |
| **Run cleanup** | Executes the plan. Enabled only with *I understand the risk* ticked. |
| **Stop cleanup** | Stops the run after the step that is executing right now. The rows already deleted stay deleted. |
| **Load plan** | Takes the plan the last run was executed with from the journal of this database instead of walking the schema again. An unfinished run carries on from the step it stopped at; a finished one starts over. |
| **Cancel cleanup** | The database still holds a run nobody is executing: mark it cancelled so a new run can start. Use it after the application died mid-run. |
| **I understand the risk** | The gate on *Run cleanup*. |
| **Profile** / **Apply** / **Manage ▾** | Settings profiles — see [below](#settings-profiles). |

### 1. Sections

The list is every section registered in `SysModule`, with its table, its row count, the captions it is shown under in the interface, and marks (`lookup`, `system module`, `not in any workplace`).

- **Delete data** — make this section a root of the plan: its data is deleted.
- **Keep** — keep this section whole: the plan deletes nothing from it.
- **Planned** (read-only) — the plan deletes the data of this section, either because it is a root or because it is reached through links.
- **In this plan** — in words: root of this plan, emptied whole, reached through links, or not reached.

Three switches above the list apply whatever the chosen sections are:

- **empty journals** — empty every table classified as a journal.
- **empty process state** — empty every table holding the state of process instances.
- **collect orphans** — repair references that were already broken before this cleanup: delete rows whose parent is gone, clear dangling references, and move the author of orphaned rows to the chosen target.

### 2. Records to keep

**Pick records to keep…** opens one tab per section whose data the plan deletes: search it, tick the records that must survive, and add them all at once.

| Column | Meaning |
|---|---|
| **Object**, **Record** | The table and the name of the record. |
| **Held by** | Why it is on the list — the resolver's reason, or *listed in the keep file*. |
| **Keep risk** | *not guaranteed*: this row is deleted anyway when the record it must point at goes, because the column is mandatory and the parent has no replacement. The marks appear once the plan is built. |
| **Repoint target** | References of surviving rows to deleted records of this table are moved to this record. |
| **Decision** | *keep with its data* or *keep, drop its data* — keep the record itself but let what hangs off it go. |

**Release all** releases every record on the list, whatever the search shows, except the ones the cleanup depends on: records the platform runs on, records a system setting or a configuration table names, the repoint targets, and the last account.

**At least one account must be kept** before the plan can be built: references of surviving rows to deleted accounts are moved to it instead of being emptied.

### 3. Log tables

What the tool reads as a journal, by the rule shown in the **Rule** column, with rows and size. Tick **Keep** to leave a table alone. **Pick tables that hold journals…** adds the journals the rule missed — they are emptied with the rest when journals are emptied. A table you added yourself can be dropped from the list again.

### 4. Advanced

Every table with rows, its class, the rule that classified it, what the plan will do to it, and the per-table decisions.

**For every table** (above the list) sets one condition for all of them:

| Control | Meaning |
|---|---|
| **date condition** | *no date condition*, *created before*, *created after*, *created on*. Deletes only the rows the condition selects, by their `CreatedOn` value. Tables without a `CreatedOn` column are not reached by it. |
| **date** | *Before*: rows created before this day. *After*: rows created from the next day on. *On*: rows created during this day. |
| **max rows** | Delete at most this many rows per table the plan empties whole, oldest first. Rows the cascade brings along are not counted against it, and a table the plan only reaches through links is not limited at all. |

Per table, in the list:

- **Decision** — `auto` (what the plan decided), `keep` (leave it alone), `empty` (empty it whole), `clean`.
- **Date condition** / **Date** / **Max rows** — the same condition for this table alone. It wins over the one set for every table. The extra option *every row, ignore the global one* exempts this table from the global condition.
- **Keep risk** — as on the *Records to keep* tab, for the table.

### 5. Running it

Tick **I understand the risk**, then **Run cleanup**.

**The Desktop always performs a real run.** There is no dry run in the application: the checkbox is the only gate, and what follows deletes rows. If you want to see what a plan would do without touching the data, use the CLI: `cleanup-run` without `--execute` materializes the working sets and verifies the plan, and writes nothing to business tables.

While a run is going, a panel above the tabs shows **State**, **Steps**, **Rows deleted**, **Elapsed** and the step executing right now.

Three output tabs record what happened, and each can mirror itself to a file next to the application:

| Tab | File |
|---|---|
| **Warnings** | `cleanup-warnings.txt` |
| **Execution log** | `cleanup-log.txt` |
| **Run report** | `cleanup-report.txt` |

### Settings profiles

A profile holds what you filled in by hand: the sections to delete, the three switches, the declared journals, and the decisions on tables and records. **Manage ▾** saves a profile, deletes it, exports it to a file you can carry to another computer, or imports one. **Apply** replaces the settings on screen with a profile's and builds the plan again.

**Remove the cleanup tables…**, in the same menu, drops every table this tool keeps in the database. The data of Creatio is not touched.

## CLI walkthrough

Three commands, and nothing is deleted until the last one — and even then only with `--execute`.

| Command | What it does |
|---|---|
| `cleanup-introspect` | Reads the schema: tables, references, triggers, identifier anomalies. Only reads, and leaves the site alone. |
| `cleanup-plan` | Builds the plan and the two decision files. Changes nothing in the database. |
| `cleanup-run` | Runs the plan. A dry run unless `--execute` is given. |

**Options** (all three commands):

| Flag | Description |
|------|-------------|
| `--connection <string>` | Connection string of the database to work on |
| `--site <path>` | Read the connection string from the site's `ConnectionStrings.config` instead |
| `--out <path>` | Write the introspection, plan or run report to this JSON file |
| `--roots "Contact,Account"` | Tables whose rows start the deletion closure (default: `Contact`, `Account`) |
| `--keep-out <path>` | Generate the keep file: the records the cleanup must not delete, with the reason each is held by |
| `--keep-file <path>` | Apply that keep file; edit `Keep` to `false` to drop a record the resolver wanted to save |
| `--tables-out <path>` | Generate the table file: every table with rows, its class and what the plan would do to it |
| `--tables-file <path>` | Apply that table file; set `Action` to `keep` or `empty` where the plan asks for a decision |

**`cleanup-run` options:**

| Flag | Description |
|------|-------------|
| `--execute` | Actually delete. Without it the run is a dry run that only materializes and verifies |
| `--remove-journal` | Delete the journal tables when the run finishes, leaving no trace of the cleanup in the database. Without it the journal stays: it blocks a second concurrent run and records what was done |
| `--keep-logs` | Do not empty log tables: only rows linked to the deleted records go |
| `--keep-orphans` | Do not collect rows that already pointed at nothing before this run |
| `--keep-state` | Do not empty process state tables |
| `--resume` | Continue the run left open by an interrupted process: steps already finished are skipped |
| `--cancel-open-run` | Close a run left open by an interrupted process, so a new run can start. Works on its own, without `--execute` |

`cleanup-plan` and `cleanup-run` stop the IIS site and its application pool before they start and leave them stopped when they finish.

### The three-step conversation

```bash
# 1. Look first: what tables, references and triggers are there, and where the identifiers are odd
creatio-helper-cli cleanup-introspect --site C:\Site --out schema.json

# 2. Build the plan and the two decision files — this changes nothing in the database
creatio-helper-cli cleanup-plan --site C:\Site --keep-out keep.json --tables-out tables.json

#    Now edit the two files by hand:
#      keep.json   — set Keep to false for a record the resolver wanted to save but you do not need
#      tables.json — set Action to keep or empty where the plan asks for a decision

# 3. Dry run: materializes the working sets and verifies the plan, writes nothing to business tables
creatio-helper-cli cleanup-run --site C:\Site --keep-file keep.json --tables-file tables.json --out dry.json

# 4. The real run — this deletes rows and cannot be undone
creatio-helper-cli cleanup-run --site C:\Site --keep-file keep.json --tables-file tables.json --execute
```

### Other scenarios

```bash
# Start the closure from different sections instead of the default Contact and Account
creatio-helper-cli cleanup-plan --site C:\Site --roots "Lead,Opportunity" --keep-out keep.json --tables-out tables.json

# Work on a restored copy by connection string, without touching any IIS site
creatio-helper-cli cleanup-run --connection "Data Source=.;Initial Catalog=CreatioDemo;Integrated Security=SSPI" --execute

# Keep the journals and the process state as they are; delete only the business rows
creatio-helper-cli cleanup-run --site C:\Site --keep-logs --keep-state --execute

# A process was interrupted mid-run: continue where it stopped
creatio-helper-cli cleanup-run --site C:\Site --resume --execute

# ... or give up on that run so a new one can start
creatio-helper-cli cleanup-run --site C:\Site --cancel-open-run

# Hand over a clean database with no sign of the tool in it
creatio-helper-cli cleanup-run --site C:\Site --execute --remove-journal
```

## The two decision files

Both are plain JSON, written by `--keep-out` / `--tables-out` and read back by `--keep-file` / `--tables-file`. The decisions the Desktop stores in the database are the same decisions, so a plan built in either place can be carried to the other.

### keep.json — the records that survive

Grouped by table:

```json
{
  "Contact": [
    {
      "Id": "410006e1-ca4e-4502-a9ec-e54d922d2c00",
      "Name": "Supervisor",
      "Reason": "the platform runs on this record",
      "Keep": true,
      "KeepLinkedData": true,
      "RepointTarget": false
    }
  ]
}
```

| Field | What to do with it |
|---|---|
| `Keep` | `false` drops the record from the list: only records with `true` are read back. |
| `KeepLinkedData` | `false` keeps the record itself but lets the data hanging off it go — the *keep, drop its data* decision in the Desktop. |
| `RepointTarget` | `true` makes this the record that references to deleted rows of this table are moved to. One per table; the first one wins. |
| `Id`, `Name`, `Reason` | Identity and why the resolver held it. `Reason` is yours to read, not to act on. |

### tables.json — what happens to each table

A flat array, one entry per table that holds rows, heaviest first:

```json
[
  {
    "Table": "SysAuditLog",
    "Class": "Log",
    "ClassOverride": "",
    "Rule": "log-by-name",
    "Rows": 4821993,
    "SizeMb": 2714.6,
    "PlannedAction": "emptied whole",
    "Action": "auto",
    "DateCondition": "",
    "Date": "",
    "MaxRows": 0,
    "OlderBuildsIgnoreTheCondition": ""
  }
]
```

| Field | What to do with it |
|---|---|
| `Action` | The decision. `auto`, `keep`, `empty` or `clean`. |
| `ClassOverride` | Reclassify the table: `Platform`, `Config`, `Business`, `Log`, `State` or `Unknown`. Leave empty to accept `Class`. |
| `DateCondition` | `Before`, `After`, `OnDay`, or `Unrestricted` to exempt this table from the condition set for every table. Needs `Date` next to it. |
| `Date` | `yyyy-MM-dd`. |
| `MaxRows` | A cap for this table; `0` is no cap. |
| `Table`, `Class`, `Rule`, `Rows`, `SizeMb`, `PlannedAction` | Written for you to read. `Rule` is the short name of the rule that classified the table (`log-by-name`, `lookup`, `entity-default`, `state-seed`, …). `PlannedAction` says *emptied whole*, *rows linked to deleted records*, *not touched*, or begins with **AWAITING YOUR DECISION** where the plan will not decide for you. |

The file is read strictly, because a cleanup must not run with a decision it does not understand:

- A word that is not one of the listed values is refused, and the message lists the ones that are accepted.
- A table listed more than once with different decisions is refused.
- A date condition with no readable date, or a negative row cap, is refused.

## What the tool keeps in the database

The cleanup stores its own state in tables prefixed `_ch_`:

| Table | Holds |
|---|---|
| `_ch_cleanup_run`, `_ch_cleanup_step` | The journal of runs and of their steps |
| `_ch_cleanup_run_log`, `_ch_cleanup_log` | The output of a run |
| `_ch_cleanup_decision`, `_ch_cleanup_keep`, `_ch_cleanup_keep_target`, `_ch_cleanup_root`, `_ch_cleanup_option` | The decisions: tables, records, repoint targets, roots and switches |
| `_ch_cleanup_profile` | Settings profiles stored in the database |
| `_ch_cleanup_schema_change` | Schema changes the run borrowed, and how to revert them |
| `_ch_del_*`, `_ch_keep_*`, `_ch_pnd_*`, `_ch_frn_*`, `_ch_kfr_*`, `_ch_kpn_*`, `_ch_rgc_*` | The working sets a run materializes |

They are left behind on purpose: they record what was done and they stop a second run from starting on top of a half-finished one. Two ways to get rid of them: `--remove-journal` on a CLI run, or **Manage ▾ → Remove the cleanup tables…** in the Desktop.

## Troubleshooting

**The Cleanup tab is not there.** The site is not on MS SQL Server, or no site is selected.

**"this site runs on PostgreSQL, and the cleanup is written for MS SQL Server only".** As it says. The same message appears when the `db` connection string carries PostgreSQL keys even if the detected type says otherwise.

**Run cleanup is greyed out.** It needs all of: *I understand the risk* ticked, the plan built and matching the decisions on screen, the plan holding at least one step, no decisions left unsaved, no live run elsewhere on this database, and no problem in the date condition or row cap (a condition chosen with no date picked, or a cap that is not a whole number above zero).

**Build plan refuses: no account is kept.** Add at least one account to *Records to keep*. References of surviving rows to deleted accounts are moved to it.

**"The site is still running".** The site, its pool or its service did not reach the stopped state. The output of the Deployment tab says which one refused. Stop it by hand and try again.

**A run is open and nobody is executing it.** The application died mid-run. Either carry on from where it stopped — **Load plan** in the Desktop, `--resume` in the CLI — or give up on it: **Cancel cleanup**, or `cleanup-run --cancel-open-run`. A run reports itself alive while it works: one that has not done so for 180 seconds no longer counts as live, so another run can take it over or cancel it. One that reported itself alive more recently than that is refused — starting a second one would run the same steps twice.

**A kept record was deleted anyway.** Look at the **Keep risk** column. A row with a mandatory reference to a record that is going, where the parent has no replacement, cannot be kept: there is no value to put in the column. Either keep the parent too, or accept the loss.
