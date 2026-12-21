# Course 3, Module 8 — Two deploys at once (lab)

Goal: start two deployments of the same package against the same database at the same moment, and watch what
SchemaQuench does with the second one. It refuses it, changes nothing, and names the deploy that got there first. Then
you'll prove the part that matters: the run-once migration script ran exactly once.

The package is small on purpose. One `Orders` table, a `MigrationLog` table, a `BackfillGate` table, and one run-once
After script, `01 Backfill order totals.sql`. It stands in for a long backfill: it waits until you open its gate (a row
in `BackfillGate`, ten minutes at most), then writes a row to `MigrationLog`. While it waits is the window the second
deploy lands in, and you decide when it ends, however fast or slow your server is. `deploy.settings.json` targets its own database,
`orders_twodeploys`, and creates it if it's missing (`TemplateTargets` with `CreateIfMissing`), so this lab needs no
setup script.

Each engine folder (`sqlserver/`, `postgres/`, `mysql/`, `mariadb/`) ships the `Package/` and `deploy.settings.json`.

## Before you start

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- The CLI is on your PATH. This lab needs **2026.12.0 or later** (`schemaquench --version`); the deploy lock arrived
  in that release.
- A bash shell. The steps start the first deploy in the background with `&` so one terminal can run both; two
  terminals side by side work just as well.

## Step 1: Start from an empty target

The overlap only happens on a deploy that has work to do, so drop the database if an earlier run left it behind:

```bash
# from course3-module-08
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS orders_twodeploys"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS orders_twodeploys"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS orders_twodeploys"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS orders_twodeploys"
```

## Step 2: Two deploys, one while the other is busy

Start the first deploy in the background and wait until it is inside the backfill ([`wait-for-backfill.sh`](wait-for-backfill.sh)
watches the server for it), then start the second:

```bash
# from course3-module-08/<engine>
schemaquench --ConfigFile:deploy.settings.json > first-deploy.log 2>&1 &
../wait-for-backfill.sh
schemaquench --ConfigFile:deploy.settings.json --LogPath:./second-run        # exit 2
```

The second run gets its own log folder: each run writes its logs and its archive in the log folder, and two runs at once need two folders.

The second deploy connects, gets as far as the database, and stops:

```
Another deploy of product 'Orders' (template 'Main') is running against orders_twodeploys: run …, started … UTC by …. This deploy changed nothing in orders_twodeploys. Two deploys of one product to one database at once can run its migration scripts twice and let an older release undo a newer one, so run one at a time. The lock is held by session …, … from …, in its current state for … s. If no deploy of this product is running, that session is left over from one that was stopped while it waited, and ending it releases the lock: KILL …;
```

Exit code `2`. Before it touched anything in the database, the first deploy took a lock for its product, template and schema in
`orders_twodeploys` (an application lock on SQL Server, an advisory lock on PostgreSQL, a named lock on MySQL and
MariaDB). The second found it held and didn't wait. The run it names comes from the first deploy's row in the
deployment record: its run id, when it started, and who started it.

The last two sentences name the session holding the lock: its id, its login, where it connected from, and how long
it has been in its current state. They end with the statement that ends that session: `KILL …;` on SQL Server, MySQL
and MariaDB, `SELECT pg_terminate_backend(…);` on PostgreSQL. Here the session is the first deploy, still in its
backfill, so leave it alone. The statement is for the case the message describes: no deploy of the product is
running, yet the lock is still held by a session left over from a deploy that was stopped while it waited.

## Step 3: A preview doesn't queue

The first deploy is still in its backfill. Preview the same package against the same database:

```bash
# from course3-module-08/<engine>
schemaquench --ConfigFile:deploy.settings.json --WhatIf --LogPath:./second-run
```

It runs while the first deploy is still writing its logs, so it takes the second run's log folder too.

Exit code `0`. `--WhatIf` and `--Drift` change nothing, so they take no lock: a pipeline can preview a target while a
deploy is running there.

## Step 4: Let the first one finish, and count

Open the backfill's gate, the way a real backfill would come to the end of its work, and wait for the first deploy:

```bash
# from course3-module-08/<engine>
../release-backfill.sh
wait
```

`wait` returns when the background deploy ends. Now count the backfill's rows:

```bash
# from course3-module-08
../lab-sql.sh sqlserver orders_twodeploys "SELECT Note FROM dbo.MigrationLog"
../lab-sql.sh postgres orders_twodeploys "SELECT note FROM public.migrationlog"
../lab-sql.sh mysql orders_twodeploys "SELECT Note FROM MigrationLog"
../lab-sql.sh mariadb orders_twodeploys "SELECT Note FROM MigrationLog"
# → backfill ran
```

One row. The run-once script ran once. Without the lock, both deploys would have found it unrecorded and both would
have run it: two rows, and a backfill applied twice.

The deployment record holds one row, the first deploy's (`ChangesApplied` counts tables, the script, and the record's
own bookkeeping, so it differs by engine):

```bash
# from course3-module-08
../lab-sql.sh sqlserver orders_twodeploys "SELECT Outcome FROM SchemaSmith.DeploymentHistory"
../lab-sql.sh postgres orders_twodeploys "SELECT \"Outcome\" FROM \"SchemaSmith\".\"DeploymentHistory\""
../lab-sql.sh mysql orders_twodeploys "SELECT Outcome FROM SchemaSmith_DeploymentHistory"
../lab-sql.sh mariadb orders_twodeploys "SELECT Outcome FROM SchemaSmith_DeploymentHistory"
# → Success
```

The refused deploy left no row: it never started a deployment of that target.

## Step 5: Now run the second one for real

The second deploy wasn't wrong, only early. Run it again now that the target is free:

```bash
# from course3-module-08/<engine>
schemaquench --ConfigFile:deploy.settings.json
```

Exit code `0`, and nothing to do: the tables match and the backfill is already recorded, so it doesn't run again.
Count `MigrationLog` once more and it still holds one row:

```bash
# from course3-module-08
../lab-sql.sh sqlserver orders_twodeploys "SELECT COUNT(*) FROM dbo.MigrationLog"
../lab-sql.sh postgres orders_twodeploys "SELECT COUNT(*) FROM public.migrationlog"
../lab-sql.sh mysql orders_twodeploys "SELECT COUNT(*) FROM MigrationLog"
../lab-sql.sh mariadb orders_twodeploys "SELECT COUNT(*) FROM MigrationLog"
# → 1
```

## What the lock doesn't do

- **It doesn't put releases in order.** A pipeline that deploys an older release after a newer one has *finished*
  takes the database back to the older package. Nothing overlapped, so nothing refuses it. Keep releases in order in
  the pipeline: a concurrency group per environment, or one release train every deploy waits in.
- **It doesn't wait.** The second deploy fails rather than queueing. Retrying it is your pipeline's call.
- **It's per product.** Two *different* products deployed to one database don't share run-once scripts, so the lock
  doesn't hold one back for the other.
- **It's per database.** A product's own `Before` scripts run on the server ahead of every database, on every
  deploy, so they may already have run when a database refuses. That's by contract: they're written to run any
  number of times.
- **A crash doesn't leave the target locked.** The lock belongs to the deploy's database session, so a process that
  dies releases it when its connection closes.

## Clean up

```bash
# from course3-module-08
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS orders_twodeploys"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS orders_twodeploys"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS orders_twodeploys"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS orders_twodeploys"
rm -rf */first-deploy.log */second-run
```

## The principle

Serialize deploys per target in the pipeline; that's the rule, and no setting replaces it. SchemaQuench backs it with a
guard rail: a second deploy of the same product into the same database refuses before it changes anything, names the
run it collided with, and leaves you a database where every run-once script ran once.
