# Course 6, Module 9 — When another session holds the lock (lab)

Goal: deploy into a database where another session is holding a lock, and set how long SchemaQuench waits, how many
times it tries again, and how long one command may run. You'll watch a deploy ride out a lock, a script and a data
delivery stop cleanly and resume, a runaway command get cut off, and a bad setting refused before anything connects.

The package, `Locks`, is three tables in their own database, `locks_m9`: `Orders` (three seeded rows), `PriceLog`, and
`OrderStatus`, a lookup table filled by data delivery. `quench.settings.json` creates the database if it's missing
(`TemplateTargets` with `CreateIfMissing`), so this lab needs no setup script. Two more settings files differ from it
by one line each:

- `quench.settings.wait.json` adds `"LockTimeoutSeconds": 2`.
- `quench.settings.commandtimeout.json` adds `"CommandTimeoutSeconds": 60`.

`hold-lock.sh` plays the other session. It opens a connection of its own, takes a lock in `locks_m9` and keeps it for
as many seconds as you say, the way a long report or a forgotten open transaction would. It returns as soon as the
lock is taken, so you can deploy straight after it.

Each engine folder (`sqlserver/`, `postgres/`, `mysql/`, `mariadb/`) ships the `Package/`, the three settings files and
`extras/`, the pieces you'll add as you go.

## Before you start

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- The CLI is on your PATH. This lab needs **2026.12.0 or later** (`schemaquench --version`); the three settings
  arrived in that release.
- A bash shell.

## Step 1: Deploy the baseline

Start from an empty target:

```bash
# from course6-module-09
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS locks_m9"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS locks_m9 WITH (FORCE)"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS locks_m9"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS locks_m9"
```

```bash
# from course6-module-09/<engine>
schemaquench --ConfigFile:quench.settings.json
```

Exit code `0`. Three tables, three orders, two order statuses.

By default nothing bounds a lock wait. SQL Server and PostgreSQL wait for a lock forever, and MySQL and MariaDB wait
up to a year for the lock DDL takes. On PostgreSQL a waiting `ALTER TABLE` is worse than slow: every new query on that
table queues behind it. The rest of this lab sets a bound.

## Step 2: Ride out a lock

Add an index on `Orders.Status` to the table file (`Package/Templates/Main/Tables/`), so the next deploy has work to
do on `Orders`:

```json
{ "Name": "IX_Orders_Status", "IndexColumns": "Status" }
```

On PostgreSQL the file is `public.orders.json` and the names are lower case (`ix_orders_status`, `status`); on MySQL
and MariaDB, quote the column as `` `Status` ``.

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" "sqlserver/Package/Templates/Main/Tables/dbo.Orders.json" append Indexes '{"Name": "IX_Orders_Status", "IndexColumns": "Status"}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" "postgres/Package/Templates/Main/Tables/public.orders.json" append Indexes '{"Name": "ix_orders_status", "IndexColumns": "status"}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" "mysql/Package/Templates/Main/Tables/Orders.json" append Indexes '{"Name": "IX_Orders_Status", "IndexColumns": "`Status`"}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" "mariadb/Package/Templates/Main/Tables/Orders.json" append Indexes '{"Name": "IX_Orders_Status", "IndexColumns": "`Status`"}' -->

Now have another session hold a row lock on `Orders` for 40 seconds, and deploy with `quench.settings.wait.json`,
which sets `LockTimeoutSeconds` to 2:

```bash
# from course6-module-09/<engine>
../hold-lock.sh <engine> 40
schemaquench --ConfigFile:quench.settings.wait.json --LogPath:logs
```

Exit code `0`, after about forty seconds. Read the log on the way:

```
Waiting on another session (deadlock or lock timeout); retrying (attempt 2 of 20) after <n> ms
Waiting on another session (deadlock or lock timeout); retrying (attempt 3 of 20) after <n> ms
…
```

Each attempt waits two seconds for the lock, gives up, and runs again a little later: `ContentionRetryAttempts`, 20 by
default, sets how many times. Each pause is a random time up to a cap that grows with each attempt, never above 2 s.
So the longest one statement can spend waiting is about `ContentionRetryAttempts x (LockTimeoutSeconds + 2)` seconds,
here about 80. The other session let go at 40, and the index went on.

The deployment summary keeps the record. `--LogPath:logs` put this run's logs in `logs/`, beside the package; in
`logs/SchemaQuench - Summary.json`, `lockWaits[]` lists each statement
that had to wait (step `IndexesAndConstraints`, a dozen or so attempts, about 35 seconds waited, outcome
`succeeded`), and `run.settings` echoes the three settings the run used.

What's retried is work that's safe to run again: SchemaSmith's own table, index, constraint, foreign-key and view
steps, and the kindle. Your scripts and data delivery aren't. That's the next two steps.

## Step 3: Your script stops, and resumes

Add a run-once After script that reprices the open orders and logs it:

```bash
# from course6-module-09/<engine>
cp "extras/02 Reprice open orders.sql" "Package/Templates/Main/After Scripts/"
```

It's two statements: an `UPDATE` of `Orders`, then an `INSERT` into `PriceLog`. Hold `Orders` for a minute and
deploy:

```bash
# from course6-module-09/<engine>
../hold-lock.sh <engine> 60
schemaquench --ConfigFile:quench.settings.wait.json        # exit 2
```

Exit code `2`, within seconds:

```
ERROR: Unable to quench '.\Package\Templates\Main\After Scripts\02 Reprice open orders.sql': gave up waiting for a lock after 2 s (Target:LockTimeoutSeconds). Another session holds a lock on what the script changes, and the script is not retried; re-run with --ResumeQuench when it is free.
```

No retries this time. SchemaQuench can't know whether a script of yours is safe to run twice, so it stops at the first
timeout and tells you which script, which setting, and how to carry on. The summary records the failure with
`kind: lockTimeout`.

Wait for the other session to let go, then resume:

```bash
# from course6-module-09/<engine>
sleep 60
schemaquench --ConfigFile:quench.settings.wait.json --ResumeQuench
```

Exit code `0`. The script ran this time, so the run-once record has it. On PostgreSQL, MySQL and MariaDB, `PriceLog`
holds one row:

```bash
# from course6-module-09
../lab-sql.sh postgres locks_m9 "SELECT COUNT(*) FROM public.pricelog"
../lab-sql.sh mysql locks_m9 "SELECT COUNT(*) FROM PriceLog"
../lab-sql.sh mariadb locks_m9 "SELECT COUNT(*) FROM PriceLog"
# → 1
```

### SQL Server: the statement after the one that timed out

Count `PriceLog` on SQL Server:

```bash
# from course6-module-09
../lab-sql.sh sqlserver locks_m9 "SELECT COUNT(*) FROM dbo.PriceLog"
# → 2
```

Two rows, for one reprice. On SQL Server a lock timeout ends a DDL statement's whole batch, but ends a data statement
(`UPDATE`, `INSERT`, `DELETE`) on its own and lets the batch go on to the next one. So in the failed run the `UPDATE`
timed out, the `INSERT` ran anyway, and SchemaQuench failed the script as it should. The resume ran both. The prices
went up once; the log says twice.

The fix is in the script: make a script that must apply all or nothing a transaction with `XACT_ABORT ON`.
`extras/02 Reprice open orders, all or nothing.sql` is the same two statements written that way. Add it (it has its
own name, so it's a new run-once script), and repeat the lock:

```bash
# from course6-module-09/sqlserver
cp "extras/02 Reprice open orders, all or nothing.sql" "Package/Templates/Main/After Scripts/"
../hold-lock.sh sqlserver 60
schemaquench --ConfigFile:quench.settings.wait.json        # exit 2
```

```bash
# from course6-module-09
../lab-sql.sh sqlserver locks_m9 "SELECT COUNT(*) FROM dbo.PriceLog"
# → 2
```

Still two: with `XACT_ABORT ON` the timeout rolled the whole transaction back, the `INSERT` with it. Resume once the
lock is gone, and both statements land together:

```bash
# from course6-module-09/sqlserver
sleep 60
schemaquench --ConfigFile:quench.settings.wait.json --ResumeQuench
```

```bash
# from course6-module-09
../lab-sql.sh sqlserver locks_m9 "SELECT COUNT(*) FROM dbo.PriceLog"
# → 3
```

## Step 4: Data delivery stops, and resumes

Change one label in the order-status data: `extras/` has the same file with `open` relabelled `Open order`. Copy it
over the delivered one, hold the `open` row of `OrderStatus`, and deploy:

```bash
# from course6-module-09/<engine>
cp extras/*.tabledata Package/Templates/Main/data/
../hold-lock.sh <engine> 60 status
schemaquench --ConfigFile:quench.settings.wait.json        # exit 2
```

Exit code `2`:

```
ERROR: Data delivery failed for 1 table(s): dbo.OrderStatus: gave up waiting for a lock after 2 s (Target:LockTimeoutSeconds). Another session holds a lock on what data delivery changes, and data delivery is not retried; re-run with --ResumeQuench when it is free.
```

That's SQL Server; PostgreSQL names `public.orderstatus`, MySQL and MariaDB `OrderStatus`.

Data delivery names the tables it couldn't finish, and, like your scripts, isn't retried. Resume once the lock is gone:

```bash
# from course6-module-09/<engine>
sleep 60
schemaquench --ConfigFile:quench.settings.wait.json --ResumeQuench
```

```bash
# from course6-module-09
../lab-sql.sh sqlserver locks_m9 "SELECT Label FROM dbo.OrderStatus WHERE Code = 'open'"
../lab-sql.sh postgres locks_m9 "SELECT label FROM public.orderstatus WHERE code = 'open'"
../lab-sql.sh mysql locks_m9 "SELECT Label FROM OrderStatus WHERE Code = 'open'"
../lab-sql.sh mariadb locks_m9 "SELECT Label FROM OrderStatus WHERE Code = 'open'"
# → Open order
```

## Step 5: A command that runs too long

`LockTimeoutSeconds` bounds waiting for someone else. `CommandTimeoutSeconds` bounds one command's own run time,
whatever it's doing. Add a nightly rollup that runs for several minutes, and deploy with
`quench.settings.commandtimeout.json`, which allows 60:

```bash
# from course6-module-09/<engine>
cp "extras/03 Nightly rollup [ALWAYS].sql" "Package/Templates/Main/After Scripts/"
schemaquench --ConfigFile:quench.settings.commandtimeout.json        # exit 2
```

Exit code `2`, after sixty seconds of the rollup:

```
ERROR: Unable to quench '.\Package\Templates\Main\After Scripts\03 Nightly rollup [ALWAYS].sql': stopped a command that ran longer than 60 s (Target:CommandTimeoutSeconds). Raise the setting (0 = no limit) and re-run with --ResumeQuench.
```

The summary records it as `kind: commandTimeout`. A command cut off this way is never retried: it would only run as
long again. The default, `0`, means no limit.

The limit covers every command the deploy sends, SchemaSmith's own steps included, not only your scripts. That's why
the lab allows a full minute: well clear of the slowest step SchemaSmith runs itself on a busy machine, and well short
of the rollup.

The rollup on SQL Server waits (`WAITFOR DELAY`) and on PostgreSQL sleeps (`pg_sleep`). On MySQL and MariaDB it's a
real long query, a cross join of the catalog. That's on purpose: MySQL ends a `SLEEP()` or `BENCHMARK()` that the
command timeout cuts off as if it had finished, with no error, so the script carries on and nothing reports the
timeout. A real statement that's cut off fails the script, as here. MariaDB reports both.

Take the rollup out and the deploy runs clean:

```bash
# from course6-module-09/<engine>
rm "Package/Templates/Main/After Scripts/03 Nightly rollup [ALWAYS].sql"
schemaquench --ConfigFile:quench.settings.commandtimeout.json
```

Exit code `0`.

## Step 6: A bad value stops before anything connects

The ranges: `LockTimeoutSeconds` 1–86400, `ContentionRetryAttempts` 1–100 (`1` means no retry), `CommandTimeoutSeconds`
0–2000000 (`0` means no limit). Anything else stops the run with one line, before it opens a connection:

```bash
# from course6-module-09/<engine>
SmithySettings_Target__LockTimeoutSeconds=0 schemaquench --ConfigFile:quench.settings.json        # exit 2
SmithySettings_Target__ContentionRetryAttempts=101 schemaquench --ConfigFile:quench.settings.json        # exit 2
SmithySettings_Target__CommandTimeoutSeconds=-1 schemaquench --ConfigFile:quench.settings.json        # exit 2
```

```
FAILED: Target:LockTimeoutSeconds is '0'; it must be a whole number from 1 to 86400.
FAILED: Target:ContentionRetryAttempts is '101'; it must be a whole number from 1 to 100.
FAILED: Target:CommandTimeoutSeconds is '-1'; it must be a whole number from 0 to 2000000.
```

The `SmithySettings_` prefix sets any setting from the environment, which is how a pipeline would set these per
environment without a settings file each.

## Step 7: A drift check waits ten seconds by default

`--Drift` changes none of your objects, but on SQL Server and PostgreSQL a drift check kindles SchemaSmith's helpers
inside a transaction it rolls back, so it needs SchemaSmith's own helper and tracking tables to itself for a moment. What
it can wait on is another session holding those: a deploy, or another drift check, on the same database. A row lock on
one of your tables never holds it up, since the check only reads your tables.

With `LockTimeoutSeconds` unset, a drift check doesn't wait forever the way a deploy does: it waits at most 10 seconds
an attempt, and after `ContentionRetryAttempts` attempts fails that target with exit code `2`, so a scheduled drift job
can't hang. `hold-lock.sh` with `stamp` plays the deploy, locking SchemaSmith's `KindleStamp` table. Set
`ContentionRetryAttempts` to 1 so you see one attempt (the default 20 takes about four minutes):

```bash
# from course6-module-09/<engine>
for e in sqlserver postgres; do ../hold-lock.sh $e 30 stamp; done
for e in sqlserver postgres; do SmithySettings_Target__ContentionRetryAttempts=1 schemaquench --ConfigFile:quench.settings.json --Drift; done
```

Exit code `2`, after about ten seconds:

```
ERROR: gave up waiting for a lock after 10 s (Target:LockTimeoutSeconds) in step KindleForge, after 1 attempt.
```

Set `LockTimeoutSeconds` and the drift check uses it instead. On MySQL and MariaDB a drift check doesn't kindle into
the target: it uses helpers a deploy already kindled, or a helper database of its own. So this step is SQL Server and
PostgreSQL only.

## Clean up

```bash
# from course6-module-09
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS locks_m9"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS locks_m9 WITH (FORCE)"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS locks_m9"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS locks_m9"
rm -f */Package/Templates/Main/"After Scripts"/02*
rm -rf */logs
git checkout -- .
```

The `rm` lines remove the scripts you copied in and the run logs; `git checkout -- .` puts back the index you added
and the label you changed.

## The principle

Bound the wait, not the work. `LockTimeoutSeconds` says how long one statement may wait for someone else;
`ContentionRetryAttempts` says how many times SchemaSmith tries its own steps again; `CommandTimeoutSeconds` caps how
long anything may run. SchemaSmith retries only what it knows is safe to run twice. Your scripts and data delivery stop
at the first timeout and resume where they stopped, so make a script that must apply all or nothing a transaction. For
a database serving traffic, 5–30 seconds of `LockTimeoutSeconds` is a sensible start.
