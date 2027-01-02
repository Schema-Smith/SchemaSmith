# Rollback and Recovery

What if rolling back a database change was as simple as deploying the previous version? With state-based deployments, it's exactly that. Deploy the prior release's schema package, and SchemaQuench computes the delta to bring the database back to that state. No rollback scripts. No pre-planned undo steps. The same tool that deploys forward also deploys backward, on **SQL Server**, **PostgreSQL**, **MySQL**, and **MariaDB** alike.

## What rolls back automatically

When you deploy a prior release's schema package, SchemaQuench automatically reverts all schema objects to match that state -- within the drop settings you have chosen. Two of them decide how much of the list below actually happens: `DropTablesRemovedFromProduct` governs the tables, `DropColumnsRemovedFromProduct` the columns. Both default to `true`, and the reference's production guidance for both leans to `false`, because a drop destroys data and a rollback is exactly the moment you are least sure. With either set to `false`, that part of the rollback is left in place for you to clean up deliberately.

**Table structure:**
- Tables added in the newer release are dropped (`DropTablesRemovedFromProduct`)
- Columns added are dropped (`DropColumnsRemovedFromProduct`); columns removed are re-added
- Column modifications (data type, nullability, defaults) revert
- Indexes, constraints, and foreign keys revert to prior definitions
- Check constraints and computed / generated columns revert
- Platform-specific components revert as well -- SQL Server indexed views, PostgreSQL materialized views and exclude constraints, MySQL full-text indexes

**SQL objects:**
- Stored procedures restore to the prior version
- Functions restore to the prior version
- Views restore to the prior version
- Triggers, DDL triggers, rules restore to the prior version
- All scripted objects in your product definition revert

The key advantage: stored procedures, functions, and views restore automatically because your schema package contains the full definition of every object. SchemaQuench simply reapplies the prior version. No manually maintained rollback scripts required.

## A platform note on transactional DDL

SchemaSmith's rollback semantics are the same across platforms, but the individual DDL statements behave differently inside transactions:

- **PostgreSQL** supports fully transactional DDL. Many migration patterns can be wrapped in `BEGIN` / `COMMIT`, and a failed statement rolls back the whole batch.
- **SQL Server** supports transactional DDL for most statements, but some (like `ALTER DATABASE`) cannot participate in user transactions.
- **MySQL and MariaDB** do **not** support transactional DDL. Each DDL statement is implicitly committed. A failed multi-statement deployment on MySQL or MariaDB cannot be rolled back by the engine itself -- recovery means re-quenching the prior package.

> **Warning:** Regardless of platform, rolling back with SchemaSmith means deploying the prior package. On MySQL and MariaDB especially, test rollbacks carefully because the engine won't unwind a half-applied deployment for you.

## When a deploy fails part-way

A deployment can stop in the middle -- a migration script trips on unexpected data, a connection drops, a constraint refuses the rows it finds. What SchemaQuench itself does at that point is simple, and worth knowing before it happens:

- **No single transaction.** SchemaQuench does not hold a deployment-wide transaction. Each step -- a table quench, an index pass, a script -- commits as it completes, and the step that failed is the first thing that is not in the database. How much of the *failing* step itself landed depends on the engine; see [Transactions and Atomicity](../reference/schemaquench.md#transactions-and-atomicity).
- **Other targets continue.** The rest of that database's deploy stops. With `ContinueOnDatabaseFailure` at its default of `true`, the other databases in the template keep deploying and the run exits `2` when they are done. `SchemaQuench - Failures.log` names every scope that failed, with its error and the lines leading up to it, so you are not grepping an interleaved log. The product's `After` scripts and version stamp are skipped, so the next run is not told this version is deployed.
- **Recovery is a re-run.** Fix the cause and run the same package again. SchemaQuench computes the delta from where the database actually is, so everything that already landed is a no-op and the deploy converges -- there is nothing to undo first. On a long deployment, `--ResumeQuench` skips the steps and scripts the failed run already recorded instead of re-checking them.

The target keeps its own account of the run: its [deployment record](../reference/schemaquench.md#deployment-record) has a row for each template deployed to it, `Failed` with a finish time where the deploy stopped, or still `Started` if the run died before it could say. The row's `RunId` finds that run's `Summary.json`.

Read the failure with [My deployment failed](12-troubleshooting.md#my-deployment-failed), resume with [Resuming a failed deployment](09-power-workflows.md#resuming-a-failed-deployment), and set the failure routing with [ContinueOnDatabaseFailure](../reference/schemaquench.md#continueondatabasefailure).

## Waiting on locks

A deploy changes tables that other sessions are using, and unless you say otherwise it waits for them for as long as the engine allows. Three settings under `Target` put a bound on that, so a deploy into a busy database either gets its lock promptly or steps aside and tells you.

| Setting | Default | What it bounds |
|---|---|---|
| `Target:LockTimeoutSeconds` | not set (the engine's own wait) | How long one statement waits for a lock another session holds. 1 to 86400. |
| `Target:ContentionRetryAttempts` | `20` | How many times a statement that timed out on a lock, or lost a deadlock, is run. 1 to 100; `1` means no retry. |
| `Target:CommandTimeoutSeconds` | `0` (no limit) | How long any one command the deploy sends may run before the client stops it, SchemaSmith's own steps included. Leave room for the slowest of them on a busy server. On MySQL and MariaDB, see [how a script is stopped](../reference/configuration.md#timeouts-and-contention). |

`LockTimeoutSeconds` is set on every connection the deploy opens, so it covers SchemaSmith's own work, your scripts and data delivery alike:

| Engine | What each connection is told |
|---|---|
| SQL Server | `SET LOCK_TIMEOUT <seconds x 1000>` |
| PostgreSQL | `SET lock_timeout = '<seconds>s'` |
| MySQL, MariaDB | `SET SESSION lock_wait_timeout = <seconds>, SESSION innodb_lock_wait_timeout = <seconds>` |

**What is retried.** Only work that is safe to run again: SchemaSmith's table, index, constraint, foreign-key and view steps, and the install of its helpers. The log shows each wait as it happens:

```
Waiting on another session (deadlock or lock timeout); retrying (attempt 2 of 20) after 87 ms
```

Your own scripts are never retried, because running a migration twice is not safe to assume. They stop at the first timeout.

**When it gives up.** The target fails, and the first line says which setting stopped it and where:

```
gave up waiting for a lock after 15 s (Target:LockTimeoutSeconds) in step ModifiedTables, after 20 attempts. Another session holds a lock on the object being changed; re-run with --ResumeQuench when it is free.
```

A command that runs past `CommandTimeoutSeconds` is stopped and not retried -- it would only run as long again -- and the message tells you to raise the setting and resume. Either way the recovery is the one this chapter already describes: nothing needs undoing, and [`--ResumeQuench`](09-power-workflows.md#resuming-a-failed-deployment) picks up at the step that stopped.

Leave `LockTimeoutSeconds` unset and a deploy waits exactly as it always has, so setting it is a choice you make per environment. What each wait costs on each engine, the retry timing, and the SQL Server batch caveat for your own scripts are in [Timeouts and contention](../reference/configuration.md#timeouts-and-contention).

## What needs migration scripts

While schema structure reverts automatically, **data preservation** for destructive operations requires planning. SchemaSmith handles the schema; you handle the data when needed.

| Scenario | What you need |
|---|---|
| **Dropping columns with data** | If a column added in the newer release contains data you want to preserve, write a migration script to copy that data before SchemaQuench drops the column. |
| **Restoring dropped columns** | If the newer release dropped a column, SchemaSmith recreates the structure but the original data is gone. You need a backup or a migration script that preserved the data before the original drop. |
| **Table drops with data** | Tables removed from your product definition are dropped. Use migration scripts to preserve data before rollback. |
| **Data transformations** | Complex data migrations (splitting columns, merging tables) require migration scripts to transform data appropriately during rollback. |

Most rollbacks don't require migration scripts. Data preservation is only needed when rolling back involves data loss -- either from columns added in the newer release, or when restoring data that was dropped. The declarative model handles structure; you handle data when the operation is destructive.

## Data-loss policy

A rollback is the deployment most likely to remove data: the prior package no longer declares the tables and columns the newer release added, so the deploy drops them. `Target:DestructiveChangePolicy` decides, per environment, what a deploy does when a change would remove data.

| Value | What the deploy does |
|---|---|
| `allow` | Makes the change, with an information line in the log. |
| `warn` (default) | Makes the change, logs a warning for each one, and lists each in the deployment summary with its table's row count. The exit code does not change. |
| `fail` | Refuses the step before anything in it is dropped, and fails that database (exit code `2`). |

**What counts.** A table or a column dropped because the package no longer declares it; a column type change that would round or cut the values already there without the engine raising an error; and a column that has to be dropped and added again. A drop the deploy would not make anyway -- `DropTablesRemovedFromProduct` or `DropColumnsRemovedFromProduct` is off, or the table is under `PreventDrop` -- is not destructive and is not refused. The full list is in the [reference](../reference/configuration.md#destructivechangepolicy).

**What a refusal says.** Under `fail`, the log and the failure report name every change the step would have made, with the catalog's estimate of the rows involved:

```
Destructive change refused (DestructiveChangePolicy is fail): column dbo.Orders.LegacyNote dropped (about 1,200 rows). Nothing in this step was dropped or altered; tables and columns already added or renamed stay. Name each one in AcceptDestructive to proceed, restore it to the package, or keep it with DropColumnsRemovedFromProduct or PreventDrop.
```

The steps before the refused one have already run -- new tables and columns, renames, `Before` scripts -- and a re-run converges from there.

**Saying yes to one.** `Target:AcceptDestructive` names the changes you intend, as `schema.table` (every change to that table) or `schema.table.column`, separated by `;` or `,`. On MySQL and MariaDB the schema is the database. Copy each name as the refusal prints it: where the database keeps `Orders` and `orders` apart, so does this list. A named change goes ahead under any policy and is recorded as accepted; anything you did not name is still refused.

```bash
SchemaQuench --Target__DestructiveChangePolicy=fail --Target__AcceptDestructive=dbo.Orders.LegacyNote
```

> **Tip:** Set `AcceptDestructive` for the run that makes the change -- on the command line or in the pipeline -- and never in a settings file that travels with the package. A package goes to every environment, and an acceptance stored with it would carry itself into production.

**Preview it.** `SchemaQuench --WhatIf` under `fail` lists every change it would refuse, changes nothing, and fails. That is the rehearsal a rollback deserves: run it against the prior package and you have the list of drops to write preservation scripts for, or to accept by name.

A mistyped policy value stops the run rather than falling back to the default, so a typo cannot quietly switch the protection off.

## How to roll back a release

1. **Get the prior release's product definition.** Check out the tagged release from source control, or retrieve the schema package artifact from your prior deployment.

2. **Review what will change.** Run SchemaQuench in WhatIf mode to see what the rollback will modify:

   ```bash
   SchemaQuench --WhatIf
   ```

   Read the plan in `SchemaQuench - Summary.md`. Identify any data-destructive operations (column drops, table drops) that need preservation scripts. A rollback is the kind of deployment WhatIf is for: a package going backwards is rarely one the pipeline has rehearsed.

3. **Run data preservation scripts if needed.** If the WhatIf output shows columns or tables being dropped that contain data you need, run your preservation scripts first.

4. **Configure for the target environment.** Ensure your environment variables or settings file point to the correct server and database.

5. **Run SchemaQuench.**

   ```bash
   SchemaQuench
   ```

6. **Verify the deployment.** Review the SchemaQuench progress log to confirm all changes applied successfully.

## Best practices

**Tag releases.** Keep tagged releases of your product definition in source control. This makes it trivial to retrieve any prior version for rollback -- `git checkout v1.4.2` (or your VCS equivalent) and you have everything you need.

**Note data dependencies.** When adding columns or tables that will contain important data, document whether rollback requires data preservation scripts. Include this in your release notes.

**Test rollbacks regularly.** Practice rollback procedures in dev or staging. When you need to roll back production, you'll already know the process works.

**Back up major rollbacks.** For significant rollbacks, take a database backup first. This gives you a safety net if you discover unexpected data dependencies after the rollback completes. Especially important on MySQL and MariaDB, where the engine can't unwind partial DDL on its own.

**Rehearse the rollback.** A rollback is a deployment the pipeline has usually not run before, against data that has moved on since the prior release -- the case WhatIf exists for. Run it, read the drops it lists, and run the preservation scripts those drops call for before the real run.

**Choose your auto-drop posture.** `DropTablesRemovedFromProduct` defaults to `true`, so rolling back to a prior package removes the tables the newer release added -- clean convergence, but an outright drop destroys their data. Two safe postures fit a rollback-friendly deployment: (1) set `DropTablesRemovedFromProduct: false` so the rollback leaves those tables in place until you're sure it's permanent, then clean them up explicitly -- the conservative default when you have no other safety net; or (2) keep auto-drops on but install the `SchemaSmith.CustomTableDrop` / `SchemaSmith.CustomTableRestore` recyclebin hooks that move a removed table to a recoverable holding area instead of destroying it, so the rollback converges *and* the data is recoverable. Either way, **a dropped column is never caught by these mechanisms** -- `DropColumnsRemovedFromProduct: false` keeps the column, or preserve its data yourself before a rollback that drops it. See [SchemaQuench -- DropTablesRemovedFromProduct](../reference/configuration.md#droptablesremovedfromproduct), [DropColumnsRemovedFromProduct](../reference/configuration.md#dropcolumnsremovedfromproduct) and [Recyclebin -- Soft-Drop and Restore Hooks](../reference/recyclebin.md).

> **Tip:** When one specific table must never be dropped -- not on a rollback, not when the package is trimmed -- set `PreventDrop: true` on it. The protection is *sticky*: SchemaSmith persists it in the database, so the table is skipped even after you remove it from the package entirely. See [SchemaQuench -- PreventDrop](../reference/configuration.md#preventdrop).

---

Rollback is the safety net that makes forward progress possible. Know you can go back, move forward with confidence. Now let's look at the power features that make SchemaSmith scale -- tokens, multi-database products, reference data, and execution slots. [Power Workflows](09-power-workflows.md)
