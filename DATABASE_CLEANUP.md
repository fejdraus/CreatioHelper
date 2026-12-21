# Database Cleanup

Strip a copy of a production Creatio database down to the rows you still need — for a demo stand, a developer machine, or a support reproduction that has to carry real data without carrying all of it.

The cleanup is available in the Desktop application (**Cleanup** tab) and in the CLI (four `cleanup-*` commands). Its current executor supports **MS SQL Server 2016 (13.x) and later**. Other engines and unknown/older versions are refused before execution. The [tool catalog and selection rules](DATABASE_CLEANUP_TOOLS.md) describe the supported methods and their restrictions.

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
- **The keep list.** Records that must survive even though the closure would take them. A reference from a surviving row to a deleted record is not emptied: it is **repointed** to a record you mark as the target. The platform's own Supervisor user and contact are the built-in targets for `SysAdminUnit` and `Contact`; they need no mark, and a record you mark yourself takes their place. For `Account` and every other table you choose one. The target you choose is used for every reference that has to move, the references of rows held by a condition or by a kept record included.
- **Orphans.** Rows that already pointed at nothing before this cleanup started. Collecting them is optional (`--keep-orphans` in the CLI leaves them). A table marked `keep` and the records on the keep list are not touched by it, neither the rows nor their references. Of `SysAdminUnit` only users are collected, never roles or organisational units.
- **Row conditions.** A date condition on `CreatedOn` and a cap on how many rows a step may delete, set on a single table. There is no condition for all tables at once.

The result is a **plan**: an ordered list of steps, each with a table, an action and the reason it is there. How a table is emptied is chosen only when the run reaches it, by the share of rows that stay, and the report of the run names the way that was taken. The plan is written into the database it was built from, so the decisions survive a restart and can be loaded again.

A **run** executes that plan. It takes an exclusive application lock on the database (`sp_getapplock`, resource `CreatioHelper.Cleanup`), writes every step into a journal as it goes, and checks a set of invariants at the end. If the process dies, the run stays open in the journal: another run cannot start until it is resumed or cancelled.

A plan is bound to the database it was built from and refuses to run anywhere else — two databases restored from the same backup carry the same schema, so a schema fingerprint could not tell them apart. The fingerprint is used for a different question: whether the schema changed under a plan that was built earlier.

## Before you start

- **MS SQL Server.** A site on PostgreSQL is refused with a message, and so is a site whose `db` connection string carries `Port`, `Host`, `Username`, `SSL Mode` or `Pooling Mode` — those read as a PostgreSQL string. In the Desktop the **Cleanup** tab is not shown at all for a site that is not MS SQL.
- **A copy, or a backup.** See the warning above.
- **The SIMPLE recovery model.** A real run, and the steps after the cleanup on their own, are refused when the database is in `FULL` or `BULK_LOGGED` recovery or its recovery model cannot be read: the log would keep every deleted row until a log backup, and a shrink could not give that space back. Switch the copy to `SIMPLE` first (`ALTER DATABASE … SET RECOVERY SIMPLE`). A dry run is still allowed. A run that stopped halfway is not carried on in that state either: it is closed as `log-not-simple` and the schema changes it made are put back, so a new run has to be planned once the database is in `SIMPLE`.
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

While the search box is empty, the list shows only sections that hold rows. A search looks through every section, empty ones too.

**Options…** opens the cleanup options. The first group applies whatever the chosen sections are:

- **empty journals** — empty every table classified as a journal.
- **empty process state** — empty every table holding the state of process instances.
- **collect orphans** — repair references that were already broken before this cleanup: delete rows whose parent is gone, clear dangling references, and move the author of orphaned rows to the chosen target.

The rows that point at nothing are always counted before and after the run, for invariant I3; there is no switch for it any more.

The other two groups are the [steps after the cleanup](#steps-after-the-cleanup).

### 2. Records to keep

**Pick records to keep…** opens one tab per section whose data the plan deletes: search it, tick the records that must survive, and add them all at once.

| Column | Meaning |
|---|---|
| **Object**, **Record** | The table and the name of the record. |
| **Held by** | Why it is on the list — the resolver's reason, or *listed in the keep file*. |
| **Repoint target** | References of surviving rows to deleted records of this table are moved to this record. |
| **Decision** | *keep with its data* or *keep, drop its data* — keep the record itself but let what hangs off it go. |

Access rights on a deleted record are deleted with it, also when they were given to a user on this list, when the row of rights is itself on the list, when a condition holds it, or when the whole table of rights is marked to keep. Rights on records that stay are not touched.

**Release all** releases every record on the list, whatever the search shows, except the ones the cleanup depends on: records the platform runs on, records a system setting or a configuration table names, the repoint targets, and the last account.

**At least one account must be kept** before the plan can be built: references of surviving rows to deleted accounts are moved to it instead of being emptied.

### 3. Log tables

What the tool reads as a journal, by the rule shown in the **Rule** column, with rows and size. Tick **Keep** to leave a table alone. **Pick tables that hold journals…** adds the journals the rule missed — they are emptied with the rest when journals are emptied. A table you added yourself can be dropped from the list again.

### 4. Advanced

Every table with rows, its class, the rule that classified it, what the plan will do to it, and the per-table decisions.

Above the list: a search.

Per table, in the list:

| Column | Meaning |
|---|---|
| **Decision** | `auto` (what the plan decided), `keep` (leave it alone), `empty` (empty it whole), `clean`. |
| **Date condition** | *no date condition*, *created before*, *created after*, *created on*. Deletes only the rows the condition selects, by their `CreatedOn` value. A table without a `CreatedOn` column is not reached by it. |
| **Date** | *Before*: rows created before this day. *After*: rows created from the next day on. *On*: rows created during this day. |
| **Max rows** | Delete at most this many rows of this table, oldest first: rows of a table the plan empties whole, and rows that go because their record stays without its data (*keep, drop its data*). Rows that belong to a deleted record always go with it and are not counted, on a table the plan empties whole too. |
| **Keep newest** | Keep this many newest rows of this table by their `CreatedOn` value and delete the rest. Rows with no `CreatedOn` value stay on top of this number. |
| **Linked data** | *keep with its data* or *keep, drop its data*, the same two choices a kept record has: what happens to the data that belongs to the rows the date condition or **Keep newest** leaves in place. Open only while one of the two is set. *keep, drop its data* deletes everything that belongs to such a row unless a condition of the child table leaves it: **Keep newest** and the date say what stays, **Max rows** how much goes. A record on the keep list follows its own decision. |

*keep with its data* reaches everything below the row or the record, however deep: also in a table marked `empty`, through a table marked `keep`, and when the table of the record itself loses nothing. A condition on a table that loses nothing therefore still protects the data below the rows it holds. An entry of a lookup is data of a record only when the table of that record is a root.

**What is marked stays, always**: a record on the keep list, a row held by a date condition or **Keep newest**, every row of a table marked `keep`, and the data kept with any of them. A reference from such a row to a deleted record is moved to the target of that table, or emptied where there is none and the column allows it. Where the column cannot be empty and there is no target, or where a trigger of the database does not let the column be changed, the record it names stays too, without its data, and so does the record that one must name. The plan warns about every such reference and the dry run says how many records stay for it. The one exception is access rights on a deleted record: they always go.

An earlier version had a condition for every table. If the stored settings still hold one, the Desktop shows a warning when it reads them, does not apply it, and removes it with the next save. The CLI refuses to plan or run until it is gone. A run that was started with it carries on with it.

### 5. Running it

Tick **I understand the risk**, then **Run cleanup**.

**The Desktop always performs a real run.** There is no dry run in the application: the checkbox is the only gate, and what follows deletes rows. If you want to see what a plan would do without touching the data, use the CLI: `cleanup-run` without `--execute` decides which rows stay, reports for every table how many stay and how many would go, and writes nothing to business tables.

While a run is going, a panel above the tabs shows **State**, **Steps**, **Rows deleted**, **Elapsed** and the step executing right now.

Three output tabs record what happened, and each can mirror itself to a file next to the application:

| Tab | File |
|---|---|
| **Warnings** | `cleanup-warnings.txt` |
| **Execution log** | `cleanup-log.txt` |
| **Run report** | `cleanup-report.txt` |

### Steps after the cleanup

A cleanup frees space inside the files but does not give it back to the disk, and it leaves indexes fragmented. The **After the cleanup** group in **Options…** chooses what the tool does once the run has finished:

| Choice | What runs |
|---|---|
| **nothing** | Nothing. The default. |
| **rebuild indexes** | Rebuilds every index of at least 1,000 pages that is at least 10 % fragmented, smallest first, then updates the statistics. Waits at most 60 seconds for a lock on a table; an index it cannot rebuild is reported and the rest go on. |
| **shrink, then rebuild indexes** | Shrinks the data and log files, then rebuilds the indexes the shrink fragmented. Every index ends whole, but the rebuild takes part of the freed space back. |
| **shrink, rebuild indexes, shrink again** | The same, then one more shrink to give back the space the rebuild used. The smallest files, but the last shrink moves pages from the end of the file to its start and fragments some indexes again, and they stay that way. |

On a 38 GB test copy, after the same cleanup, the data file ended at 38.5 GB with *rebuild indexes* (nothing shrunk, no fragmented index left), at 27.5 GB with *shrink, then rebuild indexes* (no fragmented index left), and at 25.1 GB with *shrink, rebuild indexes, shrink again* (32 indexes of 476 MB fragmented again). Choose the second for a database that will be worked on, the third for one that has to be as small as possible.

The steps run only after a real run that finished with every invariant passed: not after a dry run, a refused run, a stopped run or a failed one. When a shrink is chosen, the run first removes its journal, the `_ch_cleanup_*` tables, so that their space is given back too, as `--remove-journal` does; the run can then no longer be inspected or loaded from the database. If the journal has to stay because schema changes still wait to be put back, the steps do not run and the report says so. A step that fails is reported and the next one runs; the cleanup itself keeps its status. The report gives the time of each step and the size of every file before and after.

**Service Broker.** Its conversation tables are not freed by a shrink. With a shrink chosen, the **Service Broker** group decides what happens to them first, and shows how large they are and how many conversations there are in each state:

| Choice | What runs |
|---|---|
| **leave as is, warn about its size** | Nothing; the report warns when the conversation tables hold any space. |
| **close dead conversations** | Ends every closed, disconnected or failed conversation one by one. Live conversations stay. On millions of conversations this may take a very long time. |
| **reset it (NEW_BROKER)** | Removes every conversation at once, live ones too, and rolls back open transactions of other connections to this database. A system that exchanges messages with it, such as a listener of table changes, loses the messages it has not read yet and has to start new conversations. Service Broker stays enabled or disabled as it was. |

**Run after-cleanup steps now**, in the same window, runs the chosen steps on the database without a cleanup — for example after they failed or were stopped. **Stop after-cleanup steps** on the toolbar stops them; the steps left undone are listed. While they run, the progress bar shows the share of all the chosen steps done: a shrink moves it by the percentage SQL Server reports for `DBCC SHRINKFILE`, read every 3 seconds; a rebuild moves it after each index by its size, so one large index holds the bar still until it is done. When they end, **Run report** lists how long each step took, the indexes rebuilt and every file's size before and after. These steps do not stop the site: stop it yourself first, a running site holds locks the rebuild has to wait for.

### Settings profiles

A profile holds what you filled in by hand: the sections to delete, the cleanup options, the declared journals, and the decisions on tables and records. **Manage ▾** saves a profile, deletes it, exports it to a file you can carry to another computer, or imports one. **Apply** replaces the settings on screen with a profile's and builds the plan again.

**Remove the cleanup tables…**, in the same menu, drops every table this tool keeps in the database. The data of Creatio is not touched.

## CLI walkthrough

Three commands for the cleanup, and nothing is deleted until the last of them — and even then only with `--execute`. A fourth runs the steps after the cleanup on their own.

| Command | What it does |
|---|---|
| `cleanup-introspect` | Reads the schema: tables, references, triggers, identifier anomalies. Only reads, and leaves the site alone. |
| `cleanup-plan` | Builds the plan and the two decision files. Changes nothing in the database. |
| `cleanup-run` | Runs the plan. A dry run unless `--execute` is given. |
| `cleanup-maintain` | Runs only the [steps after the cleanup](#steps-after-the-cleanup), without a cleanup. Needs `--after-run`, or a choice stored with the settings. |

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
| `--execute` | Actually delete. Without it the run is a dry run that only lists the rows that stay and counts the rest |
| `--remove-journal` | Delete the journal tables when the run finishes, leaving no trace of the cleanup in the database. Without it the journal stays: it blocks a second concurrent run and records what was done |
| `--keep-logs` | Do not empty log tables: only rows linked to the deleted records go |
| `--keep-orphans` | Do not collect rows that already pointed at nothing before this run |
| `--keep-state` | Do not empty process state tables |
| `--resume` | Continue the run left open by an interrupted process: steps already finished are skipped |
| `--cancel-open-run` | Close a run left open by an interrupted process, so a new run can start. Works on its own, without `--execute` |
| `--after-run <choice>` | What runs after a finished run: `nothing`, `rebuild-indexes`, `shrink-then-rebuild`, `shrink-rebuild-shrink`. Also taken by `cleanup-maintain` |
| `--broker <choice>` | With a shrink only: `leave`, `close-dead-conversations`, `reset`. Also taken by `cleanup-maintain` |

`cleanup-plan` and `cleanup-run` stop the IIS site and its application pool before they start and leave them stopped when they finish. `cleanup-maintain` does not stop the site: stop it yourself first.

A real run and `cleanup-maintain` exit with an error when the database is not in the `SIMPLE` recovery model.

### The three-step conversation

```bash
# 1. Look first: what tables, references and triggers are there, and where the identifiers are odd
creatio-helper-cli cleanup-introspect --site C:\Site --out schema.json

# 2. Build the plan and the two decision files — this changes nothing in the database
creatio-helper-cli cleanup-plan --site C:\Site --keep-out keep.json --tables-out tables.json

#    Now edit the two files by hand:
#      keep.json   — set Keep to false for a record the resolver wanted to save but you do not need
#      tables.json — set Action to keep or empty where the plan asks for a decision

# 3. Dry run: lists the rows that stay and counts the ones that would go, writes nothing to business tables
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

# Give the freed space back to the disk and leave every index whole
creatio-helper-cli cleanup-run --site C:\Site --execute --after-run shrink-then-rebuild

# The steps after the cleanup failed or were stopped: run them again on their own
creatio-helper-cli cleanup-maintain --site C:\Site --after-run shrink-then-rebuild --broker leave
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
    "KeepNewest": 0,
    "KeepLinkedData": true,
    "OlderBuildsIgnoreTheCondition": ""
  }
]
```

| Field | What to do with it |
|---|---|
| `Action` | The decision. `auto`, `keep`, `empty` or `clean`. |
| `ClassOverride` | Reclassify the table: `Platform`, `Config`, `Business`, `Log`, `State` or `Unknown`. Leave empty to accept `Class`. |
| `DateCondition` | `Before`, `After` or `OnDay`. Needs `Date` next to it. `Unrestricted`, written by earlier versions, is read as no condition. |
| `Date` | `yyyy-MM-dd`. |
| `MaxRows` | A cap for this table; `0` is no cap. |
| `KeepNewest` | How many newest rows of this table stay; `0` sets no such condition. |
| `KeepLinkedData` | `false` lets the data go that belongs to the rows `DateCondition` or `KeepNewest` leaves in place. A file without it keeps that data. |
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
| `_ch_cleanup_schema_change` | Keys, indexes and triggers the run changed for its own time, and the scripts that put them back |
| `_ch_cleanup_materialized` | What the run decided to keep in each table and how many of those rows it had to delete to resolve a conflict, so a stopped run carries on without deciding again |
| `_ch_stay_*` | The identifiers of the rows that stay, one table for each table that loses only some of its rows. The rows that go are never listed |
| `_ch_keep_*`, `_ch_kfr_*`, `_ch_kpn_*` | The rows held by the keep list and by the row condition. They exist while the run decides what stays; a list that a table without an `Id`, or with rows whose `Id` is empty, is judged by stays until the run ends |
| `_ch_srv_*` | A copy of the rows that stay while their table is emptied. It exists only inside one transaction |

The `_ch_stay_*` tables go when a run finishes and every check passes. They stay after a dry run and after a failed run so they can be looked at, and the next run replaces them.

A run decides which rows go before the first delete and records a provisional tool choice. Before each table, it checks the current counts and restrictions again. It empties the tables one by one, children before parents: in one operation when nothing stays, by carrying the rows that stay out and back when up to half of them stay, and in batches otherwise or when a delete trigger has to see the rows. Foreign keys that stand in the way are dropped and put back when the last table is done. If rows that stay still point at rows that go, those are deleted first with the keys on, so a key that cascades, empties the link or refuses the delete still does so.

Rows that are put back keep their values, the numbers of an identity column included, and the next number is the one that would have come after an ordinary delete. Tables with `rowversion` or generated values that cannot be restored exactly use DELETE when survivors must be preserved.

A table whose rows point at each other through a mandatory or protected column is emptied from the last row of each chain up when a row that stays hangs on one that goes: the rows above it stay too. Rows that go and point at themselves or at each other are freed by changing that column, or deleted in one statement where a trigger protects it.

If rows that should have gone are left in some table, because a trigger keeps them or the server refuses the delete, the run goes through all the other tables, ends as failed, and the report lists those tables with the number of rows left.

Batches prefer an enabled unfiltered clustered index whose first key is `Id`. Each batch advances from the previous range; otherwise DELETE TOP starts from the beginning. A nonclustered Id index is a fallback only after a trigger refuses to delete rows. A single batch avoids the extra range-discovery query. Required DELETE triggers remain enabled. INSERT triggers are suspended transactionally while survivors are restored; the UPDATE trigger setting applies during reference changes, except for INSTEAD OF and validation triggers containing RAISERROR or THROW.

The ordered tool catalog checks every restriction and selects the first eligible method: TRUNCATE, survivor copy with TRUNCATE, DELETE by Id ranges, then DELETE TOP. After survivor preparation the journal contains a provisional choice for each table, using the plan's total-row estimate. Before execution it is rechecked with exact counts and live metadata. Strategy and rejection reasons are stored immediately in `_ch_cleanup_step` and `_ch_cleanup_run_log`; batch progress preserves the message. A server refusal is logged before falling back. Unsupported SQL syntax/functions stop the step instead of silently starting a slow delete.

The `_ch_cleanup_*` tables are left behind on purpose: they record what was done and they stop a second run from starting on top of a half-finished one. Two ways to get rid of them: `--remove-journal` on a CLI run, or **Manage ▾ → Remove the cleanup tables…** in the Desktop.

## Troubleshooting

**The Cleanup tab is not there.** The site is not on MS SQL Server, or no site is selected.

**"this site runs on PostgreSQL, and the cleanup is written for MS SQL Server only".** As it says. The same message appears when the `db` connection string carries PostgreSQL keys even if the detected type says otherwise.

**Run cleanup is greyed out.** It needs all of: *I understand the risk* ticked, the plan built and matching the decisions on screen, the plan holding at least one step, no decisions left unsaved, no live run elsewhere on this database, and no problem in the date condition or row cap (a condition chosen with no date picked, or a cap that is not a whole number above zero).

**Build plan refuses: no account is kept.** Add at least one account to *Records to keep*. References of surviving rows to deleted accounts are moved to it.

**"The site is still running".** The site, its pool or its service did not reach the stopped state. The output of the Deployment tab says which one refused. Stop it by hand and try again.

**A run is open and nobody is executing it.** The application died mid-run. Either carry on from where it stopped — **Load plan** in the Desktop, `--resume` in the CLI — or give up on it: **Cancel cleanup**, or `cleanup-run --cancel-open-run`. A run reports itself alive while it works: one that has not done so for 180 seconds no longer counts as live, so another run can take it over or cancel it. One that reported itself alive more recently than that is refused — starting a second one would run the same steps twice.

**More records stay than were marked.** A kept row must point at them: the column cannot be empty and no record of that table is marked as the target, or a trigger does not let the column be changed. The warnings of the plan name the tables, the dry run the numbers. In the first case mark a kept record of that table as the target, and the references are moved to it instead.
