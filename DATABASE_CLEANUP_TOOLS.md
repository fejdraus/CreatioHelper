# Cleanup tools and selection rules

`CleanupToolCatalog` in Domain defines the available tools, their priority, and
eligibility rules. The executor must obtain a decision before deleting rows or
temporarily changing the schema. Each new tool needs an explicit rule and tests.

## Supported engines

| Engine | Section cleanup |
| --- | --- |
| Microsoft SQL Server 2016 (13.x) and later | Implemented; version comes from the execution connection |
| Older SQL Server or an unknown version | Refused before journal or schema changes |
| PostgreSQL, Oracle, other engines | No executor registered for this cleanup |

This scope applies to section cleanup, independently of other application
features. The executor uses DROP IF EXISTS and temporal metadata, requiring SQL
Server 2016. Graph metadata is available from 2017 (14.x), ledger metadata from
2022 (16.x). Queries omit catalog columns absent on the detected version.
Writable column names are read in column order and joined in the application;
survivor copying does not depend on STRING_AGG or SQL Server 2017.

## Selection order

Every candidate is checked against all its restrictions. The first eligible
candidate wins. Rejection reasons are retained. Priority and survivor share are
cost heuristics, not a guarantee of optimal time on every storage system.

| Priority | Tool | Conditions | Cost |
| --- | --- | --- | --- |
| 1 | TRUNCATE | All rows go; SELECT/ALTER permissions; no required DELETE trigger, indexed view, replication, CDC, temporal history, memory-optimized/graph/ledger storage, protected hierarchy, or incoming FK that cannot be handled and restored | Page deallocation instead of row deletion |
| 2 | Copy survivors, TRUNCATE, restore survivors | TRUNCATE restrictions; at most half the rows stay; INSERT and copy-table creation permissions; no rowversion/generated values that cannot be restored exactly; INSERT triggers are suspended transactionally during restoration | Copies only survivors in one transaction; requires copy and log space |
| 3 | DELETE by Id ranges | SELECT/DELETE; multiple batches; an enabled unfiltered clustered index starts with Id; another Id index is used only after a trigger refuses rows; required triggers and FK actions remain effective | Advances through the index instead of restarting each batch |
| 4 | DELETE TOP | SELECT/DELETE; faster candidates are unavailable, or one batch is enough | Row deletion with a commit after each batch |

No rows to delete means the step is skipped. Tool selection does not expand the
row set decided by the plan. For example, order lines without an order do not
become deletable merely because TRUNCATE would be faster.

## Triggers, keys, and supporting operations

- A DELETE trigger that must process the deleted rows blocks TRUNCATE and
  survivor copying. INSTEAD OF DELETE triggers are not suspended.
- Suspending a trigger requires a matching CleanupTriggerDecision with
  MayBeDisabled. No decision means no permission. A trigger named by a plan step
  is not automatically eligible for suspension.
- A delete-only trigger may be suspended when every statement is covered by a
  deletion step with the same target table, link column and parent table, or
  the corresponding reverse collection step. Additional row filters prevent
  approval. DELETE aliases are resolved through FROM/JOIN in the same statement.
  Unresolved syntax, INSERT, UPDATE, EXEC, validation, and other additional
  effects block suspension. Coverage is checked after plan filters are applied
  and again before execution. All approved DELETE triggers use the persistent
  hold journal and are restored after completion, cancellation or recovery.
- INSERT triggers, including INSTEAD OF INSERT, are suspended only while copied
  survivors are restored. Disabling, restoring rows, and enabling the triggers
  share one transaction; an error rolls back all three operations.
- SuspendUpdateTriggersOnRepoint suspends enabled AFTER UPDATE triggers during
  reference changes. INSTEAD OF triggers and bodies containing RAISERROR or THROW
  remain enabled. Suspension and restoration share the reference transaction.
- When surviving children reference going parents, preliminary DELETE lets the
  foreign keys apply their actions. This phase is recorded explicitly. Counts
  and tool choice are then evaluated again.
- A fast tool can temporarily drop external incoming FKs only with ALTER
  permission on their child tables. Restore scripts and original trust states
  are recorded first. Without permission, DELETE is selected; its branch also
  leaves those keys in place.
- Protected hierarchies are processed from leaves. Parents of surviving nodes
  stay. Cycle handling respects trigger restrictions. Many cascades reduce the
  batch size.
- Temporarily suspending numerous FKs requires plan steps covering their links.
  Uncovered links remain enforced.
- Rebuilding disabled indexes or indexes with an unsatisfiable filter requires
  the corresponding settings. Only indexes used by remaining steps are
  considered, and restore scripts are recorded before changes.
- Reference clearing and repointing use UPDATE. Unused blob data is processed in
  batches. These operations do not replace table deletion.

Partition switching and partition truncation are not implemented. They require
proof that the plan removes an entire partition and preserves all other rows;
the current executor does not infer this from the survivor share.

## Decisions and diagnostics

After survivor preparation, before step execution, the journal records a
provisional Strategy and Message for each relevant table. Survivor counts are
measured; total rows come from the plan's estimate. Preflight does not add a full
scan of every large table.

Before a table is processed, exact row counts and current metadata determine the
choice again. The selected tool and rejection reasons are immediately saved to
_ch_cleanup_step and _ch_cleanup_run_log. Batch progress preserves the message.
Strategy records the actual tool after completion.

Free space, locks, permissions changed by another session, and other server
conditions can still cause a refusal after selection. The fast transaction is
rolled back; the refusal is logged immediately before an eligible DELETE is
selected. Free space is not guaranteed in advance: the executor has no reliable
forecast of file and transaction-log growth.

Unsupported SQL functions, syntax errors, and missing columns or objects stop
the step with diagnostics instead of silently starting a slow DELETE.

References:
[TRUNCATE](https://learn.microsoft.com/en-us/sql/t-sql/statements/truncate-table-transact-sql),
[STRING_AGG](https://learn.microsoft.com/en-us/sql/t-sql/functions/string-agg-transact-sql).
